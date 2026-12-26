using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using PeakCut.Core.Tools;

namespace PeakCut.Core.Pipeline;

/// <summary>
/// Unified BYOK (Bring Your Own Key) client supporting Google Gemini, OpenAI, Anthropic Claude,
/// OpenRouter, Groq, Ollama, and Custom OpenAI-compatible endpoints.
/// Fetches live models with modality capabilities (text, images, video, audio) and picks the best fallback.
/// </summary>
public static class AiProviderClient
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(3) };

    public static async Task<string> CompleteJsonAsync(
        AiProvider provider,
        string apiKey,
        string model,
        string baseUrl,
        string systemPrompt,
        string userPrompt,
        CancellationToken ct = default) =>
        await CompleteMultimodalJsonAsync(provider, apiKey, model, baseUrl, systemPrompt, userPrompt, null, null, ct);

    /// <summary>
    /// Calls the active provider with automatic rate-limit backoff (429/503) and optional multimodal media
    /// (inline low-res MP4 for video-capable Gemini models, or sampled JPEG frames for vision models).
    /// </summary>
    public static async Task<string> CompleteMultimodalJsonAsync(
        AiProvider provider,
        string apiKey,
        string model,
        string baseUrl,
        string systemPrompt,
        string userPrompt,
        IReadOnlyList<byte[]>? jpegFrames = null,
        byte[]? inlineMp4 = null,
        CancellationToken ct = default)
    {
        Exception? last = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reqCts.CancelAfter(TimeSpan.FromSeconds(90));
            try
            {
                return provider switch
                {
                    AiProvider.Gemini => await CallGeminiMultimodalAsync(apiKey, model, baseUrl, systemPrompt, userPrompt, jpegFrames, inlineMp4, reqCts.Token),
                    AiProvider.Anthropic => await CallAnthropicMultimodalAsync(apiKey, model, baseUrl, systemPrompt, userPrompt, jpegFrames, reqCts.Token),
                    AiProvider.OpenAI or AiProvider.OpenRouter or AiProvider.Groq or AiProvider.Ollama or AiProvider.CustomOpenAi
                        => await CallOpenAiMultimodalAsync(provider, apiKey, model, baseUrl, systemPrompt, userPrompt, jpegFrames, reqCts.Token),
                    _ => throw new InvalidOperationException($"Provider {provider} does not support remote completion.")
                };
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                last = new ToolException($"{provider} request timed out after 45s.");
                if (attempt < 2) await Task.Delay(1200, ct);
            }
            catch (ToolException ex) when ((ex.Message.Contains("HTTP 429") || ex.Message.Contains("HTTP 503")) && attempt < 2)
            {
                last = ex;
                int delayMs = (int)(1500 * Math.Pow(2, attempt));
                await Task.Delay(delayMs, ct);
            }
        }
        throw last ?? new ToolException($"{provider} request failed after retries.");
    }

    /// <summary>
    /// Tests candidate models in ranked order and automatically locks onto the first model that
    /// actually responds 200 OK for this API key (skips free-tier "limit: 0" models automatically).
    /// </summary>
    public static async Task<(bool Ok, string ModelUsed, string Message)> FindWorkingModelAsync(
        AiProvider provider,
        string apiKey,
        string preferredModel,
        string baseUrl,
        IReadOnlyList<ModelInfo> liveModels,
        CancellationToken ct = default)
    {
        if (provider == AiProvider.Offline)
            return (true, "local-heat", "Offline mode is ready — no API key needed.");

        var meta = AppSettings.Catalog[provider];
        if (meta.RequiresApiKey && string.IsNullOrWhiteSpace(apiKey))
            return (false, preferredModel, $"Paste your {meta.DisplayName} API key first, or switch to Offline mode.");

        var candidates = BuildProbeOrder(provider, preferredModel, liveModels);
        string lastErr = "";

        foreach (var candidate in candidates.Take(5))
        {
            var (ok, msg) = await TestConnectionAsync(provider, apiKey, candidate, baseUrl, ct);
            if (ok)
                return (true, candidate, msg);

            lastErr = $"{candidate}: {msg}";
            if (msg.Contains("rejected the API key", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("Could not reach", StringComparison.OrdinalIgnoreCase))
                return (false, candidate, msg);
        }

        return (false, candidates.FirstOrDefault() ?? preferredModel,
            $"Your {meta.DisplayName} key was accepted, but none of the auto-tested models had available quota ({Shorten(lastErr, 150)}). Try picking a different model in Settings → Advanced, or use a free Groq key / Offline mode.");
    }

    public static List<string> BuildProbeOrder(AiProvider provider, string preferredModel, IReadOnlyList<ModelInfo> liveModels)
    {
        var order = new List<string>();
        void Add(string? m)
        {
            if (!string.IsNullOrWhiteSpace(m) && !order.Contains(m, StringComparer.OrdinalIgnoreCase))
                order.Add(m);
        }

        if (provider == AiProvider.Gemini)
        {
            var usable = liveModels.Where(m => IsUsableGeminiTextModel(m.Id)).Select(m => m.Id).ToList();
            string[] freeFriendly = ["gemini-2.5-flash", "gemini-2.5-flash-lite", "gemini-3.8-flash", "gemini-3.7-flash", "gemini-3.6-flash", "gemini-3.5-flash", "gemini-2.0-flash-lite", "gemini-2.5-pro"];
            foreach (var f in freeFriendly)
            {
                var hit = usable.FirstOrDefault(u => string.Equals(u, f, StringComparison.OrdinalIgnoreCase));
                if (hit != null) Add(hit);
            }
            foreach (var u in usable.Where(u => !u.Contains("preview", StringComparison.OrdinalIgnoreCase) && !u.Contains("exp", StringComparison.OrdinalIgnoreCase)))
                Add(u);
            foreach (var u in usable)
                Add(u);
        }

        Add(preferredModel);
        foreach (var m in liveModels) Add(m.Id);
        Add(AppSettings.Catalog[provider].FallbackModel);
        return order;
    }

    public static async Task<(bool Ok, string Message)> TestConnectionAsync(
        AiProvider provider,
        string apiKey,
        string model,
        string baseUrl,
        CancellationToken ct = default)
    {
        if (provider == AiProvider.Offline)
            return (true, "Offline mode is ready — no API key needed.");

        var meta = AppSettings.Catalog[provider];
        if (meta.RequiresApiKey && string.IsNullOrWhiteSpace(apiKey))
            return (false, $"Paste your {meta.DisplayName} API key first, or switch to Offline mode.");

        try
        {
            var raw = await CompleteJsonAsync(
                provider, apiKey, model, string.IsNullOrWhiteSpace(baseUrl) ? meta.DefaultBaseUrl : baseUrl,
                "Reply with a tiny JSON object.", """Reply with {"status":"ok"} only.""", ct);
            return !string.IsNullOrWhiteSpace(raw)
                ? (true, $"Connected to {meta.DisplayName} ({model}).")
                : (false, "The provider returned an empty reply. Try selecting another model in Advanced.");
        }
        catch (Exception ex)
        {
            return (false, FriendlyError(provider, ex.Message));
        }
    }

    /// <summary>Queries the provider's live /models API and returns discovered models with modality capabilities.</summary>
    public static async Task<List<ModelInfo>> FetchModelsAsync(
        AiProvider provider,
        string apiKey,
        string baseUrl,
        CancellationToken ct = default)
    {
        var meta = AppSettings.Catalog[provider];
        var urlBase = (string.IsNullOrWhiteSpace(baseUrl) ? meta.DefaultBaseUrl : baseUrl).TrimEnd('/');

        if (provider == AiProvider.Offline)
            return [new ModelInfo("local-heat", SupportsText: true)];

        if (provider == AiProvider.Gemini)
        {
            if (string.IsNullOrWhiteSpace(apiKey))
                throw new ToolException("Paste your Google Gemini API key first so PeakCut can fetch the models your key unlocks.");

            using var resp = await Http.GetAsync($"{urlBase}/models?key={Uri.EscapeDataString(apiKey.Trim())}", ct);
            if (!resp.IsSuccessStatusCode)
                throw new ToolException(FriendlyError(provider, $"HTTP {(int)resp.StatusCode}"));

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var list = new List<ModelInfo>();
            if (doc.RootElement.TryGetProperty("models", out var arr))
            {
                foreach (var m in arr.EnumerateArray())
                {
                    var name = m.GetProperty("name").GetString() ?? "";
                    if (name.StartsWith("models/")) name = name[7..];
                    var supportsGen = m.TryGetProperty("supportedGenerationMethods", out var methods)
                                      && methods.EnumerateArray().Any(x => x.GetString() == "generateContent");
                    if (supportsGen && IsUsableGeminiTextModel(name))
                        list.Add(InferCapabilities(AiProvider.Gemini, name));
                }
            }
            return list.DistinctBy(x => x.Id).OrderByDescending(x => x.Id).ToList();
        }

        if (provider == AiProvider.Anthropic)
        {
            if (string.IsNullOrWhiteSpace(apiKey))
                throw new ToolException("Paste your Anthropic API key first so PeakCut can fetch live Claude models.");

            using var req = new HttpRequestMessage(HttpMethod.Get, $"{urlBase}/models");
            req.Headers.Add("x-api-key", apiKey.Trim());
            req.Headers.Add("anthropic-version", "2023-06-01");
            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
                throw new ToolException(FriendlyError(provider, $"HTTP {(int)resp.StatusCode}"));

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var list = new List<ModelInfo>();
            if (doc.RootElement.TryGetProperty("data", out var data))
                foreach (var m in data.EnumerateArray())
                    if (m.TryGetProperty("id", out var id) && id.GetString() is { } s)
                        list.Add(InferCapabilities(AiProvider.Anthropic, s));
            return list.DistinctBy(x => x.Id).ToList();
        }

        // OpenAI, OpenRouter, Groq, Ollama, CustomOpenAi -> GET /models
        using var req2 = new HttpRequestMessage(HttpMethod.Get, $"{urlBase}/models");
        if (!string.IsNullOrWhiteSpace(apiKey))
            req2.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
        using var resp2 = await Http.SendAsync(req2, ct);
        if (!resp2.IsSuccessStatusCode)
            throw new ToolException(FriendlyError(provider, $"HTTP {(int)resp2.StatusCode}"));

        using var doc2 = JsonDocument.Parse(await resp2.Content.ReadAsStringAsync(ct));
        var models = new List<ModelInfo>();
        if (doc2.RootElement.TryGetProperty("data", out var d2))
        {
            foreach (var m in d2.EnumerateArray())
            {
                if (!m.TryGetProperty("id", out var id) || id.GetString() is not { } s) continue;
                if (provider == AiProvider.OpenAI &&
                    !(s.StartsWith("gpt-", StringComparison.OrdinalIgnoreCase) || s.StartsWith("o1") || s.StartsWith("o3") || s.StartsWith("o4") || s.StartsWith("chatgpt-")))
                    continue;

                // OpenRouter exposes architecture.input_modalities directly
                if (provider == AiProvider.OpenRouter && m.TryGetProperty("architecture", out var arch) &&
                    arch.TryGetProperty("input_modalities", out var mods) && mods.ValueKind == JsonValueKind.Array)
                {
                    var set = mods.EnumerateArray().Select(x => x.GetString() ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);
                    models.Add(new ModelInfo(s,
                        SupportsText: set.Contains("text") || set.Count == 0,
                        SupportsImages: set.Contains("image"),
                        SupportsVideo: set.Contains("video"),
                        SupportsAudio: set.Contains("audio")));
                }
                else
                {
                    models.Add(InferCapabilities(provider, s));
                }
            }
        }
        return models.DistinctBy(x => x.Id).OrderBy(x => x.Id).Take(150).ToList();
    }

    public static ModelInfo InferCapabilities(AiProvider provider, string modelId)
    {
        var id = modelId.ToLowerInvariant();
        return provider switch
        {
            AiProvider.Gemini => new ModelInfo(modelId, SupportsText: true, SupportsImages: true, SupportsVideo: true, SupportsAudio: true),
            AiProvider.Anthropic => new ModelInfo(modelId, SupportsText: true, SupportsImages: true, SupportsVideo: false, SupportsAudio: false),
            AiProvider.OpenAI => new ModelInfo(modelId,
                SupportsText: true,
                SupportsImages: id.Contains("gpt-4") || id.Contains("gpt-5") || id.Contains("o3") || id.Contains("o4"),
                SupportsVideo: false,
                SupportsAudio: id.Contains("audio")),
            AiProvider.Groq => new ModelInfo(modelId, SupportsText: true, SupportsImages: id.Contains("vision") || id.Contains("scout") || id.Contains("maverick")),
            _ => new ModelInfo(modelId, SupportsText: true, SupportsImages: id.Contains("vision") || id.Contains("vl") || id.Contains("gemini") || id.Contains("claude") || id.Contains("gpt-4") || id.Contains("gpt-5"))
        };
    }

    /// <summary>Excludes image-gen, TTS, live-audio, robotics, and embedding variants from general clip-picking models.</summary>
    public static bool IsUsableGeminiTextModel(string modelId)
    {
        var id = modelId.ToLowerInvariant();
        if (!id.Contains("gemini")) return false;
        string[] excluded = ["image", "tts", "audio", "live", "embedding", "aqa", "robotics", "computer-use", "veo", "imagen", "lyria", "transcribe", "nano-banana", "deep-research"];
        return !excluded.Any(id.Contains);
    }

    /// <summary>Automatically picks the best available model from a live list (prefers stable fast multimodal flash/mini/sonnet models).</summary>
    public static string PickBestFallback(AiProvider provider, IReadOnlyList<ModelInfo> models)
    {
        if (models.Count == 0) return AppSettings.Catalog[provider].FallbackModel;

        if (provider == AiProvider.Gemini)
        {
            var clean = models.Where(m => IsUsableGeminiTextModel(m.Id)).ToList();
            var pool = clean.Count > 0 ? clean : models.ToList();
            // Prefer stable models over preview/exp, then newest flash/pro
            var ordered = pool
                .OrderByDescending(m => !m.Id.Contains("preview", StringComparison.OrdinalIgnoreCase) && !m.Id.Contains("exp", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(m => m.Id.Contains("flash", StringComparison.OrdinalIgnoreCase) && !m.Id.Contains("lite", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(m => m.Id, StringComparer.OrdinalIgnoreCase)
                .ToList();
            return ordered[0].Id;
        }

        var preferred = provider switch
        {
            AiProvider.OpenAI => new[] { "gpt-4.1-mini", "gpt-5-mini", "gpt-4.1", "o4-mini" },
            AiProvider.Anthropic => new[] { "sonnet", "haiku", "opus" },
            AiProvider.Groq => new[] { "llama-3.3-70b", "qwen", "llama" },
            AiProvider.OpenRouter => new[] { "gemini-2.5-flash", "claude", "gpt-4.1-mini" },
            _ => Array.Empty<string>()
        };
        foreach (var token in preferred)
        {
            var hit = models.FirstOrDefault(m => m.Id.Contains(token, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return hit.Id;
        }
        return models[0].Id;
    }

    private static string FriendlyError(AiProvider p, string raw)
    {
        var name = AppSettings.Catalog[p].DisplayName;
        if (raw.Contains("401") || raw.Contains("403") || raw.Contains("API_KEY_INVALID", StringComparison.OrdinalIgnoreCase))
            return $"{name} rejected the API key. Double-check the key in Settings or generate a fresh one.";
        if (raw.Contains("404") || raw.Contains("not found", StringComparison.OrdinalIgnoreCase))
            return $"That model was not found on {name}. Open Advanced and click 'Fetch Live Models' to pick an active model.";
        if (raw.Contains("429") || raw.Contains("quota", StringComparison.OrdinalIgnoreCase))
            return $"{name} rate limit reached. Wait a moment and retry, or switch to another provider/Offline mode.";
        if (raw.Contains("No such host", StringComparison.OrdinalIgnoreCase) || raw.Contains("refused", StringComparison.OrdinalIgnoreCase))
            return $"Could not reach {name}. Check your internet connection (or make sure Ollama is running if using local AI).";
        return $"{name} error: {Shorten(raw, 130)}";
    }

    private static async Task<string> CallGeminiMultimodalAsync(
        string apiKey, string model, string baseUrl, string systemPrompt, string userPrompt,
        IReadOnlyList<byte[]>? jpegFrames, byte[]? inlineMp4, CancellationToken ct)
    {
        var urlBase = (string.IsNullOrWhiteSpace(baseUrl) ? AppSettings.Catalog[AiProvider.Gemini].DefaultBaseUrl : baseUrl).TrimEnd('/');
        var url = $"{urlBase}/models/{Uri.EscapeDataString(model)}:generateContent?key={Uri.EscapeDataString(apiKey.Trim())}";

        var parts = new List<object> { new { text = userPrompt } };
        if (inlineMp4 is { Length: > 0 })
        {
            parts.Add(new { inline_data = new { mime_type = "video/mp4", data = Convert.ToBase64String(inlineMp4) } });
        }
        else if (jpegFrames is { Count: > 0 })
        {
            foreach (var jpg in jpegFrames)
                parts.Add(new { inline_data = new { mime_type = "image/jpeg", data = Convert.ToBase64String(jpg) } });
        }

        object genConfig = model.StartsWith("gemini-3", StringComparison.OrdinalIgnoreCase)
            ? new { temperature = 0.4, responseMimeType = "application/json", thinkingConfig = new { thinkingLevel = "LOW" } }
            : (model.StartsWith("gemini-2.5-flash", StringComparison.OrdinalIgnoreCase)
                ? new { temperature = 0.4, responseMimeType = "application/json", thinkingConfig = new { thinkingBudget = 0 } }
                : new { temperature = 0.4, responseMimeType = "application/json" });

        object bodyWithSystem = new
        {
            systemInstruction = new { parts = new[] { new { text = systemPrompt } } },
            contents = new[] { new { role = "user", parts = parts.ToArray() } },
            generationConfig = genConfig
        };

        using var resp = await Http.PostAsJsonAsync(url, bodyWithSystem, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);

        if ((int)resp.StatusCode == 400 &&
            (text.Contains("Developer instruction", StringComparison.OrdinalIgnoreCase) ||
             text.Contains("systemInstruction", StringComparison.OrdinalIgnoreCase) ||
             text.Contains("thinking", StringComparison.OrdinalIgnoreCase) ||
             text.Contains("JSON mode", StringComparison.OrdinalIgnoreCase)))
        {
            var inlineParts = new List<object> { new { text = $"{systemPrompt}\n\n{userPrompt}" } };
            inlineParts.AddRange(parts.Skip(1));
            object bodyInline = new
            {
                contents = new[] { new { role = "user", parts = inlineParts.ToArray() } },
                generationConfig = new { temperature = 0.4 }
            };
            using var retryResp = await Http.PostAsJsonAsync(url, bodyInline, ct);
            text = await retryResp.Content.ReadAsStringAsync(ct);
            if (!retryResp.IsSuccessStatusCode)
                throw new ToolException($"Gemini HTTP {(int)retryResp.StatusCode}: {Shorten(text, 220)}");
        }
        else if (!resp.IsSuccessStatusCode)
        {
            throw new ToolException($"Gemini HTTP {(int)resp.StatusCode}: {Shorten(text, 220)}");
        }

        using var doc = JsonDocument.Parse(text);
        return doc.RootElement
            .GetProperty("candidates")[0]
            .GetProperty("content")
            .GetProperty("parts")[0]
            .GetProperty("text")
            .GetString() ?? "{}";
    }

    private static async Task<string> CallAnthropicMultimodalAsync(
        string apiKey, string model, string baseUrl, string systemPrompt, string userPrompt,
        IReadOnlyList<byte[]>? jpegFrames, CancellationToken ct)
    {
        var urlBase = (string.IsNullOrWhiteSpace(baseUrl) ? AppSettings.Catalog[AiProvider.Anthropic].DefaultBaseUrl : baseUrl).TrimEnd('/');
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{urlBase}/messages");
        req.Headers.Add("x-api-key", apiKey.Trim());
        req.Headers.Add("anthropic-version", "2023-06-01");

        var contentBlocks = new List<object>();
        if (jpegFrames is { Count: > 0 })
        {
            foreach (var jpg in jpegFrames)
            {
                contentBlocks.Add(new
                {
                    type = "image",
                    source = new { type = "base64", media_type = "image/jpeg", data = Convert.ToBase64String(jpg) }
                });
            }
        }
        contentBlocks.Add(new { type = "text", text = userPrompt });

        var payload = new
        {
            model,
            max_tokens = 4096,
            temperature = 0.4,
            system = systemPrompt,
            messages = new[] { new { role = "user", content = contentBlocks.ToArray() } }
        };
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        using var resp = await Http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new ToolException($"Anthropic HTTP {(int)resp.StatusCode}: {Shorten(text, 220)}");

        using var doc = JsonDocument.Parse(text);
        foreach (var block in doc.RootElement.GetProperty("content").EnumerateArray())
            if (block.TryGetProperty("text", out var t)) return t.GetString() ?? "{}";
        return "{}";
    }

    private static async Task<string> CallOpenAiMultimodalAsync(
        AiProvider provider, string apiKey, string model, string baseUrl, string systemPrompt, string userPrompt,
        IReadOnlyList<byte[]>? jpegFrames, CancellationToken ct)
    {
        var urlBase = (string.IsNullOrWhiteSpace(baseUrl) ? AppSettings.Catalog[provider].DefaultBaseUrl : baseUrl).TrimEnd('/');
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{urlBase}/chat/completions");
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
        if (provider == AiProvider.OpenRouter)
        {
            req.Headers.Add("HTTP-Referer", "https://github.com/TanzeefAhamed/PeakCut");
            req.Headers.Add("X-Title", "PeakCut");
        }

        object userContent;
        if (jpegFrames is { Count: > 0 })
        {
            var items = new List<object> { new { type = "text", text = userPrompt } };
            foreach (var jpg in jpegFrames)
                items.Add(new { type = "image_url", image_url = new { url = $"data:image/jpeg;base64,{Convert.ToBase64String(jpg)}" } });
            userContent = items.ToArray();
        }
        else
        {
            userContent = userPrompt;
        }

        bool isReasoning = model.StartsWith("o1", StringComparison.OrdinalIgnoreCase)
                           || model.StartsWith("o3", StringComparison.OrdinalIgnoreCase)
                           || model.StartsWith("o4", StringComparison.OrdinalIgnoreCase);

        object payload = isReasoning
            ? new
            {
                model,
                messages = new object[]
                {
                    new { role = "system", content = systemPrompt },
                    new { role = "user", content = userContent }
                },
                response_format = new { type = "json_object" }
            }
            : new
            {
                model,
                temperature = 0.4,
                messages = new object[]
                {
                    new { role = "system", content = systemPrompt },
                    new { role = "user", content = userContent }
                },
                response_format = new { type = "json_object" }
            };

        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var resp = await Http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new ToolException($"{provider} HTTP {(int)resp.StatusCode}: {Shorten(text, 220)}");

        using var doc = JsonDocument.Parse(text);
        return doc.RootElement
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString() ?? "{}";
    }

    private static string Shorten(string s, int max = 140)
    {
        s = s.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return s.Length <= max ? s : s[..max] + "…";
    }
}
