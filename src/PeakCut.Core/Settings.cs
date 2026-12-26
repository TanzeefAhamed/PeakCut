using System.Text.Json;
using System.Text.Json.Serialization;
using PeakCut.Core.Tools;
using Whisper.net.Ggml;

namespace PeakCut.Core;

public sealed class ProviderConfig
{
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public List<string> CachedModels { get; set; } = [];
}

public sealed record ProviderMeta(
    AiProvider Provider,
    string DisplayName,
    string DefaultBaseUrl,
    string DefaultModel,
    string[] PresetModels,
    bool RequiresApiKey,
    string KeyUrl,
    string EnvVar,
    string Tagline);

public sealed class AppSettings
{
    public AiProvider ActiveProvider { get; set; } = AiProvider.Gemini;
    public Dictionary<AiProvider, ProviderConfig> Providers { get; set; } = new();
    public string CustomViralInstructions { get; set; } = "";

    public GgmlType WhisperModel { get; set; } = GgmlType.LargeV3Turbo;
    public QuantizationType WhisperQuantization { get; set; } = QuantizationType.Q5_0;
    public bool UseGpu { get; set; } = true;
    public string Language { get; set; } = "auto";
    public LayoutMode DefaultLayout { get; set; } = LayoutMode.Auto;
    public TargetPlatform DefaultPlatform { get; set; } = TargetPlatform.TikTok;
    public ContentStyle DefaultStyle { get; set; } = ContentStyle.GamingStream;
    public CaptionTheme DefaultCaptionTheme { get; set; } = CaptionTheme.ViralYellow;
    public int DefaultMaxClips { get; set; } = 4;
    public bool HookBanner { get; set; } = true;
    public string OutputRoot { get; set; } = "";

    public static readonly IReadOnlyDictionary<AiProvider, ProviderMeta> Catalog = new Dictionary<AiProvider, ProviderMeta>
    {
        [AiProvider.Gemini] = new(
            AiProvider.Gemini, "Google Gemini", "https://generativelanguage.googleapis.com/v1beta",
            "gemini-3.8-flash", ["gemini-3.8-flash", "gemini-2.5-flash", "gemini-2.5-pro", "gemini-3-pro-preview"],
            true, "https://aistudio.google.com/apikey", "GEMINI_API_KEY", "Free tier · Fast & strong JSON"),

        [AiProvider.OpenAI] = new(
            AiProvider.OpenAI, "OpenAI", "https://api.openai.com/v1",
            "gpt-4.1-mini", ["gpt-4.1-mini", "gpt-4.1", "gpt-4o-mini", "gpt-4o", "o4-mini"],
            true, "https://platform.openai.com/api-keys", "OPENAI_API_KEY", "GPT-4.1 / GPT-4o / o4-mini"),

        [AiProvider.Anthropic] = new(
            AiProvider.Anthropic, "Anthropic Claude", "https://api.anthropic.com/v1",
            "claude-sonnet-4-20250514", ["claude-sonnet-4-20250514", "claude-3-7-sonnet-latest", "claude-3-5-haiku-latest"],
            true, "https://console.anthropic.com/settings/keys", "ANTHROPIC_API_KEY", "Top-tier viral hook writing"),

        [AiProvider.OpenRouter] = new(
            AiProvider.OpenRouter, "OpenRouter (200+ Models)", "https://openrouter.ai/api/v1",
            "google/gemini-2.5-flash", ["google/gemini-2.5-flash", "anthropic/claude-sonnet-4", "openai/gpt-4.1-mini", "deepseek/deepseek-chat-v3-0324", "meta-llama/llama-3.3-70b-instruct:free"],
            true, "https://openrouter.ai/keys", "OPENROUTER_API_KEY", "One key for Claude, GPT, Gemini, DeepSeek"),

        [AiProvider.Groq] = new(
            AiProvider.Groq, "Groq (Ultra-Fast)", "https://api.groq.com/openai/v1",
            "llama-3.3-70b-versatile", ["llama-3.3-70b-versatile", "qwen-qwq-32b", "deepseek-r1-distill-llama-70b", "llama-3.1-8b-instant"],
            true, "https://console.groq.com/keys", "GROQ_API_KEY", "Free tier · Sub-second inference"),

        [AiProvider.Ollama] = new(
            AiProvider.Ollama, "Ollama (100% Local)", "http://localhost:11434/v1",
            "llama3.2", ["llama3.2", "qwen2.5:14b", "gemma3:12b", "mistral"],
            false, "https://ollama.com/download", "", "$0 local LLM · Runs on your GPU"),

        [AiProvider.CustomOpenAi] = new(
            AiProvider.CustomOpenAi, "Custom OpenAI-Compatible", "https://api.deepseek.com/v1",
            "deepseek-chat", ["deepseek-chat", "grok-3-mini", "local-model"],
            false, "", "", "DeepSeek, xAI Grok, LM Studio, vLLM"),

        [AiProvider.Offline] = new(
            AiProvider.Offline, "Offline Heat Picker", "",
            "local-heat", ["local-heat"],
            false, "", "", "No AI needed · Loudness + talking speed")
    };

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public ProviderConfig GetProviderConfig(AiProvider p)
    {
        if (!Providers.TryGetValue(p, out var cfg))
        {
            var meta = Catalog[p];
            cfg = new ProviderConfig { Model = meta.DefaultModel, BaseUrl = meta.DefaultBaseUrl };
            Providers[p] = cfg;
        }
        else
        {
            var meta = Catalog[p];
            if (string.IsNullOrWhiteSpace(cfg.Model)) cfg.Model = meta.DefaultModel;
            if (string.IsNullOrWhiteSpace(cfg.BaseUrl)) cfg.BaseUrl = meta.DefaultBaseUrl;
        }
        return cfg;
    }

    public string ResolveApiKey(AiProvider p)
    {
        var cfg = GetProviderConfig(p);
        if (!string.IsNullOrWhiteSpace(cfg.ApiKey)) return cfg.ApiKey.Trim();
        var env = Catalog[p].EnvVar;
        return string.IsNullOrWhiteSpace(env) ? "" : (Environment.GetEnvironmentVariable(env) ?? "").Trim();
    }

    public bool HasUsableProvider(AiProvider p) =>
        !Catalog[p].RequiresApiKey || !string.IsNullOrWhiteSpace(ResolveApiKey(p));

    public string ActiveSummary()
    {
        var meta = Catalog[ActiveProvider];
        var cfg = GetProviderConfig(ActiveProvider);
        return ActiveProvider == AiProvider.Offline ? "Offline Heat Picker" : $"{meta.DisplayName} · {cfg.Model}";
    }

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(AppPaths.SettingsFile), JsonOpts);
                if (s != null) return s;
            }
        }
        catch { /* fall back to defaults */ }
        return new AppSettings();
    }

    public void Save()
    {
        AppPaths.Ensure(Path.GetDirectoryName(AppPaths.SettingsFile)!);
        File.WriteAllText(AppPaths.SettingsFile, JsonSerializer.Serialize(this, JsonOpts));
    }

    public string ResolveOutputRoot() =>
        string.IsNullOrWhiteSpace(OutputRoot) ? AppPaths.Jobs : AppPaths.Ensure(OutputRoot);
}
