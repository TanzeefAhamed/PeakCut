using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PeakCut.Core.Pipeline;

public sealed record PickResult(IReadOnlyList<ClipCandidate> Clips, string ProviderUsed, string? Note = null);

/// <summary>
/// PICK stage. Sends the timestamped transcript + hype heat peaks to whichever AI provider the user
/// configured (Gemini, OpenAI, Anthropic Claude, OpenRouter, Groq, Ollama, Custom) using a viral
/// platform-aware prompt, or falls back to local heat peak scoring.
/// </summary>
public static class ClipPicker
{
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

        var provider = settings.ActiveProvider;
        var meta = AppSettings.Catalog[provider];
        var cfg = settings.GetProviderConfig(provider);
        var apiKey = settings.ResolveApiKey(provider);

        if (provider != AiProvider.Offline && (!meta.RequiresApiKey || !string.IsNullOrWhiteSpace(apiKey)))
        {
            var (sys, user) = BuildPrompts(transcript, heat, job, settings.CustomViralInstructions);
            try
            {
                progress(0.2, $"Asking {meta.DisplayName} ({cfg.Model}) to craft viral {job.Platform} clips…");
                var raw = await AiProviderClient.CompleteJsonAsync(provider, apiKey, cfg.Model, cfg.BaseUrl, sys, user, ct);
                var clips = ParseAndValidate(raw, transcript, job);
                progress(1.0, $"{meta.DisplayName} picked {clips.Count} clip(s)");
                return new PickResult(clips, $"{meta.DisplayName} ({cfg.Model})");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                progress(0.6, $"{meta.DisplayName} failed — using local heat fallback…");
                var fb = PickOffline(transcript, heat, job);
                progress(1.0, $"Heat fallback selected {fb.Count} clip(s)");
                return new PickResult(fb, "Local Heat Fallback", $"{meta.DisplayName} error: {Shorten(ex.Message)}");
            }
        }

