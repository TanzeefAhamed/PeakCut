using System.Diagnostics;
using System.Text.Json;
using PeakCut.Core.Library;
using PeakCut.Core.Tools;

namespace PeakCut.Core.Pipeline;

/// <summary>
/// Phase 2 full-video pipeline:
/// 1. Disk check + Fetch + 480p Proxy + 16 kHz Audio (cached)
/// 2. VAD + Chunked Whisper Transcription (each chunk cached atomically for crash/cancel resume)
/// 3. Rich 6-Channel Signals (Loudness, SpeechRate, VocalExcitement, FFmpeg scdet, FaceActivity, ChatSpike)
/// 4. Playbook-Driven Discovery (~10 candidates across entire video) + 100-pt Multimodal Judge + Head-to-Head Top 4 -> Best 2
/// 5. Face Layouts
/// 6. 1080x1920 Render + Captions + Originality Notice + Review Sheet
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

        // Disk space check before creating proxy / WAV
        ProxyAndDiskHelper.EnsureDiskSpace(libraryRoot);

        var playbook = PlaybookLoader.Load();
        var timings = new Dictionary<string, double>();

        void Emit(Stage st, StageState state, double p, string msg, double sec = 0, object? payload = null) =>
            progress?.Report(new PipelineEvent(st, state, p, msg, sec) { Payload = payload });

        bool resuming = !string.IsNullOrWhiteSpace(options.ResumeProjectDir) && Directory.Exists(options.ResumeProjectDir);
        string workId = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string tempDir = resuming ? options.ResumeProjectDir! : AppPaths.Ensure(Path.Combine(libraryRoot, $".work_{workId}"));
        string projectDir = tempDir;

        try
        {
            // ==================== 1. FETCH + LOW-RES PROXY (Resumable) ====================
            var sw = Stopwatch.StartNew();
            Emit(Stage.Fetch, StageState.Running, 0, "Checking disk space, video & audio…");

            MediaSource media;
            string proxyVideoPath = "";
            var existingSourcePath = Path.Combine(projectDir, "source.json");
            var existingWavPath = Path.Combine(projectDir, "audio.wav");

            if (resuming && File.Exists(existingSourcePath) && File.Exists(existingWavPath))
            {
                var srcMeta = JsonSerializer.Deserialize<SourceMetadata>(File.ReadAllText(existingSourcePath), LibraryStore.JsonOpts)!;
                media = new MediaSource
                {
                    Input = srcMeta.Input,
                    IsRemote = srcMeta.IsRemote,
                    VideoPath = srcMeta.IsRemote ? null : srcMeta.Input,
                    AudioWav = existingWavPath,
                    Title = srcMeta.Title,
                    Duration = srcMeta.Duration,
                    AnalysedSeconds = srcMeta.AnalysedSeconds
                };
                proxyVideoPath = !string.IsNullOrWhiteSpace(srcMeta.ProxyVideoPath) && File.Exists(srcMeta.ProxyVideoPath)
                    ? srcMeta.ProxyVideoPath
                    : "";
                Emit(Stage.Fetch, StageState.Done, 1, $"Resumed cached source: {media.Title}", 0.1);
            }
            else
            {
                media = await Fetcher.FetchAsync(options, tempDir, (p, m) => Emit(Stage.Fetch, StageState.Running, p * 0.7, m), ct);
                ProxyAndDiskHelper.EnsureDiskSpace(libraryRoot, media.Duration);

                projectDir = resuming ? tempDir : LibraryStore.CreateProjectDirectory(libraryRoot, media.Title, DateTime.UtcNow);
                var finalWav = Path.Combine(projectDir, "audio.wav");
                if (!string.Equals(media.AudioWav, finalWav, StringComparison.OrdinalIgnoreCase))
                {
                    File.Move(media.AudioWav, finalWav, overwrite: true);
                    foreach (var extra in Directory.GetFiles(tempDir))
                        File.Move(extra, Path.Combine(projectDir, Path.GetFileName(extra)), overwrite: true);
                    try { Directory.Delete(tempDir, recursive: true); } catch { }
                }

                // Create low-res 480p proxy for fast scene/face analysis & multimodal AI judging
                if (!media.IsRemote && !string.IsNullOrWhiteSpace(media.VideoPath) && File.Exists(media.VideoPath))
                {
                    Emit(Stage.Fetch, StageState.Running, 0.75, "Creating lightweight 480p analysis proxy…");
                    proxyVideoPath = await ProxyAndDiskHelper.EnsureProxyAsync(
                        media.VideoPath, projectDir, options.AnalyseFirstMinutes > 0 ? options.AnalyseFirstMinutes * 60 : 0,
                        p => Emit(Stage.Fetch, StageState.Running, 0.75 + p * 0.25, $"Creating 480p proxy ({p:P0})…"), ct);
                }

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
                    ProxyVideoPath = proxyVideoPath,
                    CreatedUtc = DateTime.UtcNow
                });
                timings["fetch"] = Math.Round(sw.Elapsed.TotalSeconds, 2);
                Emit(Stage.Fetch, StageState.Done, 1, $"{media.Title} ({media.AnalysedSeconds:0}s ready)", timings["fetch"]);
            }

            // ==================== 2. VAD + CHUNKED WHISPER (Cached & Resumable) ====================
            sw.Restart();
            var txCachePath = Path.Combine(projectDir, "transcript.json");
            var chunkCacheDir = Path.Combine(projectDir, "cache");
            Transcript transcript;
            if (File.Exists(txCachePath))
            {
                transcript = JsonSerializer.Deserialize<Transcript>(File.ReadAllText(txCachePath), LibraryStore.JsonOpts)!;
                Emit(Stage.Transcribe, StageState.Done, 1, $"Resumed cached transcript ({transcript.Words.Count} words)", 0.1, transcript);
            }
            else
            {
                Emit(Stage.Transcribe, StageState.Running, 0, "Running voice detection & local Whisper…");
                var txOpts = new TranscriberOptions
                {
                    Model = settings.WhisperModel,
                    Quantization = settings.WhisperQuantization,
                    UseGpu = settings.UseGpu,
                    Language = settings.Language
                };
                transcript = await Transcriber.TranscribeAsync(
                    media.AudioWav, txOpts, (p, m) => Emit(Stage.Transcribe, StageState.Running, p, m), ct, chunkCacheDir);
                LibraryStore.SaveTranscript(projectDir, transcript);
                timings["transcribe"] = Math.Round(sw.Elapsed.TotalSeconds, 2);
                Emit(Stage.Transcribe, StageState.Done, 1,
                    transcript.Words.Count > 0
                        ? $"{transcript.Words.Count} words ({Transcriber.LoadedRuntime ?? "cpu"})"
                        : "Silent / music-only audio detected",
                    timings["transcribe"], transcript);
            }

            // ==================== 3. RICH 6-CHANNEL SIGNALS (Cached) ====================
            sw.Restart();
            var sigCachePath = Path.Combine(projectDir, "signals.json");
            SignalProfile signals;
            if (File.Exists(sigCachePath))
            {
                signals = JsonSerializer.Deserialize<SignalProfile>(File.ReadAllText(sigCachePath), LibraryStore.JsonOpts)!;
                Emit(Stage.Heat, StageState.Done, 1, $"Resumed cached signals ({signals.Peaks.Count} peaks)", 0.1, signals);
            }
            else
            {
                Emit(Stage.Heat, StageState.Running, 0.2, "Measuring loudness, vocal bursts, scene cuts & faces…");
                var samples = Transcriber.ReadWav16kMono(media.AudioWav);
                // Ensure Haar cascade exists for face-reaction scanning
                try { await LayoutDetector.EnsureCascadeAsync(ct); } catch { }
                signals = await SignalAnalyzer.AnalyzeAsync(
                    samples, transcript,
                    !string.IsNullOrWhiteSpace(proxyVideoPath) ? proxyVideoPath : media.VideoPath,
                    media.IsRemote ? null : media.Input,
                    ct: ct);
                AtomicFile.WriteJson(sigCachePath, signals, LibraryStore.JsonOpts);
                timings["signals"] = Math.Round(sw.Elapsed.TotalSeconds, 2);
                var sigSummary = $"{signals.Peaks.Count} peak(s) · {signals.SceneChangesDetected} scene cut(s)" +
                                 (signals.UsedChatLog ? " · chat spikes" : "") +
                                 (signals.IsSilentOrMusicOnly ? " · visual/audio mode" : "");
                Emit(Stage.Heat, StageState.Done, 1, sigSummary, timings["signals"], signals);
            }

            // ==================== 4. ~10 CANDIDATES -> 100-PT MULTIMODAL JUDGE -> BEST 2 ====================
            sw.Restart();
            Emit(Stage.Pick, StageState.Running, 0.05, "Scanning entire video for ~10 candidate moments…");
            var candidatesPath = Path.Combine(projectDir, "candidates.json");
            List<ClipCandidate> candidates;
            if (File.Exists(candidatesPath))
            {
                candidates = JsonSerializer.Deserialize<List<ClipCandidate>>(File.ReadAllText(candidatesPath), LibraryStore.JsonOpts) ?? [];
            }
            else
            {
                candidates = await CandidateFinder.FindCandidatesAsync(
                    transcript, signals, options, settings, playbook,
                    (p, m) => Emit(Stage.Pick, StageState.Running, p * 0.4, m), ct);
                LibraryStore.SaveCandidates(projectDir, candidates);
            }

            Emit(Stage.Pick, StageState.Running, 0.42, $"Judging {candidates.Count} candidate(s) with 100-point rubric…");
            var outcome = await ClipJudge.JudgeAndSelectAsync(
                candidates, transcript, signals,
                !string.IsNullOrWhiteSpace(proxyVideoPath) ? proxyVideoPath : media.VideoPath,
                options, settings, playbook,
                (p, m) => Emit(Stage.Pick, StageState.Running, 0.42 + p * 0.58, m), ct);

            // Persist all judged candidates with their 100-pt breakdowns
            LibraryStore.SaveCandidates(projectDir, outcome.AllJudged);
            timings["pick"] = Math.Round(sw.Elapsed.TotalSeconds, 2);
            Emit(Stage.Pick, StageState.Done, 1,
                $"Best {outcome.SelectedFinal.Count} of {outcome.AllJudged.Count} via {outcome.ProviderUsed}",
                timings["pick"], outcome.SelectedFinal);

            // ==================== 5. LAYOUTS ====================
            sw.Restart();
            Emit(Stage.Layouts, StageState.Running, 0, "Detecting faces & vertical framing…");
            var clipSources = new List<(ClipCandidate Clip, string VideoPath, bool Trimmed, LayoutPlan Layout)>();
            for (int i = 0; i < outcome.SelectedFinal.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var c = outcome.SelectedFinal[i];
                var clipDir = LibraryStore.EnsureClipDirectory(projectDir, c.Index);
                string clipVideo;
                bool trimmed;
                if (media.IsRemote)
                {
                    var secPath = Path.Combine(clipDir, "source_section.mp4");
                    if (!File.Exists(secPath))
                    {
                        Emit(Stage.Layouts, StageState.Running, (double)i / Math.Max(1, outcome.SelectedFinal.Count), $"Downloading section {c.Index}/{outcome.SelectedFinal.Count}…");
                        await Fetcher.DownloadSectionAsync(media.Input, c.Start, c.End, secPath, null, ct);
                    }
                    clipVideo = secPath;
                    trimmed = true;
                }
                else
                {
                    clipVideo = media.VideoPath!;
                    trimmed = false;
                }

                Emit(Stage.Layouts, StageState.Running, (i + 0.5) / Math.Max(1, outcome.SelectedFinal.Count), $"Framing clip {c.Index}/{outcome.SelectedFinal.Count}…");
                var plan = await LayoutDetector.DetectAsync(
                    clipVideo, trimmed ? 0 : c.Start, trimmed ? c.Duration : c.End, options.Layout, ct);
                clipSources.Add((c, clipVideo, trimmed, plan));
            }
            timings["layouts"] = Math.Round(sw.Elapsed.TotalSeconds, 2);
            Emit(Stage.Layouts, StageState.Done, 1, $"Planned {clipSources.Count} vertical layout(s)", timings["layouts"]);

            // ==================== 6. RENDER ====================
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
                    ScoreScale = c.ScoreScale,
                    Rubric = c.Rubric,
                    MomentType = c.MomentType,
                    Why = c.Why,
                    HasOriginalityWarning = c.HasOriginalityWarning,
                    OriginalityWarning = c.OriginalityWarning,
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
                Signals = signals,
                CandidatesEvaluated = outcome.AllJudged.Count,
                AiProvider = outcome.ProviderUsed,
                SelectionNote = outcome.SelectionNote,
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
                AiProvider = outcome.ProviderUsed,
                SelectionNote = outcome.SelectionNote,
                Platform = options.Platform
            };

            manifest.ReviewSheetPath = ReviewSheetGenerator.Write(manifest, projectDir);
            LibraryStore.SaveManifest(projectDir, manifest);
            return manifest;
        }
        catch
        {
            if (!resuming && Directory.Exists(tempDir) && tempDir != projectDir)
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
