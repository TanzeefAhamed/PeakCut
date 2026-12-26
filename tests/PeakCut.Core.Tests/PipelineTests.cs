using PeakCut.Core;
using PeakCut.Core.Library;
using PeakCut.Core.Pipeline;
using PeakCut.Core.Security;
using PeakCut.Core.Tools;
using Xunit;

namespace PeakCut.Core.Tests;

public sealed class PipelineTests
{
    [Fact]
    public void HeatAnalyzer_FindsLoudFastPeak()
    {
        int sr = 16000;
        var samples = new float[sr * 20];
        // Quiet baseline
        for (int i = 0; i < samples.Length; i++) samples[i] = 0.05f * MathF.Sin(i * 0.1f);
        // Loud spike at 10s-12s
        for (int i = sr * 10; i < sr * 12; i++) samples[i] = 0.8f * MathF.Sin(i * 0.1f);

        var words = new List<Word>();
        for (int i = 0; i < 8; i++)
            words.Add(new Word($"word{i}", 10.0 + i * 0.2, 10.15 + i * 0.2));

        var t = Transcriber.Build(words, 20.0);
        var heat = HeatAnalyzer.Analyze(samples, t, sr);

        Assert.Equal(20, heat.Points.Count);
        Assert.NotEmpty(heat.Peaks);
        Assert.InRange(heat.Peaks[0].Second, 9, 12);
        Assert.True(heat.Peaks[0].Heat > 1.5);
    }

    [Fact]
    public void CaptionGenerator_ChunksOneToThreeWordsWithYellowActiveWord()
    {
        var words = new List<Word>
        {
            new("Locked", 10.0, 10.3),
            new("up", 10.3, 10.5),
            new("nine", 10.5, 10.8),
            new("months.", 10.8, 11.2),
            new("Then", 11.4, 11.7),
            new("THIS!", 11.7, 12.1)
        };
        var t = Transcriber.Build(words, 30.0);
        var clip = new ClipCandidate { Index = 1, Start = 10.0, End = 13.0, Hook = "Locked up nine months" };

        var chunks = CaptionGenerator.ChunkWords(words);
        Assert.True(chunks.All(c => c.Words.Count is >= 1 and <= 3));

        var ass = CaptionGenerator.GenerateAss(t, clip, LayoutMode.Streamer, includeHookBanner: true, CaptionTheme.ViralYellow);
        Assert.Contains("PlayResX: 1080", ass);
        Assert.Contains("PlayResY: 1920", ass);
        Assert.Contains(@"{\c&H0000E5FF&", ass); // bright yellow active word
        Assert.Contains("LOCKED", ass);
        Assert.Contains("Locked up nine months", ass); // hook banner

        var blueAss = CaptionGenerator.GenerateAss(t, clip, LayoutMode.TalkingHead, false, CaptionTheme.PeakBlue);
        Assert.Contains(@"{\c&H00FE6432&", blueAss); // sampled logo Peak Blue (#3264FE) active word
    }

    [Fact]
    public void Settings_CatalogCoversAllProvidersAndPlatformPrompts()
    {
        foreach (var p in Enum.GetValues<AiProvider>())
            Assert.True(AppSettings.Catalog.ContainsKey(p));

        var words = new List<Word> { new("Insane", 1.0, 1.4), new("clutch!", 1.4, 1.9) };
        var t = Transcriber.Build(words, 25.0);
        var hm = new HeatMap { Points = [], Peaks = [new HeatPeak(1, 1.5)] };
        var (sys, user) = ClipPicker.BuildPrompts(t, hm, new JobOptions
        {
            Source = "vod.mp4",
            Platform = TargetPlatform.YouTubeShorts,
            Style = ContentStyle.GamingStream
        }, "Write MrBeast style hooks");

        Assert.Contains("YouTube Shorts", sys);
        Assert.Contains("MrBeast style hooks", sys);
        Assert.Contains("hashtags", sys);
        Assert.Contains("Insane clutch!", user);
    }

