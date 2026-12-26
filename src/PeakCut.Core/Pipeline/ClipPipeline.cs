using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using PeakCut.Core.Tools;

namespace PeakCut.Core.Pipeline;

/// <summary>
/// Orchestrates all 6 stages of the PeakCut pipeline:
/// FETCH -> TRANSCRIBE -> HEAT -> PICK -> LAYOUTS -> RENDER, plus Review Sheet generation and
/// locked-until-watched approval.
/// </summary>
public sealed class ClipPipeline
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public async Task<JobManifest> RunAsync(
        JobOptions options,
        AppSettings settings,
        IProgress<PipelineEvent>? progress = null,
        CancellationToken ct = default)
    {
        var totalSw = Stopwatch.StartNew();
        var root = string.IsNullOrWhiteSpace(options.OutputRoot)
            ? settings.ResolveOutputRoot()
            : AppPaths.Ensure(options.OutputRoot);

        var jobId = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var jobDir = AppPaths.Ensure(Path.Combine(root, jobId));
        var timings = new Dictionary<string, double>();

        void Emit(Stage st, StageState state, double p, string msg, double sec = 0, object? payload = null) =>
            progress?.Report(new PipelineEvent(st, state, p, msg, sec) { Payload = payload });

        // 1. FETCH
        var sw = Stopwatch.StartNew();
        Emit(Stage.Fetch, StageState.Running, 0, "Preparing source media…");
        var media = await Fetcher.FetchAsync(options, jobDir, (p, m) => Emit(Stage.Fetch, StageState.Running, p, m), ct);
        timings["fetch"] = Math.Round(sw.Elapsed.TotalSeconds, 2);
        Emit(Stage.Fetch, StageState.Done, 1, $"{media.Title} ({media.AnalysedSeconds:0}s analysed)", timings["fetch"]);

        // 2. TRANSCRIBE (local Whisper.net on GPU/CPU)
        sw.Restart();
        Emit(Stage.Transcribe, StageState.Running, 0, "Loading local Whisper model…");
        var txOpts = new TranscriberOptions
        {
            Model = settings.WhisperModel,
            Quantization = settings.WhisperQuantization,
            UseGpu = settings.UseGpu,
            Language = settings.Language
        };
        var transcript = await Transcriber.TranscribeAsync(media.AudioWav, txOpts, (p, m) => Emit(Stage.Transcribe, StageState.Running, p, m), ct);
        timings["transcribe"] = Math.Round(sw.Elapsed.TotalSeconds, 2);
        Emit(Stage.Transcribe, StageState.Done, 1, $"{transcript.Words.Count} words ({Transcriber.LoadedRuntime ?? "cpu"})", timings["transcribe"], transcript);

        // 3. HEAT (loudness + talking speed per second)
        sw.Restart();
        Emit(Stage.Heat, StageState.Running, 0.2, "Scoring loudness & talking speed…");
        var samples = Transcriber.ReadWav16kMono(media.AudioWav);
        var heat = HeatAnalyzer.Analyze(samples, transcript);
        timings["heat"] = Math.Round(sw.Elapsed.TotalSeconds, 2);
        Emit(Stage.Heat, StageState.Done, 1, $"{heat.Peaks.Count} hype peak(s) (max {heat.MaxHeat:0.00}x)", timings["heat"], heat);

        // 4. PICK (Gemini CLI / API / Offline)
        sw.Restart();
        Emit(Stage.Pick, StageState.Running, 0.1, "Picking viral moments…");
        var pick = await ClipPicker.PickAsync(transcript, heat, options, settings, (p, m) => Emit(Stage.Pick, StageState.Running, p, m), ct);
        timings["pick"] = Math.Round(sw.Elapsed.TotalSeconds, 2);
        var pickMsg = pick.Note == null
            ? $"{pick.Clips.Count} clip(s) via {pick.ProviderUsed}"
            : $"{pick.Clips.Count} clip(s) via {pick.ProviderUsed} · {pick.Note}";
        Emit(Stage.Pick, StageState.Done, 1, pickMsg, timings["pick"], pick.Clips);

        // 5. LAYOUTS (download sections if remote, then facecam / face detection)
        sw.Restart();
        Emit(Stage.Layouts, StageState.Running, 0, "Detecting facecam & framing…");
        var clipSources = new List<(ClipCandidate Clip, string VideoPath, bool Trimmed, LayoutPlan Layout)>();
        for (int i = 0; i < pick.Clips.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var c = pick.Clips[i];
            string clipVideo;
            bool trimmed;
            if (media.IsRemote)
            {
                var secPath = Path.Combine(jobDir, $"section_{c.Index:00}.mp4");
                Emit(Stage.Layouts, StageState.Running, (double)i / pick.Clips.Count, $"Downloading section {c.Index}/{pick.Clips.Count}…");
                clipVideo = await Fetcher.DownloadSectionAsync(media.Input, c.Start, c.End, secPath, null, ct);
                trimmed = true;
            }
            else
            {
                clipVideo = media.VideoPath!;
                trimmed = false;
            }

            Emit(Stage.Layouts, StageState.Running, (i + 0.5) / pick.Clips.Count, $"Scanning faces for clip {c.Index}/{pick.Clips.Count}…");
            var plan = await LayoutDetector.DetectAsync(
                clipVideo,
                trimmed ? 0 : c.Start,
                trimmed ? c.Duration : c.End,
                options.Layout,
                ct);
            clipSources.Add((c, clipVideo, trimmed, plan));
        }
        timings["layouts"] = Math.Round(sw.Elapsed.TotalSeconds, 2);
        Emit(Stage.Layouts, StageState.Done, 1, $"Planned {clipSources.Count} vertical layout(s)", timings["layouts"]);

        // 6. RENDER (captions + 1080x1920 NVENC/x264 encode)
        sw.Restart();
        Emit(Stage.Render, StageState.Running, 0, "Rendering vertical shorts…");
        var rendered = new List<ClipResult>();
        for (int i = 0; i < clipSources.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (c, clipVideo, trimmed, plan) = clipSources[i];
            var assPath = Path.Combine(jobDir, $"clip_{c.Index:00}.ass");
            var ass = CaptionGenerator.GenerateAss(transcript, c, plan.Mode, options.HookBanner, options.CaptionTheme);
            await File.WriteAllTextAsync(assPath, ass, ct);

            var (videoOut, thumbOut) = await VideoRenderer.RenderClipAsync(
                clipVideo, trimmed, c, plan, assPath, jobDir, settings.UseGpu,
                p => Emit(Stage.Render, StageState.Running, (i + p) / Math.Max(1, clipSources.Count), $"Rendering clip {c.Index}/{clipSources.Count} ({p:P0})"),
                ct);

            rendered.Add(new ClipResult
            {
                Index = c.Index,
                Start = c.Start,
                End = c.End,
                Title = c.Title,
                Hook = c.Hook,
                Caption = c.Caption,
                Hashtags = c.Hashtags,
                Score = c.Score,
                Why = c.Why,
                Layout = plan.Mode,
                VideoPath = videoOut,
                ThumbnailPath = thumbOut,
                Status = ClipStatus.Pending
            });
        }
        timings["render"] = Math.Round(sw.Elapsed.TotalSeconds, 2);
        Emit(Stage.Render, StageState.Done, 1, $"Rendered {rendered.Count} short(s)", timings["render"]);

        var manifest = new JobManifest
        {
            Id = jobId,
            Source = options.Source,
            Title = media.Title,
            CreatedUtc = DateTime.UtcNow,
            SourceDuration = Math.Round(media.Duration, 2),
            AnalysedSeconds = Math.Round(media.AnalysedSeconds, 2),
            StageSeconds = timings,
            TotalSeconds = Math.Round(totalSw.Elapsed.TotalSeconds, 2),
            Clips = rendered,
            AiProvider = pick.ProviderUsed,
            Platform = options.Platform
        };

        manifest.ReviewSheetPath = ReviewSheetGenerator.Write(manifest, jobDir);
        SaveManifest(manifest, jobDir);
        return manifest;
    }

    public static void SaveManifest(JobManifest manifest, string jobDir) =>
        File.WriteAllText(Path.Combine(jobDir, "manifest.json"), JsonSerializer.Serialize(manifest, JsonOpts));

    public static string ApproveClip(JobManifest manifest, ClipResult clip)
    {
        clip.Status = ClipStatus.Approved;
        var jobDir = Path.GetDirectoryName(clip.VideoPath)!;
        var approvedDir = AppPaths.Ensure(Path.Combine(jobDir, "approved"));
        var safeName = SanitizeFileName($"{clip.Index:00}_{clip.Title}") + ".mp4";
        var dest = Path.Combine(approvedDir, safeName);
        File.Copy(clip.VideoPath, dest, overwrite: true);
        File.WriteAllText(Path.ChangeExtension(dest, ".txt"),
            $"PLATFORM: {manifest.Platform}\nTITLE:\n{clip.Title}\n\nHOOK:\n{clip.Hook}\n\nCAPTION:\n{clip.Caption}\n\nHASHTAGS:\n{clip.Hashtags}\n\nSCORE: {clip.Score:0.0}/10\nWHY: {clip.Why}\n");
        SaveManifest(manifest, jobDir);
        return dest;
    }

    public static void RejectClip(JobManifest manifest, ClipResult clip)
    {
        clip.Status = ClipStatus.Rejected;
        var jobDir = Path.GetDirectoryName(clip.VideoPath)!;
        SaveManifest(manifest, jobDir);
    }

    public static List<JobManifest> LoadRecentJobs(AppSettings settings, int max = 12)
    {
        var root = settings.ResolveOutputRoot();
        if (!Directory.Exists(root)) return [];
        var list = new List<JobManifest>();
        foreach (var dir in Directory.GetDirectories(root).OrderByDescending(d => d))
        {
            var mf = Path.Combine(dir, "manifest.json");
            if (!File.Exists(mf)) continue;
            try
            {
                var m = JsonSerializer.Deserialize<JobManifest>(File.ReadAllText(mf), JsonOpts);
                if (m != null) list.Add(m);
            }
            catch { }
            if (list.Count >= max) break;
        }
        return list;
    }

    private static string SanitizeFileName(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        var clean = new string(name.Select(c => bad.Contains(c) ? '_' : c).ToArray()).Trim();
        return clean.Length > 60 ? clean[..60] : (clean.Length == 0 ? "clip" : clean);
    }
}
