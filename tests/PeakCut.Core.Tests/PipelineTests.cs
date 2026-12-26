using PeakCut.Core;
using PeakCut.Core.Pipeline;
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
        Assert.Contains(@"{\c&H00FF6B2F&", blueAss); // electric blue active word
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
}
