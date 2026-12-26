using System.Text.Json;
using System.Text.Json.Serialization;
using PeakCut.Core.Tools;
using Whisper.net.Ggml;

namespace PeakCut.Core;

public sealed class AppSettings
{
    public AiProvider Provider { get; set; } = AiProvider.GeminiApi;
    public string GeminiApiKey { get; set; } = "";
    public string GeminiModel { get; set; } = "gemini-3.8-flash";
    public GgmlType WhisperModel { get; set; } = GgmlType.LargeV3Turbo;
    public QuantizationType WhisperQuantization { get; set; } = QuantizationType.Q5_0;
    public bool UseGpu { get; set; } = true;
    public string Language { get; set; } = "auto";
    public LayoutMode DefaultLayout { get; set; } = LayoutMode.Auto;
    public int DefaultMaxClips { get; set; } = 4;
    public bool HookBanner { get; set; } = true;
    public string OutputRoot { get; set; } = "";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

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
