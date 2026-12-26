using System.Text.Json;
using PeakCut.Core.Tools;

namespace PeakCut.Core.Library;

/// <summary>
/// "Learn from results" tracker (Section 5): stores post-publish metrics (Views, Viewed vs Swiped %,
/// Avg % Watched, Sends) alongside each clip's 100-point rubric breakdown, compares what actually
/// matched real performance, and suggests weight changes — NEVER modifying weights without asking.
/// </summary>
public static class PerformanceStore
{
    public static string LogFile(string libraryRoot) => Path.Combine(AppPaths.Ensure(libraryRoot), "performance_log.json");

    public static List<PostPerformanceEntry> LoadAll(string libraryRoot)
    {
        var path = LogFile(libraryRoot);
        if (!File.Exists(path)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<PostPerformanceEntry>>(File.ReadAllText(path), LibraryStore.JsonOpts) ?? [];
        }
        catch { return []; }
    }

    public static void SaveEntry(string libraryRoot, PostPerformanceEntry entry)
    {
        var list = LoadAll(libraryRoot);
        list.RemoveAll(x => x.ProjectId == entry.ProjectId && x.ClipIndex == entry.ClipIndex);
        list.Add(entry);
        AtomicFile.WriteJson(LogFile(libraryRoot), list, LibraryStore.JsonOpts);
    }

    public static WeightSuggestion? SuggestWeightAdjustments(IReadOnlyList<PostPerformanceEntry> entries, RubricWeights current)
    {
        var withRubric = entries.Where(e => e.Rubric != null && e.Views > 0).ToList();
        if (withRubric.Count < 3) return null;

        // Compare top half vs bottom half of clips by combined real engagement (viewed%, watch%, sends/views)
        double Engagement(PostPerformanceEntry e) =>
            e.ViewedVsSwipedPct * 0.4 + e.AvgPercentWatched * 0.4 + Math.Min(100, (e.Sends / (double)Math.Max(1, e.Views)) * 2000.0) * 0.2;

        var sorted = withRubric.OrderByDescending(Engagement).ToList();
        int half = Math.Max(1, sorted.Count / 2);
        var winners = sorted.Take(half).ToList();
        var others = sorted.Skip(half).ToList();

        double Diff(Func<RubricBreakdown, int> sel, int max) =>
            (winners.Average(e => sel(e.Rubric!)) - others.Average(e => sel(e.Rubric!))) / Math.Max(1, max);

        var deltas = new Dictionary<string, double>
        {
            ["Hook"] = Diff(r => r.Hook, current.Hook),
            ["Emotion"] = Diff(r => r.Emotion, current.Emotion),
            ["Standalone"] = Diff(r => r.Standalone, current.Standalone),
            ["Payoff"] = Diff(r => r.Payoff, current.Payoff),
            ["Shareability"] = Diff(r => r.Shareability, current.Shareability),
            ["Pacing"] = Diff(r => r.Pacing, current.Pacing)
        };

        var strongest = deltas.OrderByDescending(kv => kv.Value).First();
        var weakest = deltas.OrderBy(kv => kv.Value).First();

        var suggested = new RubricWeights
        {
            Hook = current.Hook,
            Emotion = current.Emotion,
            Standalone = current.Standalone,
            Payoff = current.Payoff,
            Shareability = current.Shareability,
            Pacing = current.Pacing
        };

        var insights = new List<string>();
        if (strongest.Value > 0.05 && weakest.Value < strongest.Value - 0.05)
        {
            AdjustWeight(suggested, strongest.Key, +3);
            AdjustWeight(suggested, weakest.Key, -3);
            insights.Add($"Your top-performing shorts scored higher on {strongest.Key} (+{strongest.Value:P0} gap vs lower performers).");
            insights.Add($"Suggested tweak: move 3 points from {weakest.Key} to {strongest.Key} (keeps total at 100).");
        }
        else
        {
            insights.Add("Your current rubric weights already track your top posts evenly.");
        }

        // Direct platform metric insights
        double avgViewed = winners.Average(e => e.ViewedVsSwipedPct);
        double avgSendsRate = winners.Average(e => e.Sends / (double)Math.Max(1, e.Views));
        insights.Add($"Top clips averaged {avgViewed:0.0}% viewed-vs-swiped and {avgSendsRate:P2} sends per view across {withRubric.Count} logged posts.");

        return new WeightSuggestion
        {
            SuggestedWeights = suggested,
            Summary = $"Analyzed {withRubric.Count} logged post(s). Strongest predictor: {strongest.Key}.",
            Insights = insights
        };
    }

    private static void AdjustWeight(RubricWeights w, string name, int delta)
    {
        switch (name)
        {
            case "Hook": w.Hook = Math.Clamp(w.Hook + delta, 5, 45); break;
            case "Emotion": w.Emotion = Math.Clamp(w.Emotion + delta, 5, 40); break;
            case "Standalone": w.Standalone = Math.Clamp(w.Standalone + delta, 5, 30); break;
            case "Payoff": w.Payoff = Math.Clamp(w.Payoff + delta, 5, 30); break;
            case "Shareability": w.Shareability = Math.Clamp(w.Shareability + delta, 5, 35); break;
            case "Pacing": w.Pacing = Math.Clamp(w.Pacing + delta, 5, 25); break;
        }
        // Re-balance to exact 100
        int diff = 100 - w.Total;
        if (diff != 0) w.Hook = Math.Clamp(w.Hook + diff, 5, 45);
    }
}
