using System.Text.Json.Serialization;

namespace PeakCut.Core;

/// <summary>A single transcribed word with timing in seconds (relative to the analysed audio).</summary>
public sealed record Word(string Text, double Start, double End, float Probability = 1f)
{
    public double Mid => (Start + End) / 2;
}

/// <summary>A readable transcript line (roughly one sentence) built from consecutive words.</summary>
public sealed record TranscriptLine(double Start, double End, string Text, int FirstWord, int LastWord);

public sealed class Transcript
{
    public required IReadOnlyList<Word> Words { get; init; }
    public required IReadOnlyList<TranscriptLine> Lines { get; init; }
    public string Language { get; init; } = "en";
    public double Duration { get; init; }
}

/// <summary>Per-second "hype" sample. Heat is normalised so the average second is ~1.0.</summary>
public sealed record HeatPoint(int Second, double Loudness, double WordsPerSecond, double Heat);

public sealed record HeatPeak(int Second, double Heat);

public sealed class HeatMap
{
    public required IReadOnlyList<HeatPoint> Points { get; init; }
    public required IReadOnlyList<HeatPeak> Peaks { get; init; }
    public double MaxHeat => Points.Count == 0 ? 0 : Points.Max(p => p.Heat);
}

public enum LayoutMode { Auto, Streamer, TalkingHead, Fit }

public enum AiProvider { GeminiCli, GeminiApi, Offline }

public enum ClipStatus { Pending, Approved, Rejected }

/// <summary>A clip chosen by the picker (before rendering).</summary>
public sealed class ClipCandidate
{
    public int Index { get; set; }
    public double Start { get; set; }
    public double End { get; set; }
    public string Title { get; set; } = "";
    public string Hook { get; set; } = "";
    public string Caption { get; set; } = "";
    public double Score { get; set; }
    public string Why { get; set; } = "";

    [JsonIgnore] public double Duration => End - Start;
}

public sealed record RectI(int X, int Y, int W, int H)
{
    public override string ToString() => $"{W}x{H}+{X}+{Y}";
}

/// <summary>How a clip is reframed into 9:16.</summary>
public sealed class LayoutPlan
{
    public LayoutMode Mode { get; init; }
    public int SourceWidth { get; init; }
    public int SourceHeight { get; init; }
    /// <summary>Streamer: facecam crop. TalkingHead: 9:16 face crop.</summary>
    public RectI? Primary { get; init; }
    /// <summary>Streamer: gameplay crop.</summary>
    public RectI? Secondary { get; init; }
    public int FacesSeen { get; init; }
    public string Reason { get; init; } = "";
}

/// <summary>A finished, rendered clip. Serialised to clips.json.</summary>
public sealed class ClipResult
{
    public int Index { get; set; }
    public double Start { get; set; }
    public double End { get; set; }
    public string Title { get; set; } = "";
    public string Hook { get; set; } = "";
    public string Caption { get; set; } = "";
    public double Score { get; set; }
    public string Why { get; set; } = "";
    public LayoutMode Layout { get; set; }
    public string VideoPath { get; set; } = "";
    public string ThumbnailPath { get; set; } = "";
    public ClipStatus Status { get; set; } = ClipStatus.Pending;
    public double WatchedFraction { get; set; }

    [JsonIgnore] public double Duration => End - Start;
}

public sealed class JobManifest
{
    public string Id { get; set; } = "";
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
}

public sealed class JobOptions
{
    /// <summary>URL (anything yt-dlp supports) or a local file path.</summary>
    public required string Source { get; init; }
    public int MaxClips { get; init; } = 4;
    public double MinClipSeconds { get; init; } = 20;
    public double MaxClipSeconds { get; init; } = 60;
    public LayoutMode Layout { get; init; } = LayoutMode.Auto;
    /// <summary>Only analyse the first N minutes (0 = everything).</summary>
    public double AnalyseFirstMinutes { get; init; }
    public bool HookBanner { get; init; } = true;
    public string? OutputRoot { get; init; }
}

public enum Stage { Fetch, Transcribe, Heat, Pick, Layouts, Render }

public enum StageState { Waiting, Running, Done, Failed, Skipped }

/// <summary>Progress event raised by the pipeline for UIs and the CLI.</summary>
public sealed record PipelineEvent(Stage Stage, StageState State, double Progress, string Message, double ElapsedSeconds = 0)
{
    public object? Payload { get; init; }
}
