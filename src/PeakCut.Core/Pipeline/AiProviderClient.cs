using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using PeakCut.Core.Tools;

namespace PeakCut.Core.Pipeline;

/// <summary>
/// Unified BYOK (Bring Your Own Key) client supporting Google Gemini, OpenAI, Anthropic Claude,
/// OpenRouter, Groq, Ollama, and any Custom OpenAI-compatible endpoint.
/// Includes live model discovery (GET /models) and connectivity tests.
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
        CancellationToken ct = default)
    {
        return provider switch
        {
            AiProvider.Gemini => await CallGeminiAsync(apiKey, model, baseUrl, systemPrompt, userPrompt, ct),
            AiProvider.Anthropic => await CallAnthropicAsync(apiKey, model, baseUrl, systemPrompt, userPrompt, ct),
            AiProvider.OpenAI or AiProvider.OpenRouter or AiProvider.Groq or AiProvider.Ollama or AiProvider.CustomOpenAi
                => await CallOpenAiCompatibleAsync(provider, apiKey, model, baseUrl, systemPrompt, userPrompt, ct),
            _ => throw new InvalidOperationException($"Provider {provider} does not support remote completion.")
        };
    }

    public static async Task<(bool Ok, string Message)> TestConnectionAsync(
        AiProvider provider,
        string apiKey,
        string model,
        string baseUrl,
        CancellationToken ct = default)
    {
        if (provider == AiProvider.Offline)
            return (true, "Offline Heat Picker is always ready ($0, local).");

        var meta = AppSettings.Catalog[provider];
        if (meta.RequiresApiKey && string.IsNullOrWhiteSpace(apiKey))
            return (false, $"Paste your {meta.DisplayName} API key first.");

        try
        {
            var raw = await CompleteJsonAsync(
                provider, apiKey, model, string.IsNullOrWhiteSpace(baseUrl) ? meta.DefaultBaseUrl : baseUrl,
                "Reply with a tiny JSON object.", """{"status":"ok"} — reply with {"status":"ok"} only.""", ct);
            return !string.IsNullOrWhiteSpace(raw)
                ? (true, $"Connected to {meta.DisplayName} ({model})!")
                : (false, "Empty response received.");
        }
        catch (Exception ex)
        {
            return (false, Shorten(ex.Message, 140));
        }
    }

    /// <summary>Queries the provider's live /models endpoint using the user's API key so they can pick any model they have access to.</summary>
    public static async Task<List<string>> FetchModelsAsync(
        AiProvider provider,
        string apiKey,
        string baseUrl,
        CancellationToken ct = default)
    {
        var meta = AppSettings.Catalog[provider];
        var urlBase = (string.IsNullOrWhiteSpace(baseUrl) ? meta.DefaultBaseUrl : baseUrl).TrimEnd('/');

        if (provider == AiProvider.Offline)
            return [.. meta.PresetModels];

        if (provider == AiProvider.Gemini)
        {
            if (string.IsNullOrWhiteSpace(apiKey)) return [.. meta.PresetModels];
            using var resp = await Http.GetAsync($"{urlBase}/models?key={Uri.EscapeDataString(apiKey.Trim())}", ct);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var list = new List<string>();
            if (doc.RootElement.TryGetProperty("models", out var arr))
            {
                foreach (var m in arr.EnumerateArray())
                {
                    var name = m.GetProperty("name").GetString() ?? "";
                    if (name.StartsWith("models/")) name = name[7..];
                    var supportsGen = m.TryGetProperty("supportedGenerationMethods", out var methods)
                                      && methods.EnumerateArray().Any(x => x.GetString() == "generateContent");
                    if (supportsGen && name.Contains("gemini", StringComparison.OrdinalIgnoreCase))
                        list.Add(name);
                }
            }
            return list.Count > 0 ? list.Distinct().OrderByDescending(x => x).ToList() : [.. meta.PresetModels];
        }

        if (provider == AiProvider.Anthropic)
        {
            if (string.IsNullOrWhiteSpace(apiKey)) return [.. meta.PresetModels];
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{urlBase}/models");
            req.Headers.Add("x-api-key", apiKey.Trim());
            req.Headers.Add("anthropic-version", "2023-06-01");
            using var resp = await Http.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var list = new List<string>();
            if (doc.RootElement.TryGetProperty("data", out var data))
                foreach (var m in data.EnumerateArray())
                    if (m.TryGetProperty("id", out var id) && id.GetString() is { } s) list.Add(s);
            return list.Count > 0 ? list.Distinct().ToList() : [.. meta.PresetModels];
        }

        // OpenAI, OpenRouter, Groq, Ollama, CustomOpenAi -> standard GET /models
        using var req2 = new HttpRequestMessage(HttpMethod.Get, $"{urlBase}/models");
        if (!string.IsNullOrWhiteSpace(apiKey))
            req2.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
        using var resp2 = await Http.SendAsync(req2, ct);
        resp2.EnsureSuccessStatusCode();
        using var doc2 = JsonDocument.Parse(await resp2.Content.ReadAsStringAsync(ct));
        var models = new List<string>();
        if (doc2.RootElement.TryGetProperty("data", out var d2))
        {
            foreach (var m in d2.EnumerateArray())
            {
                if (!m.TryGetProperty("id", out var id) || id.GetString() is not { } s) continue;
                // Keep chat/text models clean for OpenAI
                if (provider == AiProvider.OpenAI &&
                    !(s.StartsWith("gpt-") || s.StartsWith("o1") || s.StartsWith("o3") || s.StartsWith("o4") || s.StartsWith("chatgpt-")))
                    continue;
                models.Add(s);
            }
        }
        return models.Count > 0 ? models.Distinct().OrderBy(x => x).Take(120).ToList() : [.. meta.PresetModels];
    }

    private static async Task<string> CallGeminiAsync(
        string apiKey, string model, string baseUrl, string systemPrompt, string userPrompt, CancellationToken ct)
    {
        var urlBase = (string.IsNullOrWhiteSpace(baseUrl) ? AppSettings.Catalog[AiProvider.Gemini].DefaultBaseUrl : baseUrl).TrimEnd('/');
        var url = $"{urlBase}/models/{Uri.EscapeDataString(model)}:generateContent?key={Uri.EscapeDataString(apiKey.Trim())}";
        var body = new
        {
            systemInstruction = new { parts = new[] { new { text = systemPrompt } } },
            contents = new[] { new { role = "user", parts = new[] { new { text = userPrompt } } } },
            generationConfig = new
            {
                temperature = 0.45,
                responseMimeType = "application/json"
            }
        };

        using var resp = await Http.PostAsJsonAsync(url, body, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new ToolException($"Gemini HTTP {(int)resp.StatusCode}: {Shorten(text, 220)}");

        using var doc = JsonDocument.Parse(text);
        return doc.RootElement
            .GetProperty("candidates")[0]
            .GetProperty("content")
            .GetProperty("parts")[0]
            .GetProperty("text")
            .GetString() ?? "{}";
    }

    private static async Task<string> CallAnthropicAsync(
        string apiKey, string model, string baseUrl, string systemPrompt, string userPrompt, CancellationToken ct)
    {
        var urlBase = (string.IsNullOrWhiteSpace(baseUrl) ? AppSettings.Catalog[AiProvider.Anthropic].DefaultBaseUrl : baseUrl).TrimEnd('/');
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{urlBase}/messages");
        req.Headers.Add("x-api-key", apiKey.Trim());
        req.Headers.Add("anthropic-version", "2023-06-01");

        var payload = new
        {
            model,
            max_tokens = 4096,
            temperature = 0.45,
            system = systemPrompt,
            messages = new[] { new { role = "user", content = userPrompt } }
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

    private static async Task<string> CallOpenAiCompatibleAsync(
        AiProvider provider, string apiKey, string model, string baseUrl, string systemPrompt, string userPrompt, CancellationToken ct)
    {
        var urlBase = (string.IsNullOrWhiteSpace(baseUrl) ? AppSettings.Catalog[provider].DefaultBaseUrl : baseUrl).TrimEnd('/');
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{urlBase}/chat/completions");
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
        if (provider == AiProvider.OpenRouter)
        {
            req.Headers.Add("HTTP-Referer", "https://github.com/TanzeefAhamed/PeakCut");
            req.Headers.Add("X-Title", "PeakCut Studio");
        }

        // Reasoning models (o1/o3/o4) dislike temperature; omit temperature for those
        bool isReasoning = model.StartsWith("o1", StringComparison.OrdinalIgnoreCase)
                           || model.StartsWith("o3", StringComparison.OrdinalIgnoreCase)
                           || model.StartsWith("o4", StringComparison.OrdinalIgnoreCase);

        object payload = isReasoning
            ? new
            {
                model,
                messages = new[]
                {
                    new { role = "system", content = systemPrompt },
                    new { role = "user", content = userPrompt }
                },
                response_format = new { type = "json_object" }
            }
            : new
            {
                model,
                temperature = 0.45,
                messages = new[]
                {
                    new { role = "system", content = systemPrompt },
                    new { role = "user", content = userPrompt }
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
