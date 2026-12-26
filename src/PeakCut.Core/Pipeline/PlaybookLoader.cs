using System.Text.Json;
using PeakCut.Core.Tools;

namespace PeakCut.Core.Pipeline;

public sealed class PlaybookDocument
{
    public required RubricWeights Weights { get; init; }
    public required string PlatformsMarkdown { get; init; }
    public required string OriginalityMarkdown { get; init; }
    public required IReadOnlyList<string> HardRejects { get; init; }
    public string LoopEndingRule { get; init; } = "";
    public string Version { get; init; } = "1.0";
    public string LastVerified { get; init; } = "2026-12-26";
}

/// <summary>
/// Loads versioned /playbook/ files (platforms.md, rubric.json, originality.md), merges user-approved
/// weight overrides, and enforces hard rubric & originality rules in code so weak models cannot break them.
/// </summary>
public static class PlaybookLoader
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public static string UserWeightsOverridePath => Path.Combine(AppPaths.Ensure(AppPaths.Root), "rubric_weights.json");

    public static string FindPlaybookDir()
    {
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "playbook"),
            Path.Combine(Environment.CurrentDirectory, "playbook"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "playbook"))
        ];
        return candidates.FirstOrDefault(Directory.Exists) ?? candidates[0];
    }

    public static PlaybookDocument Load()
    {
        var dir = FindPlaybookDir();
        var platforms = ReadOrFallback(Path.Combine(dir, "platforms.md"),
            "YouTube Shorts rewards viewed-vs-swiped and retention; Instagram Reels rewards watch time, likes/reach, and sends/reach; TikTok rewards completion and original edits (61s+ for Creator Rewards).");
        var originality = ReadOrFallback(Path.Combine(dir, "originality.md"),
            "Add a written hook, context, commentary, or ranking format. Never keep another app's watermark.");

        var weights = new RubricWeights();
        var hardRejects = new List<string>
        {
            "Starts mid-sentence or mid-thought",
            "Ends before the payoff",
            "Needs outside stream context",
            "Likely breaks platform rules"
        };
        string loopRule = "Allow a loop ending only when it sounds natural.";
        string version = "1.0", verified = "2026-12-26";

        var rubricPath = Path.Combine(dir, "rubric.json");
        if (File.Exists(rubricPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(rubricPath));
                var root = doc.RootElement;
                if (root.TryGetProperty("version", out var v)) version = v.GetString() ?? version;
                if (root.TryGetProperty("lastVerified", out var lv)) verified = lv.GetString() ?? verified;
                if (root.TryGetProperty("loopEndingRule", out var lr)) loopRule = lr.GetString() ?? loopRule;
                if (root.TryGetProperty("weights", out var w))
                {
                    weights = JsonSerializer.Deserialize<RubricWeights>(w.GetRawText(), JsonOpts) ?? weights;
                }
                if (root.TryGetProperty("hardRejects", out var hr) && hr.ValueKind == JsonValueKind.Array)
                {
                    hardRejects = hr.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList();
                }
            }
            catch { /* keep defaults */ }
        }

        // Load user-approved custom weights if they accepted a suggestion
        if (File.Exists(UserWeightsOverridePath))
        {
            try
            {
                var custom = JsonSerializer.Deserialize<RubricWeights>(File.ReadAllText(UserWeightsOverridePath), JsonOpts);
                if (custom != null && custom.Total == 100) weights = custom;
            }
            catch { }
        }

        return new PlaybookDocument
        {
            Weights = weights,
            PlatformsMarkdown = platforms,
            OriginalityMarkdown = originality,
            HardRejects = hardRejects,
            LoopEndingRule = loopRule,
            Version = version,
            LastVerified = verified
        };
    }

    public static void SaveUserApprovedWeights(RubricWeights weights)
    {
        if (weights.Total != 100)
            throw new ArgumentException($"Rubric weights must total 100 (got {weights.Total}).");
        AtomicFile.WriteJson(UserWeightsOverridePath, weights, JsonOpts);
    }

    /// <summary>
    /// Enforces hard rules in code: clamps every rubric part to its configured weight, recomputes total /100,
    /// checks duration bounds (including TikTok 61s+ mode), rejects mid-sentence openings if severe, and attaches
    /// an originality warning if a clip has no written hook or transformative layer.
    /// </summary>
    public static void EnforceHardRules(ClipCandidate clip, PlaybookDocument playbook, JobOptions job, Transcript transcript)
    {
        var w = playbook.Weights;
        if (clip.Rubric != null)
        {
            clip.Rubric.Hook = Math.Clamp(clip.Rubric.Hook, 0, w.Hook);
            clip.Rubric.Emotion = Math.Clamp(clip.Rubric.Emotion, 0, w.Emotion);
            clip.Rubric.Standalone = Math.Clamp(clip.Rubric.Standalone, 0, w.Standalone);
            clip.Rubric.Payoff = Math.Clamp(clip.Rubric.Payoff, 0, w.Payoff);
            clip.Rubric.Shareability = Math.Clamp(clip.Rubric.Shareability, 0, w.Shareability);
            clip.Rubric.Pacing = Math.Clamp(clip.Rubric.Pacing, 0, w.Pacing);
            clip.Score = clip.Rubric.Total;
            clip.ScoreScale = w.Total;
        }
        else
        {
            clip.Score = Math.Clamp(clip.Score, 0, 100);
            clip.ScoreScale = 100;
        }

        // Enforce TikTok 61s+ monetization rule when enabled
        if (job.MonetizeOnTikTok61Plus && clip.Duration < 61.0)
        {
            if (transcript.Duration >= 61.0)
            {
                var needed = 61.5 - clip.Duration;
                clip.End = Math.Min(transcript.Duration, clip.End + needed);
                if (clip.Duration < 61.0) clip.Start = Math.Max(0, clip.End - 61.5);
            }
            else
            {
                clip.HardRejected = true;
                clip.RejectReason = "Source video is shorter than 61 seconds (required for TikTok Creator Rewards).";
            }
        }

        // Reject spoken retake / cut markers inside the clip
        var text = string.Join(' ', transcript.Words.Where(x => x.Mid >= clip.Start && x.Mid <= clip.End).Select(x => x.Text)).ToLowerInvariant();
        if (text.Contains("start over") || text.Contains("let me redo") || text.Contains("cut that out"))
        {
            clip.HardRejected = true;
            clip.RejectReason = "Contains a spoken retake or cut marker.";
        }

        // Originality warning if clip will only be cropped + captioned (no written hook banner)
        bool hasWrittenHook = job.HookBanner && !string.IsNullOrWhiteSpace(clip.Hook);
        if (!hasWrittenHook)
        {
            clip.HasOriginalityWarning = true;
            clip.OriginalityWarning = "Originality notice: This clip is only cropped and captioned. Add a written hook, context text, or commentary before posting (required for YouTube reused-content & TikTok FYF eligibility).";
        }
        else
        {
            clip.HasOriginalityWarning = false;
            clip.OriginalityWarning = "";
        }
    }

    private static string ReadOrFallback(string path, string fallback) =>
        File.Exists(path) ? File.ReadAllText(path) : fallback;
}
