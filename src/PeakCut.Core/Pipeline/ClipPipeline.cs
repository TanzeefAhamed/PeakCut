using System.Diagnostics;
using PeakCut.Core.Library;
using PeakCut.Core.Tools;

namespace PeakCut.Core.Pipeline;

/// <summary>
/// Orchestrates all 6 stages of the PeakCut pipeline and writes structured, atomic projects
/// inside Library/&lt;yyyy-MM-dd&gt;_&lt;name&gt;/ with clips/1/ and clips/2/.
/// </summary>
public sealed class ClipPipeline
{
    public async Task<JobManifest> RunAsync(
        JobOptions options,
        AppSettings settings,
        IProgress<PipelineEvent>? progress = null,
        CancellationToken ct = default)
    {
        var totalSw = Stopwatch.StartNew();
        var libraryRoot = string.IsNullOrWhiteSpace(options.OutputRoot)
            ? settings.ResolveLibraryFolder()
            : AppPaths.Ensure(options.OutputRoot);

        // Stage into a temp work folder inside library first, then rename/organize cleanly once title is known
        var workId = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var tempDir = AppPaths.Ensure(Path.Combine(libraryRoot, $".work_{workId}"));
        var timings = new Dictionary<string, double>();

        void Emit(Stage st, StageState state, double p, string msg, double sec = 0, object? payload = null) =>
            progress?.Report(new PipelineEvent(st, state, p, msg, sec) { Payload = payload });

        string projectDir = tempDir;
        try
        {
            // 1. FETCH
            var sw = Stopwatch.StartNew();
            Emit(Stage.Fetch, StageState.Running, 0, "Checking video and extracting audio…");
            var media = await Fetcher.FetchAsync(options, tempDir, (p, m) => Emit(Stage.Fetch, StageState.Running, p, m), ct);
            timings["fetch"] = Math.Round(sw.Elapsed.TotalSeconds, 2);

            projectDir = LibraryStore.CreateProjectDirectory(libraryRoot, media.Title, DateTime.UtcNow);
            var finalWav = Path.Combine(projectDir, "audio.wav");
            File.Move(media.AudioWav, finalWav, overwrite: true);
            foreach (var extra in Directory.GetFiles(tempDir))
            {
                var dest = Path.Combine(projectDir, Path.GetFileName(extra));
                File.Move(extra, dest, overwrite: true);
            }
            try { Directory.Delete(tempDir, recursive: true); } catch { }
            media = new MediaSource
            {
                Input = media.Input,
                IsRemote = media.IsRemote,
                VideoPath = media.VideoPath,
                AudioWav = finalWav,
                Title = media.Title,
                Duration = media.Duration,
                AnalysedSeconds = media.AnalysedSeconds
            };

            LibraryStore.SaveSource(projectDir, new SourceMetadata
            {
                Input = media.Input,
                IsRemote = media.IsRemote,
                Title = media.Title,
                Duration = Math.Round(media.Duration, 2),
                AnalysedSeconds = Math.Round(media.AnalysedSeconds, 2),
                CreatedUtc = DateTime.UtcNow
            });
            Emit(Stage.Fetch, StageState.Done, 1, $"{media.Title} ({media.AnalysedSeconds:0}s ready)", timings["fetch"]);

            // 2. TRANSCRIBE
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
            LibraryStore.SaveTranscript(projectDir, transcript);
            timings["transcribe"] = Math.Round(sw.Elapsed.TotalSeconds, 2);
            Emit(Stage.Transcribe, StageState.Done, 1, $"{transcript.Words.Count} words ({Transcriber.LoadedRuntime ?? "cpu"})", timings["transcribe"], transcript);

            // 3. HEAT
            sw.Restart();
            Emit(Stage.Heat, StageState.Running, 0.2, "Measuring loudness & speech energy…");
            var samples = Transcriber.ReadWav16kMono(media.AudioWav);
            var heat = HeatAnalyzer.Analyze(samples, transcript);
            timings["heat"] = Math.Round(sw.Elapsed.TotalSeconds, 2);
            Emit(Stage.Heat, StageState.Done, 1, $"{heat.Peaks.Count} energy peak(s)", timings["heat"], heat);

            // 4. PICK
            sw.Restart();
            Emit(Stage.Pick, StageState.Running, 0.1, "Finding the best moments…");
            var pick = await ClipPicker.PickAsync(transcript, heat, options, settings, (p, m) => Emit(Stage.Pick, StageState.Running, p, m), ct);
            LibraryStore.SaveCandidates(projectDir, pick.Clips);
            timings["pick"] = Math.Round(sw.Elapsed.TotalSeconds, 2);
            var pickMsg = pick.Note == null
                ? $"Picked {pick.Clips.Count} clip(s) via {pick.ProviderUsed}"
                : $"Picked {pick.Clips.Count} clip(s) via {pick.ProviderUsed} · {pick.Note}";
            Emit(Stage.Pick, StageState.Done, 1, pickMsg, timings["pick"], pick.Clips);

            // 5. LAYOUTS
            sw.Restart();
            Emit(Stage.Layouts, StageState.Running, 0, "Framing faces & vertical layouts…");
            var clipSources = new List<(ClipCandidate Clip, string VideoPath, bool Trimmed, LayoutPlan Layout)>();
            for (int i = 0; i < pick.Clips.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var c = pick.Clips[i];
                var clipDir = LibraryStore.EnsureClipDirectory(projectDir, c.Index);
                string clipVideo;
                bool trimmed;
                if (media.IsRemote)
                {
                    var secPath = Path.Combine(clipDir, "source_section.mp4");
                    Emit(Stage.Layouts, StageState.Running, (double)i / Math.Max(1, pick.Clips.Count), $"Downloading section {c.Index}/{pick.Clips.Count}…");
                    clipVideo = await Fetcher.DownloadSectionAsync(media.Input, c.Start, c.End, secPath, null, ct);
                    trimmed = true;
                }
                else
                {
                    clipVideo = media.VideoPath!;
                    trimmed = false;
                }

                Emit(Stage.Layouts, StageState.Running, (i + 0.5) / Math.Max(1, pick.Clips.Count), $"Detecting framing for clip {c.Index}/{pick.Clips.Count}…");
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

            // 6. RENDER
            sw.Restart();
            Emit(Stage.Render, StageState.Running, 0, "Rendering vertical shorts…");
            var rendered = new List<ClipResult>();
            for (int i = 0; i < clipSources.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var (c, clipVideo, trimmed, plan) = clipSources[i];
                var clipDir = LibraryStore.EnsureClipDirectory(projectDir, c.Index);
                var assPath = Path.Combine(clipDir, "captions.ass");
                var ass = CaptionGenerator.GenerateAss(transcript, c, plan.Mode, options.HookBanner, options.CaptionTheme);
                AtomicFile.WriteAllText(assPath, ass);

                var (videoOut, thumbOut) = await VideoRenderer.RenderClipAsync(
                    clipVideo, trimmed, c, plan, assPath, clipDir, settings.UseGpu,
                    p => Emit(Stage.Render, StageState.Running, (i + p) / Math.Max(1, clipSources.Count), $"Rendering clip {c.Index}/{clipSources.Count} ({p:P0})"),
                    ct);

                var result = new ClipResult
                {
                    Index = c.Index,
                    Start = c.Start,
                    End = c.End,
                    Title = c.Title,
                    Hook = c.Hook,
                    Caption = c.Caption,
                    Hashtags = c.Hashtags,
                    Score = c.Score,
                    ScoreScale = c.ScoreScale > 0 ? c.ScoreScale : 10,
                    Why = c.Why,
                    Layout = plan.Mode,
                    VideoPath = videoOut,
                    ThumbnailPath = thumbOut,
                    Status = ClipStatus.Pending
                };

                LibraryStore.SaveClipScaffold(clipDir, result, new EditPlanDocument
                {
                    Start = c.Start,
                    End = c.End,
                    Layout = plan.Mode,
                    CaptionTheme = options.CaptionTheme == CaptionTheme.Auto ? CaptionTheme.ViralYellow : options.CaptionTheme,
                    HookText = c.Hook,
                    HookBannerEnabled = options.HookBanner
                });
                rendered.Add(result);
            }
            timings["render"] = Math.Round(sw.Elapsed.TotalSeconds, 2);
            Emit(Stage.Render, StageState.Done, 1, $"Rendered {rendered.Count} short(s)", timings["render"]);

            var totalSeconds = Math.Round(totalSw.Elapsed.TotalSeconds, 2);
            LibraryStore.SaveAnalysis(projectDir, new AnalysisRecord
            {
                Heat = heat,
                AiProvider = pick.ProviderUsed,
                StageSeconds = timings,
                TotalSeconds = totalSeconds
            });

            var manifest = new JobManifest
            {
                Id = Path.GetFileName(projectDir),
                ProjectDir = projectDir,
                Source = options.Source,
                Title = media.Title,
                CreatedUtc = DateTime.UtcNow,
                SourceDuration = Math.Round(media.Duration, 2),
                AnalysedSeconds = Math.Round(media.AnalysedSeconds, 2),
                StageSeconds = timings,
                TotalSeconds = totalSeconds,
                Clips = rendered,
                AiProvider = pick.ProviderUsed,
                Platform = options.Platform
            };

            manifest.ReviewSheetPath = ReviewSheetGenerator.Write(manifest, projectDir);
            LibraryStore.SaveManifest(projectDir, manifest);
            return manifest;
        }
        catch
        {
            if (Directory.Exists(tempDir) && tempDir != projectDir)
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            throw;
        }
    }

    public static string ApproveClip(JobManifest manifest, ClipResult clip, string? customDestPath = null)
    {
        clip.Status = ClipStatus.Approved;
        var projectDir = !string.IsNullOrWhiteSpace(manifest.ProjectDir)
            ? manifest.ProjectDir
            : Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(clip.VideoPath)!)!)!;

