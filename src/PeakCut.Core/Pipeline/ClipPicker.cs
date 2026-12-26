using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PeakCut.Core.Tools;

namespace PeakCut.Core.Pipeline;

public sealed record PickResult(IReadOnlyList<ClipCandidate> Clips, string ProviderUsed, string? Note = null);

/// <summary>
/// PICK stage. Sends the timestamped transcript + heat peaks to Gemini (CLI on Pro subscription,
/// or REST API with structured JSON output, or deterministic offline fallback) and returns scored,
/// sentence-snapped clip candidates with titles, hooks, captions, and rationales.
/// </summary>
public static class ClipPicker
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(3) };

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    public static async Task<PickResult> PickAsync(
        Transcript transcript,
        HeatMap heat,
        JobOptions job,
        AppSettings settings,
        Action<double, string> progress,
        CancellationToken ct)
    {
        if (transcript.Lines.Count == 0)
            return new PickResult([], "None", "No speech was detected in the analysed audio.");

        var prompt = BuildPrompt(transcript, heat, job);
        var provider = settings.Provider;

        // 1. Gemini CLI (uses user's Google/Gemini Pro subscription, $0 extra cost)
        if (provider == AiProvider.GeminiCli)
        {
            var cli = ToolLocator.Find("gemini");
            if (cli != null)
            {
                try
                {
                    progress(0.15, "Asking Gemini CLI to pick viral moments…");
                    var raw = await CallGeminiCliAsync(cli, prompt, settings.GeminiModel, ct);
                    var clips = ParseAndValidate(raw, transcript, job);
                    progress(1.0, $"Gemini CLI picked {clips.Count} clip(s)");
                    return new PickResult(clips, "Gemini CLI (Pro)");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Fall back to API if configured, otherwise offline heat picker with a clear note
                    if (!string.IsNullOrWhiteSpace(ResolveApiKey(settings)))
                    {
                        progress(0.35, "Gemini CLI unavailable, falling back to Gemini API…");
                        var raw = await CallGeminiApiAsync(ResolveApiKey(settings)!, settings.GeminiModel, prompt, ct);
                        var clips = ParseAndValidate(raw, transcript, job);
                        progress(1.0, $"Gemini API picked {clips.Count} clip(s)");
                        return new PickResult(clips, $"Gemini API ({settings.GeminiModel})", $"CLI note: {Shorten(ex.Message)}");
                    }

                    progress(0.5, "Gemini CLI not signed in — using local heat picker…");
                    var fallback = PickOffline(transcript, heat, job);
                    progress(1.0, $"Heat picker selected {fallback.Count} clip(s)");
                    return new PickResult(fallback, "Local Heat Fallback", $"Sign in to Gemini CLI (`gemini`) or add an API key for AI hooks. ({Shorten(ex.Message)})");
                }
            }
        }

        // 2. Gemini REST API (structured JSON schema)
        if (provider == AiProvider.GeminiApi || !string.IsNullOrWhiteSpace(ResolveApiKey(settings)))
        {
            var apiKey = ResolveApiKey(settings);
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                progress(0.2, $"Asking {settings.GeminiModel} to pick viral moments…");
                var raw = await CallGeminiApiAsync(apiKey, settings.GeminiModel, prompt, ct);
                var clips = ParseAndValidate(raw, transcript, job);
                progress(1.0, $"Gemini API picked {clips.Count} clip(s)");
                return new PickResult(clips, $"Gemini API ({settings.GeminiModel})");
            }
        }

        // 3. Offline deterministic heat picker
        progress(0.4, "Scoring hype peaks locally…");
        var offline = PickOffline(transcript, heat, job);
        progress(1.0, $"Heat picker selected {offline.Count} clip(s)");
        var note = provider == AiProvider.GeminiApi && string.IsNullOrWhiteSpace(ResolveApiKey(settings))
            ? "Add a free Gemini API key in Settings (aistudio.google.com/apikey) for AI titles & hooks."
            : null;
        return new PickResult(offline, "Local Heat Picker", note);
    }

    /// <summary>Quick connectivity test for the Settings screen.</summary>
    public static async Task<(bool Ok, string Message)> TestApiKeyAsync(string apiKey, string model, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            return (false, "Paste a Gemini API key first.");
        try
        {
            var url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent?key={Uri.EscapeDataString(apiKey.Trim())}";
            var body = new
            {
                contents = new[] { new { role = "user", parts = new[] { new { text = "Reply with OK" } } } }
            };
            using var resp = await Http.PostAsJsonAsync(url, body, ct);
            if (resp.IsSuccessStatusCode) return (true, $"Connected to {model}!");
            var err = await resp.Content.ReadAsStringAsync(ct);
            return (false, $"HTTP {(int)resp.StatusCode}: {Shorten(err, 120)}");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static string? ResolveApiKey(AppSettings s) =>
        !string.IsNullOrWhiteSpace(s.GeminiApiKey)
            ? s.GeminiApiKey.Trim()
            : Environment.GetEnvironmentVariable("GEMINI_API_KEY") ?? Environment.GetEnvironmentVariable("GOOGLE_API_KEY");

    private static async Task<string> CallGeminiCliAsync(string cliPath, string prompt, string model, CancellationToken ct)
    {
        // On Windows npm installs gemini.cmd; run through cmd.exe /c so .cmd executes cleanly without shell window
        var isBatch = cliPath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || cliPath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
        var instruction = "Return ONLY a valid JSON object matching the requested schema. No markdown fences, no commentary.";
        string exe = isBatch ? "cmd.exe" : cliPath;
        var args = isBatch
            ? new[] { "/c", cliPath, "-m", model, "-p", instruction, "--output-format", "json" }
            : new[] { "-m", model, "-p", instruction, "--output-format", "json" };

        var res = await ProcessRunner.RunAsync(exe, args, stdin: prompt, ct: ct);
        res.EnsureOk("Gemini CLI");

        // Gemini CLI --output-format json wraps the text inside { "response": "..." }
        var trimmed = res.StdOut.Trim();
        var jsonStart = trimmed.IndexOf('{');
        if (jsonStart > 0) trimmed = trimmed[jsonStart..];
        using var doc = JsonDocument.Parse(trimmed);
        if (doc.RootElement.TryGetProperty("response", out var respProp) && respProp.ValueKind == JsonValueKind.String)
            return respProp.GetString() ?? "";
        return trimmed;
    }

    private static async Task<string> CallGeminiApiAsync(string apiKey, string model, string prompt, CancellationToken ct)
    {
        var url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent?key={Uri.EscapeDataString(apiKey)}";
        var body = new
        {
            contents = new[]
            {
                new { role = "user", parts = new[] { new { text = prompt } } }
            },
            generationConfig = new
            {
                temperature = 0.4,
                responseMimeType = "application/json",
                responseJsonSchema = new
                {
                    type = "object",
                    properties = new
                    {
                        clips = new
                        {
                            type = "array",
                            items = new
                            {
                                type = "object",
                                properties = new
                                {
                                    start = new { type = "number" },
                                    end = new { type = "number" },
                                    title = new { type = "string" },
                                    hook = new { type = "string" },
                                    caption = new { type = "string" },
                                    score = new { type = "number" },
                                    why = new { type = "string" }
                                },
                                required = new[] { "start", "end", "title", "hook", "caption", "score", "why" }
                            }
                        }
                    },
                    required = new[] { "clips" }
                }
            }
        };

        using var resp = await Http.PostAsJsonAsync(url, body, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new ToolException($"Gemini API HTTP {(int)resp.StatusCode}: {Shorten(text, 220)}");

        using var doc = JsonDocument.Parse(text);
        var part = doc.RootElement
            .GetProperty("candidates")[0]
            .GetProperty("content")
            .GetProperty("parts")[0]
            .GetProperty("text")
            .GetString();
        return part ?? "{}";
    }

    public static string BuildPrompt(Transcript t, HeatMap heat, JobOptions job)
    {
        var sb = new StringBuilder();
        var inv = CultureInfo.InvariantCulture;
        sb.AppendLine("You are an elite viral short-form video editor (TikTok, YouTube Shorts, Instagram Reels).");
        sb.AppendLine($"Find up to {job.MaxClips} standout clips from the timestamped transcript below.");
        sb.AppendLine();
        sb.AppendLine("STRICT RULES:");
        sb.AppendLine($"1. Every clip MUST be between {job.MinClipSeconds:0} and {job.MaxClipSeconds:0} seconds long.");
        sb.AppendLine("2. NEVER pick segments with retakes, false starts, dead air, or spoken 'cut' / 'start over' markers.");
        sb.AppendLine("3. If fewer than the requested number of genuinely good clips exist, return ONLY the good ones (even just 1). Never pad with weak clips.");
        sb.AppendLine("4. Start on a strong hook / complete sentence and end on a punchline, reaction, or payoff.");
        sb.AppendLine("5. Do NOT overlap clips.");
        sb.AppendLine("6. Score each clip 1.0 to 10.0 honestly (8.0+ = strong viral potential, 5.0-7.0 = decent, <5.0 = filler).");
        sb.AppendLine("7. Write a punchy YouTube/TikTok Title, a 4-8 word on-screen Hook, a short social Caption, and a concise 1-sentence Why.");
        sb.AppendLine();
        sb.AppendLine("RETURN STRICT JSON ONLY:");
        sb.AppendLine("""{"clips":[{"start":12.4,"end":48.2,"title":"...","hook":"...","caption":"...","score":8.5,"why":"..."}]}""");
        sb.AppendLine();

        if (heat.Peaks.Count > 0)
        {
            sb.AppendLine("AUDIO HYPE PEAKS (loudness + talking speed spikes; >1.20 = high energy):");
            foreach (var p in heat.Peaks.OrderBy(x => x.Second))
                sb.AppendLine(string.Format(inv, "- {0:00}:{1:00} ({2}s) -> heat {3:0.00}x", p.Second / 60, p.Second % 60, p.Second, p.Heat));
            sb.AppendLine();
        }

        sb.AppendLine("TRANSCRIPT (seconds | text):");
        foreach (var line in t.Lines)
            sb.AppendLine(string.Format(inv, "[{0:0.0} - {1:0.0}] {2}", line.Start, line.End, line.Text));

        return sb.ToString();
    }

    public static List<ClipCandidate> ParseAndValidate(string raw, Transcript t, JobOptions job)
    {
        var json = ExtractJsonObject(raw);
        var payload = JsonSerializer.Deserialize<ClipPayload>(json, JsonOpts)
                      ?? throw new InvalidDataException("Model returned empty JSON.");

        var cleaned = new List<ClipCandidate>();
        foreach (var c in payload.Clips ?? [])
        {
            var (s, e) = SnapToWords(c.Start, c.End, t);
            s = Math.Clamp(s, 0, Math.Max(0, t.Duration - 1));
            e = Math.Clamp(e, s + 1, t.Duration);
            var dur = e - s;
            if (dur < Math.Max(8, job.MinClipSeconds * 0.75)) continue;
            if (dur > job.MaxClipSeconds + 8) e = s + job.MaxClipSeconds;

            // Avoid heavy overlaps
            if (cleaned.Any(x => Overlap(x.Start, x.End, s, e) > 0.35 * Math.Min(x.Duration, e - s)))
                continue;

            cleaned.Add(new ClipCandidate
            {
                Start = Math.Round(s, 2),
                End = Math.Round(e, 2),
                Title = string.IsNullOrWhiteSpace(c.Title) ? "Untitled Highlight" : c.Title.Trim(),
                Hook = string.IsNullOrWhiteSpace(c.Hook) ? c.Title.Trim() : c.Hook.Trim(),
                Caption = string.IsNullOrWhiteSpace(c.Caption) ? c.Title.Trim() : c.Caption.Trim(),
                Score = Math.Round(Math.Clamp(c.Score, 1.0, 10.0), 1),
                Why = string.IsNullOrWhiteSpace(c.Why) ? "High-energy moment." : c.Why.Trim()
            });
        }

        var ordered = cleaned
            .OrderByDescending(x => x.Score)
            .Take(job.MaxClips)
            .ToList();
        for (int i = 0; i < ordered.Count; i++) ordered[i].Index = i + 1;
        return ordered;
    }

    /// <summary>Deterministic fallback when no AI provider is configured. Picks non-overlapping windows around the highest heat peaks.</summary>
    public static List<ClipCandidate> PickOffline(Transcript t, HeatMap heat, JobOptions job)
    {
        var results = new List<ClipCandidate>();
        var targetDur = Math.Clamp((job.MinClipSeconds + job.MaxClipSeconds) / 2.0, job.MinClipSeconds, Math.Min(job.MaxClipSeconds, Math.Max(job.MinClipSeconds, t.Duration)));

        // If the entire video is short (e.g. <= 65s), return one clean clip of the best stretch
        if (t.Duration <= job.MaxClipSeconds + 5 && t.Lines.Count > 0)
        {
            var s = Math.Max(0, t.Lines[0].Start - 0.15);
            var e = Math.Min(t.Duration, t.Lines[^1].End + 0.25);
            if (e - s >= Math.Min(job.MinClipSeconds, t.Duration * 0.6))
            {
                var peak = heat.Peaks.FirstOrDefault();
                var snippet = FirstWords(t, s, e, 8);
                results.Add(new ClipCandidate
                {
                    Index = 1,
                    Start = Math.Round(s, 2),
                    End = Math.Round(e, 2),
                    Title = snippet,
                    Hook = snippet,
                    Caption = $"{snippet} #shorts #clips",
                    Score = peak != null ? Math.Round(Math.Clamp(5.5 + peak.Heat * 2.0, 5.0, 9.2), 1) : 7.0,
                    Why = peak != null
                        ? $"Peak audio energy ({peak.Heat:0.00}x average) with continuous speech and no long gaps."
                        : "Clean continuous speech stretch detected locally."
                });
                return results;
            }
        }

        var peaks = heat.Peaks.Count > 0
            ? heat.Peaks
            : Enumerable.Range(0, Math.Max(1, job.MaxClips))
                .Select(i => new HeatPeak((int)((i + 0.5) * t.Duration / Math.Max(1, job.MaxClips)), 1.0))
                .ToList();

        foreach (var p in peaks.OrderByDescending(x => x.Heat))
        {
            if (results.Count >= job.MaxClips) break;
            double rawStart = Math.Max(0, p.Second - targetDur * 0.4);
            double rawEnd = Math.Min(t.Duration, rawStart + targetDur);
            if (rawEnd - rawStart < job.MinClipSeconds) rawStart = Math.Max(0, rawEnd - job.MinClipSeconds);

            var (s, e) = SnapToWords(rawStart, rawEnd, t);
            if (e - s < job.MinClipSeconds * 0.8) { s = rawStart; e = rawEnd; }
            if (results.Any(x => Overlap(x.Start, x.End, s, e) > 3.0)) continue;

            var snippet = FirstWords(t, s, e, 7);
            var score = Math.Round(Math.Clamp(4.5 + p.Heat * 2.5, 4.0, 9.4), 1);
            results.Add(new ClipCandidate
            {
                Start = Math.Round(s, 2),
                End = Math.Round(e, 2),
                Title = snippet,
                Hook = snippet,
                Caption = $"{snippet} #shorts #clips",
                Score = score,
                Why = $"Energy spike ({p.Heat:0.00}x average loudness + talking speed) around {p.Second / 60}:{p.Second % 60:00}."
            });
        }

        for (int i = 0; i < results.Count; i++) results[i].Index = i + 1;
        return results;
    }

    internal static (double Start, double End) SnapToWords(double start, double end, Transcript t)
    {
        if (t.Words.Count == 0) return (start, end);
        // Snap start to the beginning of the nearest word/sentence within ±1.5s
        var first = t.Words.FirstOrDefault(w => w.Start >= start - 0.8 && w.Start <= start + 1.5);
        var last = t.Words.LastOrDefault(w => w.End >= end - 1.5 && w.End <= end + 1.2);
        var s = first != null ? Math.Max(0, first.Start - 0.12) : start;
        var e = last != null ? Math.Min(t.Duration, last.End + 0.2) : end;
        return e > s + 2 ? (s, e) : (start, end);
    }

    internal static string ExtractJsonObject(string raw)
    {
        var s = raw.Trim();
        if (s.StartsWith("```"))
        {
            var nl = s.IndexOf('\n');
            if (nl >= 0) s = s[(nl + 1)..];
            var fence = s.LastIndexOf("```", StringComparison.Ordinal);
            if (fence >= 0) s = s[..fence];
        }
        var a = s.IndexOf('{');
        var b = s.LastIndexOf('}');
        if (a < 0 || b <= a) throw new InvalidDataException("No JSON object found in model output.");
        return s[a..(b + 1)];
    }

    private static double Overlap(double a1, double a2, double b1, double b2) =>
        Math.Max(0, Math.Min(a2, b2) - Math.Max(a1, b1));

    private static string FirstWords(Transcript t, double s, double e, int max)
    {
        var words = t.Words.Where(w => w.Mid >= s && w.Mid <= e).Take(max).Select(w => w.Text).ToArray();
        return words.Length == 0 ? "Highlight Moment" : string.Join(' ', words);
    }

    private static string Shorten(string s, int max = 140)
    {
        s = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return s.Length <= max ? s : s[..max] + "…";
    }

    private sealed class ClipPayload
    {
        public List<ClipCandidate>? Clips { get; set; }
    }
}
