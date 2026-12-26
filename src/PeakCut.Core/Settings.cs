using System.Text.Json;
using System.Text.Json.Serialization;
using PeakCut.Core.Security;
using PeakCut.Core.Tools;
using Whisper.net.Ggml;

namespace PeakCut.Core;

public sealed class ProviderConfig
{
    /// <summary>Stored encrypted with Windows DPAPI (dpapi:...) on disk.</summary>
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public List<ModelInfo> LiveModels { get; set; } = [];
    public DateTime? ModelsFetchedUtc { get; set; }
}

public sealed record ProviderMeta(
    AiProvider Provider,
    string DisplayName,
    string DefaultBaseUrl,
    string FallbackModel,
    bool RequiresApiKey,
    string KeyUrl,
    string EnvVar,
    string Tagline);

public sealed class AppSettings
{
    public bool FirstRunCompleted { get; set; }
    public string LibraryFolder { get; set; } = "";

    public AiProvider ActiveProvider { get; set; } = AiProvider.Gemini;
    public Dictionary<AiProvider, ProviderConfig> Providers { get; set; } = new();
    public string CustomViralInstructions { get; set; } = "";

    public GgmlType WhisperModel { get; set; } = GgmlType.LargeV3Turbo;
    public QuantizationType WhisperQuantization { get; set; } = QuantizationType.Q5_0;
    public bool UseGpu { get; set; } = true;
    public string Language { get; set; } = "auto";
    public LayoutMode DefaultLayout { get; set; } = LayoutMode.Auto;
    public TargetPlatform DefaultPlatform { get; set; } = TargetPlatform.Auto;
    public ContentStyle DefaultStyle { get; set; } = ContentStyle.Auto;
    public CaptionTheme DefaultCaptionTheme { get; set; } = CaptionTheme.Auto;
    public int DefaultMaxClips { get; set; } = 2;
    public bool HookBanner { get; set; } = true;
    public string OutputRoot { get; set; } = "";