    [Fact]
    public void LayoutDetector_ClassifiesStreamerFacecamVsTalkingHead()
    {
        // Corner small facecam in 1920x1080 -> Streamer split
        var camFaces = Enumerable.Repeat(new RectI(120, 480, 140, 140), 6).ToList();
        var streamer = LayoutDetector.PlanFromFaces(1920, 1080, camFaces, LayoutMode.Auto);
        Assert.Equal(LayoutMode.Streamer, streamer.Mode);
        Assert.NotNull(streamer.Primary);
        Assert.NotNull(streamer.Secondary);
        Assert.Equal(0, streamer.Primary!.W % 2);
        Assert.Equal(0, streamer.Primary.H % 2);

        // Centered large face in 1920x1080 -> TalkingHead 9:16 crop
        var headFaces = Enumerable.Repeat(new RectI(720, 260, 480, 480), 6).ToList();
        var talking = LayoutDetector.PlanFromFaces(1920, 1080, headFaces, LayoutMode.Auto);
        Assert.Equal(LayoutMode.TalkingHead, talking.Mode);
        Assert.NotNull(talking.Primary);
        Assert.InRange(talking.Primary!.W, 600, 620);

        // No face -> Fit
        var none = LayoutDetector.PlanFromFaces(1920, 1080, [], LayoutMode.Auto);
        Assert.Equal(LayoutMode.Fit, none.Mode);
    }

    [Fact]
    public void ClipPicker_ExtractsFencedJsonAndSnapsToWords()
    {
        var words = new List<Word>();
        for (int i = 0; i < 60; i++)
            words.Add(new Word($"w{i}", i * 0.5, i * 0.5 + 0.4));
        var t = Transcriber.Build(words, 30.0);

        var fenced = """
        ```json
        {"clips":[{"start":2.2,"end":24.1,"title":"Insane Reaction","hook":"Wait for the ending","caption":"Crazy clip","score":8.5,"why":"Huge reaction peak."}]}
        ```
        """;
        var clips = ClipPicker.ParseAndValidate(fenced, t, new JobOptions { Source = "test.mp4", MinClipSeconds = 20 });
        Assert.Single(clips);
        Assert.Equal(8.5, clips[0].Score);
        Assert.Equal("Insane Reaction", clips[0].Title);
    }

    [Fact]
    public void VideoRenderer_EscapesWindowsAssPath()
    {
        var escaped = VideoRenderer.EscapeFilterPath(@"C:\Users\tanze\clip_01.ass");
        Assert.Equal(@"C\:/Users/tanze/clip_01.ass", escaped);
    }

    [Fact]
    public void Fetcher_ParsesUrlsAndYtDlpProgress()
    {
        Assert.True(Fetcher.LooksLikeUrl("https://www.youtube.com/watch?v=abc"));
        Assert.False(Fetcher.LooksLikeUrl(@"C:\Videos\stream.mp4"));
        Assert.Equal(0.423, Fetcher.ParseYtDlpPercent("[download]  42.3% of 15.2MiB at 3.1MiB/s"), 3);
    }

    [Fact]
    public void SecretProtector_EncryptsWithDpapiAndRoundTrips()
    {
        const string secret = "sk-test-fake-key-12345";
        var enc = SecretProtector.Protect(secret);
        Assert.NotEqual(secret, enc);
        Assert.True(SecretProtector.IsProtected(enc));
        Assert.Equal(secret, SecretProtector.Unprotect(enc));
        // Legacy plaintext still decrypts cleanly for transparent migration
        Assert.Equal(secret, SecretProtector.Unprotect(secret));
    }