        string dest;
        if (!string.IsNullOrWhiteSpace(customDestPath))
        {
            dest = customDestPath;
            var dir = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        }
        else
        {
            var approvedDir = AppPaths.Ensure(Path.Combine(projectDir, "exports"));
            var safeName = LibraryStore.SanitizeFolderName($"{clip.Index:00}_{clip.Title}") + ".mp4";
            dest = Path.Combine(approvedDir, safeName);
        }

        File.Copy(clip.VideoPath, dest, overwrite: true);
        AtomicFile.WriteAllText(Path.ChangeExtension(dest, ".txt"),
            $"PLATFORM: {manifest.Platform}\nTITLE:\n{clip.Title}\n\nHOOK:\n{clip.Hook}\n\nCAPTION:\n{clip.Caption}\n\nHASHTAGS:\n{clip.Hashtags}\n\nSCORE: {clip.FormattedScore}\nWHY: {clip.Why}\n");
        LibraryStore.SaveManifest(projectDir, manifest);
        return dest;
    }

    public static void RejectClip(JobManifest manifest, ClipResult clip)
    {
        clip.Status = ClipStatus.Rejected;
        var projectDir = !string.IsNullOrWhiteSpace(manifest.ProjectDir)
            ? manifest.ProjectDir
            : Path.GetDirectoryName(clip.VideoPath)!;
        LibraryStore.SaveManifest(projectDir, manifest);
    }

    public static List<JobManifest> LoadRecentJobs(AppSettings settings, int max = 50) =>
        LibraryStore.LoadProjects(settings.ResolveLibraryFolder(), max);
}