    /// <summary>
    /// Minimal provider endpoints & non-retired fallback IDs only. Live model lists and capabilities
    /// are fetched dynamically from each provider's /models API via AiProviderClient.FetchModelsAsync.
    /// </summary>
    public static readonly IReadOnlyDictionary<AiProvider, ProviderMeta> Catalog = new Dictionary<AiProvider, ProviderMeta>
    {
        [AiProvider.Gemini] = new(
            AiProvider.Gemini, "Google Gemini", "https://generativelanguage.googleapis.com/v1beta",
            "gemini-2.5-flash", true, "https://aistudio.google.com/apikey", "GEMINI_API_KEY",
            "Free tier at Google AI Studio · Fast text & video"),

        [AiProvider.OpenAI] = new(
            AiProvider.OpenAI, "OpenAI", "https://api.openai.com/v1",
            "gpt-4.1-mini", true, "https://platform.openai.com/api-keys", "OPENAI_API_KEY",
            "Fetch your account's live GPT / reasoning models"),

        [AiProvider.Anthropic] = new(
            AiProvider.Anthropic, "Anthropic Claude", "https://api.anthropic.com/v1",
            "claude-sonnet-4-20250514", true, "https://console.anthropic.com/settings/keys", "ANTHROPIC_API_KEY",
            "Fetch your account's live Claude models"),

        [AiProvider.OpenRouter] = new(
            AiProvider.OpenRouter, "OpenRouter", "https://openrouter.ai/api/v1",
            "google/gemini-2.5-flash", true, "https://openrouter.ai/keys", "OPENROUTER_API_KEY",
            "One key for 200+ live models across providers"),

        [AiProvider.Groq] = new(
            AiProvider.Groq, "Groq", "https://api.groq.com/openai/v1",
            "llama-3.3-70b-versatile", true, "https://console.groq.com/keys", "GROQ_API_KEY",
            "Free tier · Very fast cloud inference"),

        [AiProvider.Ollama] = new(
            AiProvider.Ollama, "Ollama (Local)", "http://localhost:11434/v1",
            "llama3.2", false, "https://ollama.com/download", "",
            "$0 local models on your own PC"),

        [AiProvider.CustomOpenAi] = new(
            AiProvider.CustomOpenAi, "Custom OpenAI-Compatible", "https://api.deepseek.com/v1",
            "deepseek-chat", false, "", "",
            "DeepSeek, xAI Grok, LM Studio, or any /v1 server"),

        [AiProvider.Offline] = new(
            AiProvider.Offline, "Offline (No AI Key)", "",
            "local-heat", false, "", "",
            "No key needed · Picks clips from loudness & speech speed")
    };

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string DefaultLibraryFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "PeakCut Library");

    public string ResolveLibraryFolder()
    {
        var path = !string.IsNullOrWhiteSpace(LibraryFolder)
            ? LibraryFolder
            : (!string.IsNullOrWhiteSpace(OutputRoot) ? OutputRoot : DefaultLibraryFolder);
        return AppPaths.Ensure(path);
    }

    public string ResolveOutputRoot() => ResolveLibraryFolder();

    public ProviderConfig GetProviderConfig(AiProvider p)
    {
        if (!Providers.TryGetValue(p, out var cfg))
        {
            var meta = Catalog[p];
            cfg = new ProviderConfig { Model = meta.FallbackModel, BaseUrl = meta.DefaultBaseUrl };
            Providers[p] = cfg;
        }
        else
        {
            var meta = Catalog[p];
            if (string.IsNullOrWhiteSpace(cfg.Model)) cfg.Model = meta.FallbackModel;
            if (string.IsNullOrWhiteSpace(cfg.BaseUrl)) cfg.BaseUrl = meta.DefaultBaseUrl;
        }
        return cfg;
    }

    public void SetApiKey(AiProvider p, string? plaintext)
    {
        var cfg = GetProviderConfig(p);
        cfg.ApiKey = SecretProtector.Protect(plaintext);
    }

    public string ResolveApiKey(AiProvider p)
    {
        var cfg = GetProviderConfig(p);
        var decrypted = SecretProtector.Unprotect(cfg.ApiKey);
        if (!string.IsNullOrWhiteSpace(decrypted)) return decrypted;
        var env = Catalog[p].EnvVar;
        return string.IsNullOrWhiteSpace(env) ? "" : (Environment.GetEnvironmentVariable(env) ?? "").Trim();
    }

    public bool HasStoredKey(AiProvider p) => !string.IsNullOrWhiteSpace(SecretProtector.Unprotect(GetProviderConfig(p).ApiKey));

    public bool HasUsableProvider(AiProvider p) =>
        !Catalog[p].RequiresApiKey || !string.IsNullOrWhiteSpace(ResolveApiKey(p));

    public ModelInfo? ActiveModelInfo()
    {
        var cfg = GetProviderConfig(ActiveProvider);
        return cfg.LiveModels.FirstOrDefault(m => string.Equals(m.Id, cfg.Model, StringComparison.OrdinalIgnoreCase));
    }

    public string ActiveSummary()
    {
        var meta = Catalog[ActiveProvider];
        var cfg = GetProviderConfig(ActiveProvider);
        return ActiveProvider == AiProvider.Offline ? "Offline (No AI Key)" : $"{meta.DisplayName} · {cfg.Model}";
    }

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(AppPaths.SettingsFile), JsonOpts);
                if (s != null)
                {
                    // Transparently upgrade any legacy plaintext keys to DPAPI on disk
                    bool migrated = false;
                    foreach (var kv in s.Providers)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Value.ApiKey) && !SecretProtector.IsProtected(kv.Value.ApiKey))
                        {
                            kv.Value.ApiKey = SecretProtector.Protect(kv.Value.ApiKey);
                            migrated = true;
                        }
                    }
                    if (migrated) s.Save();
                    return s;
                }
            }
        }
        catch { /* fall back to defaults */ }
        return new AppSettings();
    }

    public void Save()
    {
        // Always ensure keys are DPAPI-protected before hitting disk
        foreach (var kv in Providers)
        {
            if (!string.IsNullOrWhiteSpace(kv.Value.ApiKey) && !SecretProtector.IsProtected(kv.Value.ApiKey))
                kv.Value.ApiKey = SecretProtector.Protect(kv.Value.ApiKey);
        }
        AtomicFile.WriteJson(AppPaths.SettingsFile, this, JsonOpts);
    }
}
