using System.Text.Json.Serialization;

namespace PeakCut.Core;

public sealed record Word(string Text, double Start, double End, float Probability = 1f)
{
    public double Mid => (Start + End) / 2;
}

public sealed record TranscriptLine(double Start, double End, string Text, int FirstWord, int LastWord);

public sealed class Transcript
{
    public required IReadOnlyList<Word> Words { get; init; }
    public required IReadOnlyList<TranscriptLine> Lines { get; init; }
    public string Language { get; init; } = "en";
    public double Duration { get; init; }
}

public sealed record HeatPoint(int Second, double Loudness, double WordsPerSecond, double Heat);

public sealed record HeatPeak(int Second, double Heat);

public sealed class HeatMap
{
    public required IReadOnlyList<HeatPoint> Points { get; init; }
    public required IReadOnlyList<HeatPeak> Peaks { get; init; }
    public double MaxHeat => Points.Count == 0 ? 0 : Points.Max(p => p.Heat);
}

public enum LayoutMode { Auto, Streamer, TalkingHead, Fit }

public enum AiProvider
{
    Gemini,
    OpenAI,
    Anthropic,
    OpenRouter,
    Groq,
    Ollama,
    CustomOpenAi,
    Offline
}

public enum TargetPlatform { Auto, TikTok, YouTubeShorts, InstagramReels }

public enum ContentStyle { Auto, GamingStream, PodcastTalkingHead, Educational, ComedyEntertainment }

public enum CaptionTheme { Auto, ViralYellow, PeakBlue, CleanMinimal, HormoziGreen }

public enum ClipStatus { Pending, Approved, Rejected }

/// <summary>Metadata & modality capabilities discovered for a live AI model.</summary>
public sealed record ModelInfo(
    string Id,
    bool SupportsText = true,
    bool SupportsImages = false,
    bool SupportsVideo = false,
    bool SupportsAudio = false)
{
    [JsonIgnore]
    public string CapabilitySummary
    {
        get
        {
            var caps = new List<string>();
            if (SupportsText) caps.Add("Text");
            if (SupportsImages) caps.Add("Images");
            if (SupportsVideo) caps.Add("Video");
            if (SupportsAudio) caps.Add("Audio");
            return string.Join(" · ", caps);
        }
    }
}

public sealed class ClipCandidate
{
    public int Index { get; set; }
    public double Start { get; set; }
    public double End { get; set; }
    public string Title { get; set; } = "";
    public string Hook { get; set; } = "";
    public string Caption { get; set; } = "";
    public string Hashtags { get; set; } = "";
    public double Score { get; set; }
    /// <summary>Score denominator (10 until Phase 2's 100-point rubric).</summary>
    public int ScoreScale { get; set; } = 10;
    public string Why { get; set; } = "";

    [JsonIgnore] public double Duration => End - Start;
}

public sealed record RectI(int X, int Y, int W, int H)
{
    public override string ToString() => $"{W}x{H}+{X}+{Y}";
}

public sealed class LayoutPlan
{
    public LayoutMode Mode { get; init; }
    public int SourceWidth { get; init; }
    public int SourceHeight { get; init; }
    public RectI? Primary { get; init; }
    public RectI? Secondary { get; init; }
    public int FacesSeen { get; init; }
    public string Reason { get; init; } = "";
}

public sealed class ClipResult
{
    public int Index { get; set; }
    public double Start { get; set; }
    public double End { get; set; }
    public string Title { get; set; } = "";
    public string Hook { get; set; } = "";
    public string Caption { get; set; } = "";
    public string Hashtags { get; set; } = "";
    public double Score { get; set; }
    /// <summary>10 for Phase 1 scores, 100 once Phase 2 rubric is active. Never fabricated by multiplying.</summary>
    public int ScoreScale { get; set; } = 10;
    public string Why { get; set; } = "";
    public LayoutMode Layout { get; set; }
    public string VideoPath { get; set; } = "";
    public string ThumbnailPath { get; set; } = "";
    public string EditPlanPath { get; set; } = "";
    public ClipStatus Status { get; set; } = ClipStatus.Pending;
    public double WatchedFraction { get; set; }

    [JsonIgnore] public double Duration => End - Start;
    [JsonIgnore] public string FormattedScore => ScoreScale >= 100 ? $"{Score:0} / 100" : $"{Score:0.0} / {ScoreScale}";
}

public sealed class SourceMetadata
{
    public string Input { get; set; } = "";
    public bool IsRemote { get; set; }
    public string Title { get; set; } = "";
    public double Duration { get; set; }
    public double AnalysedSeconds { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public string? LegacySourceId { get; set; }
}

public sealed class AnalysisRecord
{
    public HeatMap? Heat { get; set; }
    public string AiProvider { get; set; } = "";
    public Dictionary<string, double> StageSeconds { get; set; } = new();
    public double TotalSeconds { get; set; }
}

public sealed class EditPlanDocument
{
    public int Version { get; set; } = 1;
    public double Start { get; set; }
    public double End { get; set; }
    public LayoutMode Layout { get; set; }
    public CaptionTheme CaptionTheme { get; set; }
    public string HookText { get; set; } = "";
    public bool HookBannerEnabled { get; set; } = true;
}

public sealed class JobManifest
{
    public string Id { get; set; } = "";
    public string ProjectDir { get; set; } = "";
    public string? LegacySourceId { get; set; }
    public string Source { get; set; } = "";
    public string Title { get; set; } = "";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public double SourceDuration { get; set; }
    public double AnalysedSeconds { get; set; }
    public Dictionary<string, double> StageSeconds { get; set; } = new();
    public double TotalSeconds { get; set; }
    public List<ClipResult> Clips { get; set; } = new();
    public string ReviewSheetPath { get; set; } = "";
    public string AiProvider { get; set; } = "";
    public TargetPlatform Platform { get; set; } = TargetPlatform.Auto;
}

public sealed class JobOptions
{
    public required string Source { get; init; }
    public int MaxClips { get; init; } = 2;
    public double MinClipSeconds { get; init; } = 20;
    public double MaxClipSeconds { get; init; } = 60;
    public LayoutMode Layout { get; init; } = LayoutMode.Auto;
    public TargetPlatform Platform { get; init; } = TargetPlatform.Auto;
    public ContentStyle Style { get; init; } = ContentStyle.Auto;
    public CaptionTheme CaptionTheme { get; init; } = CaptionTheme.Auto;
    public double AnalyseFirstMinutes { get; init; }
    public bool HookBanner { get; init; } = true;
    public string? OutputRoot { get; init; }
}

public enum Stage { Fetch, Transcribe, Heat, Pick, Layouts, Render }

public enum StageState { Waiting, Running, Done, Failed, Skipped }

public sealed record PipelineEvent(Stage Stage, StageState State, double Progress, string Message, double ElapsedSeconds = 0)
{
    public object? Payload { get; init; }
}