    [Fact]
    public void AtomicFile_AndLibraryStore_WriteAtomicallyAndMigrateLegacyNonDestructively()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"peakcut_test_{Guid.NewGuid():N}");
        var legacyDir = Path.Combine(tempRoot, "legacy_jobs");
        var oldJob = Path.Combine(legacyDir, "20261226_120000");
        var libDir = Path.Combine(tempRoot, "Library");
        Directory.CreateDirectory(oldJob);

        try
        {
            var fakeClip = Path.Combine(oldJob, "clip_01.mp4");
            File.WriteAllText(fakeClip, "fake-mp4-data");
            var legacyManifest = new JobManifest
            {
                Id = "20261226_120000",
                Title = "Old GTA Stream",
                Source = "stream.mp4",
                AiProvider = "Local Heat Picker",
                Clips = [new ClipResult { Index = 1, Start = 0, End = 25, Title = "Funny Moment", Score = 7.8, ScoreScale = 10, VideoPath = fakeClip }]
            };
            AtomicFile.WriteJson(Path.Combine(oldJob, "manifest.json"), legacyManifest, LibraryStore.JsonOpts);

            int first = LibraryStore.MigrateLegacyJobs(libDir, legacyDir);
            Assert.Equal(1, first);
            // Originals MUST remain intact!
            Assert.True(File.Exists(fakeClip));
            Assert.True(File.Exists(Path.Combine(oldJob, "manifest.json")));

            // Re-running migration MUST be idempotent (0 duplicates)
            int second = LibraryStore.MigrateLegacyJobs(libDir, legacyDir);
            Assert.Equal(0, second);

            var projects = LibraryStore.LoadProjects(libDir);
            Assert.Single(projects);
            Assert.Equal("Old GTA Stream", projects[0].Title);
            Assert.True(File.Exists(Path.Combine(projects[0].ProjectDir, "source.json")));
            Assert.True(File.Exists(Path.Combine(projects[0].ProjectDir, "clips", "1", "clip.mp4")));
            Assert.True(File.Exists(Path.Combine(projects[0].ProjectDir, "clips", "1", "edit_plan.json")));
            Assert.True(File.Exists(Path.Combine(projects[0].ProjectDir, "clips", "1", "chat.json")));
            Assert.Equal("7.8 / 10", projects[0].Clips[0].FormattedScore);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void AiProviderClient_InfersCapabilitiesAndPicksBestFallback()
    {
        var gemini = AiProviderClient.InferCapabilities(AiProvider.Gemini, "gemini-2.5-flash");
        Assert.True(gemini.SupportsText && gemini.SupportsImages && gemini.SupportsVideo && gemini.SupportsAudio);

        var claude = AiProviderClient.InferCapabilities(AiProvider.Anthropic, "claude-sonnet-4-20250514");
        Assert.True(claude.SupportsText && claude.SupportsImages);
        Assert.False(claude.SupportsVideo);

        var best = AiProviderClient.PickBestFallback(AiProvider.OpenAI, [
            new ModelInfo("gpt-4o"),
            new ModelInfo("gpt-4.1-mini")
        ]);
        Assert.Equal("gpt-4.1-mini", best);

        // Must ignore image/tts/robotics specialized models and pick stable text/multimodal Gemini
        var bestGemini = AiProviderClient.PickBestFallback(AiProvider.Gemini, [
            new ModelInfo("gemini-3-flash-image-preview"),
            new ModelInfo("gemini-2.5-flash-preview-tts"),
            new ModelInfo("gemini-robotics-er-1.5-preview"),
            new ModelInfo("gemini-2.5-flash")
        ]);
        Assert.Equal("gemini-2.5-flash", bestGemini);

        var probe = AiProviderClient.BuildProbeOrder(AiProvider.Gemini, "gemini-flash-latest", [
            new ModelInfo("gemini-2.0-flash"),
            new ModelInfo("gemini-2.5-flash-lite"),
            new ModelInfo("gemini-2.5-flash")
        ]);
        Assert.Equal("gemini-2.5-flash", probe[0]);
        Assert.Equal("gemini-2.5-flash-lite", probe[1]);
    }

    [Fact]
    public void PlaybookLoader_ClampsRubricScoresEnforcesTikTok61AndFlagsOriginality()
    {
        var pb = PlaybookLoader.Load();
        Assert.Equal(100, pb.Weights.Total);

        var words = new List<Word> { new("Watch", 1, 2), new("this", 2, 3), new("play!", 3, 4) };
        var tx = Transcriber.Build(words, 120.0);

        var clip = new ClipCandidate
        {
            Start = 10, End = 40, Title = "Clutch", Hook = "",
            Rubric = new RubricBreakdown { Hook = 99, Emotion = 99, Standalone = 99, Payoff = 99, Shareability = 99, Pacing = 99 }
        };
        PlaybookLoader.EnforceHardRules(clip, pb, new JobOptions { Source = "v.mp4", HookBanner = false, MonetizeOnTikTok61Plus = true }, tx);

        Assert.Equal(100, clip.Score); // clamped to 25+20+15+15+15+10 = 100
        Assert.True(clip.Duration >= 61.0); // expanded for TikTok Creator Rewards
        Assert.True(clip.HasOriginalityWarning); // warned because no written hook banner
    }

    [Fact]
    public void VoiceActivityDetector_SplitsSpeechAndHandlesSilence()
    {
        int sr = 16000;
        var silent = new float[sr * 10];
        Assert.Empty(VoiceActivityDetector.DetectSpeechChunks(silent, sr));

        var audio = new float[sr * 40];
        // Active speech 2s-10s and 20s-30s
        for (int i = sr * 2; i < sr * 10; i++) audio[i] = 0.25f * MathF.Sin(i * 0.2f);
        for (int i = sr * 20; i < sr * 30; i++) audio[i] = 0.25f * MathF.Sin(i * 0.2f);
        var chunks = VoiceActivityDetector.DetectSpeechChunks(audio, sr, maxChunkSeconds: 12);
        Assert.Equal(2, chunks.Count);
    }

    [Fact]
    public void CandidateFinder_OverlapsChunksAndMergesDuplicates()
    {
        var lines = Enumerable.Range(0, 200)
            .Select(i => new TranscriptLine(i * 5, i * 5 + 4, $"Line {i}", i, i))
            .ToList();
        var tx = new Transcript { Words = [], Lines = lines, Duration = 1000 };

        var chunks = CandidateFinder.BuildOverlappingChunks(tx, chunkLen: 480, overlap: 45);
        Assert.True(chunks.Count >= 3);
        Assert.True(chunks[0].End > chunks[1].Start); // genuine overlap across boundaries

        var dups = new List<ClipCandidate>
        {
            new() { Start = 100, End = 135, Score = 82, SourceSignal = "llm+signals", MomentType = "reaction" },
            new() { Start = 104, End = 138, Score = 70, SourceSignal = "signals", MomentType = "reaction" },
            new() { Start = 400, End = 435, Score = 78, SourceSignal = "signals", MomentType = "story" }
        };
        var merged = CandidateFinder.MergeAndDeduplicate(dups, tx, 20, 60, maxKeep: 10);
        Assert.Equal(2, merged.Count);
    }

    [Fact]
    public void ClipJudge_SelectsDiverseNonOverlappingTop2()
    {
        var ranked = new List<ClipCandidate>
        {
            new() { Start = 10, End = 45, Score = 90, MomentType = "reaction" },
            new() { Start = 15, End = 50, Score = 88, MomentType = "story" },     // overlaps #1 -> skip
            new() { Start = 100, End = 135, Score = 86, MomentType = "reaction" }, // same type as #1
            new() { Start = 200, End = 235, Score = 84, MomentType = "humor" }     // distinct type!
        };
        var picked = ClipJudge.SelectDiverseTopN(ranked, 2);
        Assert.Equal(2, picked.Count);
        Assert.Equal("reaction", picked[0].MomentType);
        Assert.Equal("humor", picked[1].MomentType);
    }

    [Fact]
    public void PerformanceStore_SuggestsBalancedWeightsWithoutMutatingDisk()
    {
        var entries = new List<PostPerformanceEntry>
        {
            new() { Views = 50000, ViewedVsSwipedPct = 82, AvgPercentWatched = 95, Sends = 900, Rubric = new() { Hook = 24, Emotion = 18, Standalone = 12, Payoff = 13, Shareability = 14, Pacing = 8 } },
            new() { Views = 40000, ViewedVsSwipedPct = 78, AvgPercentWatched = 90, Sends = 700, Rubric = new() { Hook = 23, Emotion = 17, Standalone = 11, Payoff = 12, Shareability = 13, Pacing = 8 } },
            new() { Views = 1200, ViewedVsSwipedPct = 38, AvgPercentWatched = 45, Sends = 5, Rubric = new() { Hook = 10, Emotion = 15, Standalone = 14, Payoff = 12, Shareability = 7, Pacing = 9 } },
            new() { Views = 900, ViewedVsSwipedPct = 32, AvgPercentWatched = 40, Sends = 3, Rubric = new() { Hook = 9, Emotion = 14, Standalone = 14, Payoff = 11, Shareability = 6, Pacing = 9 } }
        };
        var sug = PerformanceStore.SuggestWeightAdjustments(entries, new RubricWeights());
        Assert.NotNull(sug);
        Assert.Equal(100, sug!.SuggestedWeights.Total);
        Assert.True(sug.SuggestedWeights.Hook > 25);
    }
}