        progress(0.4, "Scoring hype peaks locally…");
        var offline = PickOffline(transcript, heat, job);
        progress(1.0, $"Heat picker selected {offline.Count} clip(s)");
        var note = provider != AiProvider.Offline
            ? $"Add your {meta.DisplayName} API key in AI & API Keys to unlock AI viral hooks & titles."
            : null;
        return new PickResult(offline, "Local Heat Picker", note);
    }

    public static (string SystemPrompt, string UserPrompt) BuildPrompts(
        Transcript t, HeatMap heat, JobOptions job, string? customInstructions = null)
    {
        var platformGuide = job.Platform switch
        {
            TargetPlatform.YouTubeShorts =>
                "TARGET PLATFORM: YouTube Shorts (25-58s ideal). Prioritize complete mini-story arcs with a curiosity gap in the first 2 seconds, strong retention through the middle, a satisfying payoff/loop ending, and a searchable SEO-friendly title.",
            TargetPlatform.InstagramReels =>
                "TARGET PLATFORM: Instagram Reels (20-45s ideal). Prioritize shareable/send-to-a-friend moments, relatable or jaw-dropping reactions, punchy 4-7 word on-screen hook, and a conversational caption that invites comments.",
            TargetPlatform.TikTok =>
                "TARGET PLATFORM: TikTok (18-45s ideal). Prioritize instant 0.5-second pattern-interrupt hooks, high-energy reactions or hot takes, zero dead air, abrupt high-impact endings, and scroll-stopping curiosity hooks.",
            _ =>
                "TARGET PLATFORM: Auto (TikTok / YouTube Shorts / Instagram Reels). Pick universally engaging 20-55s vertical moments with a strong 1-3s hook, clear standalone context, and a satisfying payoff."
        };

        var styleGuide = job.Style switch
        {
            ContentStyle.PodcastTalkingHead =>
                "CONTENT STYLE: Podcast / Talking Head. Look for contrarian opinions, surprising facts, emotional stories, debates, or quotable one-liners.",
            ContentStyle.Educational =>
                "CONTENT STYLE: Educational / Value. Look for actionable tips, clear 'how-to' steps, myth-busting, or 'most people don't know this' moments.",
            ContentStyle.ComedyEntertainment =>
                "CONTENT STYLE: Comedy / Entertainment. Look for setup-and-punchline timing, comedic escalations, awkward moments, or chaotic reactions.",
            ContentStyle.GamingStream =>
                "CONTENT STYLE: Gaming / Live Stream. Look for loud hype peaks, insane clutches, funny fails, plot twists, chat interactions, or genuine shock reactions.",
            _ =>
                "CONTENT STYLE: Auto-detect from transcript. Match the natural energy of the video (hype reactions, strong story, funny twist, or useful insight)."
        };

        var sys = new StringBuilder();
        sys.AppendLine("You are an elite viral short-form producer who turns long videos into 1M+ view TikToks, YouTube Shorts, and Instagram Reels.");
        sys.AppendLine(platformGuide);
        sys.AppendLine(styleGuide);
        if (!string.IsNullOrWhiteSpace(customInstructions))
        {
            sys.AppendLine();
            sys.AppendLine("CREATOR'S CUSTOM INSTRUCTIONS:");
            sys.AppendLine(customInstructions.Trim());
        }
        sys.AppendLine();
        sys.AppendLine("STRICT OUTPUT RULES:");
        sys.AppendLine($"1. Return up to {job.MaxClips} non-overlapping clips, each {job.MinClipSeconds:0}-{job.MaxClipSeconds:0} seconds long.");
        sys.AppendLine("2. NEVER pick retakes, dead air, false starts, or spoken 'cut' / 'let me redo that' markers.");
        sys.AppendLine("3. Never pad with weak filler — if only 1 or 2 moments are genuinely viral-worthy, return only those.");
        sys.AppendLine("4. Start on a complete, scroll-stopping opening line and end right after the payoff or punchline.");
        sys.AppendLine("5. Score honestly from 1.0 to 10.0 (8.5+ = viral banger, 7.0-8.4 = strong post, <6.0 = filler).");
        sys.AppendLine("6. Return STRICT JSON ONLY matching this exact shape (no markdown fences, no extra text):");
        sys.AppendLine("""{"clips":[{"start":12.4,"end":48.2,"title":"...","hook":"4-8 word on-screen hook","caption":"Platform-ready post caption","hashtags":"#tag1 #tag2 #tag3 #tag4","score":8.6,"why":"1-sentence viral psychology rationale"}]}""");

        var user = new StringBuilder();
        var inv = CultureInfo.InvariantCulture;
        if (heat.Peaks.Count > 0)
        {
            user.AppendLine("AUDIO HYPE PEAKS (loudness + talking speed spikes; >1.20x = high energy):");
            foreach (var p in heat.Peaks.OrderBy(x => x.Second))
                user.AppendLine(string.Format(inv, "- {0:00}:{1:00} ({2}s) -> heat {3:0.00}x", p.Second / 60, p.Second % 60, p.Second, p.Heat));
            user.AppendLine();
        }

        user.AppendLine("TIMESTAMPED TRANSCRIPT (seconds | text):");
        foreach (var line in t.Lines)
            user.AppendLine(string.Format(inv, "[{0:0.0} - {1:0.0}] {2}", line.Start, line.End, line.Text));

        return (sys.ToString(), user.ToString());
    }

    public static List<ClipCandidate> ParseAndValidate(string raw, Transcript t, JobOptions job)
    {
        var json = ExtractJsonObject(raw);
        var payload = JsonSerializer.Deserialize<ClipPayload>(json, JsonOpts)
                      ?? throw new InvalidDataException("Model returned empty JSON.");

        var defaultTags = DefaultHashtags(job.Platform, job.Style);
        var cleaned = new List<ClipCandidate>();
        foreach (var c in payload.Clips ?? [])
        {
            var (s, e) = SnapToWords(c.Start, c.End, t);
            s = Math.Clamp(s, 0, Math.Max(0, t.Duration - 1));
            e = Math.Clamp(e, s + 1, t.Duration);
            var dur = e - s;
            if (dur < Math.Max(8, job.MinClipSeconds * 0.75)) continue;
            if (dur > job.MaxClipSeconds + 8) e = s + job.MaxClipSeconds;

            if (cleaned.Any(x => Overlap(x.Start, x.End, s, e) > 0.35 * Math.Min(x.Duration, e - s)))
                continue;

            cleaned.Add(new ClipCandidate
            {
                Start = Math.Round(s, 2),
                End = Math.Round(e, 2),
                Title = string.IsNullOrWhiteSpace(c.Title) ? "Untitled Highlight" : c.Title.Trim(),
                Hook = string.IsNullOrWhiteSpace(c.Hook) ? c.Title.Trim() : c.Hook.Trim(),
                Caption = string.IsNullOrWhiteSpace(c.Caption) ? c.Title.Trim() : c.Caption.Trim(),
                Hashtags = string.IsNullOrWhiteSpace(c.Hashtags) ? defaultTags : c.Hashtags.Trim(),
                Score = Math.Round(Math.Clamp(c.Score, 1.0, 10.0), 1),
                ScoreScale = 10,
                Why = string.IsNullOrWhiteSpace(c.Why) ? "High-energy viral moment." : c.Why.Trim()
            });
        }

        var ordered = cleaned
            .OrderByDescending(x => x.Score)
            .Take(job.MaxClips)
            .ToList();
        for (int i = 0; i < ordered.Count; i++) ordered[i].Index = i + 1;
        return ordered;
    }

    public static List<ClipCandidate> PickOffline(Transcript t, HeatMap heat, JobOptions job)
    {
        var results = new List<ClipCandidate>();
        var tags = DefaultHashtags(job.Platform, job.Style);
        var targetDur = Math.Clamp((job.MinClipSeconds + job.MaxClipSeconds) / 2.0, job.MinClipSeconds, Math.Min(job.MaxClipSeconds, Math.Max(job.MinClipSeconds, t.Duration)));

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
                    Caption = snippet,
                    Hashtags = tags,
                    Score = peak != null ? Math.Round(Math.Clamp(5.5 + peak.Heat * 2.0, 5.0, 9.2), 1) : 7.0,
                    ScoreScale = 10,
                    Why = peak != null
                        ? $"Peak audio energy ({peak.Heat:0.00}x average) with continuous speech."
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
                Caption = snippet,
                Hashtags = tags,
                Score = score,
                ScoreScale = 10,
                Why = $"Energy spike ({p.Heat:0.00}x average loudness + talking speed) around {p.Second / 60}:{p.Second % 60:00}."
            });
        }

        for (int i = 0; i < results.Count; i++) results[i].Index = i + 1;
        return results;
    }

    private static string DefaultHashtags(TargetPlatform p, ContentStyle s)
    {
        var plat = p switch
        {
            TargetPlatform.YouTubeShorts => "#shorts #youtubeshorts",
            TargetPlatform.InstagramReels => "#reels #instagramreels",
            TargetPlatform.TikTok => "#fyp #tiktok",
            _ => "#shorts #reels #clips"
        };
        var niche = s switch
        {
            ContentStyle.GamingStream => "#gaming #streamer",
            ContentStyle.PodcastTalkingHead => "#podcast #clips",
            ContentStyle.Educational => "#tips #learn",
            ContentStyle.ComedyEntertainment => "#funny #comedy",
            _ => "#highlights"
        };
        return $"{plat} {niche}";
    }

    internal static (double Start, double End) SnapToWords(double start, double end, Transcript t)
    {
        if (t.Words.Count == 0) return (start, end);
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
