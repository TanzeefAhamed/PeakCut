using System.Text.Json;
using System.Text.Json.Serialization;
using PeakCut.Core.Tools;

namespace PeakCut.Core.Library;

/// <summary>
/// Manages the PeakCut Library on disk:
///   Library/&lt;yyyy-MM-dd&gt;_&lt;name&gt;/
///     source.json
///     transcript.json
///     analysis.json
///     candidates.json
///     manifest.json
///     review.html
///     clips/1/{clip.mp4, thumb.jpg, captions.ass, edit_plan.json, chat.json, meta.json, versions/}
///     clips/2/{...}
/// All JSON writes are atomic. Also non-destructively migrates legacy %LOCALAPPDATA%\PeakCut\jobs.
/// </summary>
public static class LibraryStore
{
    public static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string CreateProjectDirectory(string libraryRoot, string sourceTitle, DateTime? dateUtc = null)
    {
        AppPaths.Ensure(libraryRoot);
        var date = (dateUtc ?? DateTime.UtcNow).ToLocalTime().ToString("yyyy-MM-dd");
        var slug = SanitizeFolderName(sourceTitle);
        var baseName = $"{date}_{slug}";
        var candidate = Path.Combine(libraryRoot, baseName);
        int n = 2;
        while (Directory.Exists(candidate))
        {
            candidate = Path.Combine(libraryRoot, $"{baseName}_{n++}");
        }
        Directory.CreateDirectory(candidate);
        return candidate;
    }

    public static string EnsureClipDirectory(string projectDir, int clipIndex)
    {
        var dir = Path.Combine(projectDir, "clips", clipIndex.ToString());
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, "versions"));
        return dir;
    }

    public static void SaveSource(string projectDir, SourceMetadata source) =>
        AtomicFile.WriteJson(Path.Combine(projectDir, "source.json"), source, JsonOpts);

    public static void SaveTranscript(string projectDir, Transcript transcript) =>
        AtomicFile.WriteJson(Path.Combine(projectDir, "transcript.json"), transcript, JsonOpts);

    public static void SaveAnalysis(string projectDir, AnalysisRecord analysis) =>
        AtomicFile.WriteJson(Path.Combine(projectDir, "analysis.json"), analysis, JsonOpts);

    public static void SaveCandidates(string projectDir, IReadOnlyList<ClipCandidate> candidates) =>
        AtomicFile.WriteJson(Path.Combine(projectDir, "candidates.json"), candidates, JsonOpts);

    public static void SaveClipScaffold(string clipDir, ClipResult clip, EditPlanDocument plan)
    {
        var editPath = Path.Combine(clipDir, "edit_plan.json");
        clip.EditPlanPath = editPath;
        AtomicFile.WriteJson(editPath, plan, JsonOpts);
        AtomicFile.WriteJson(Path.Combine(clipDir, "meta.json"), clip, JsonOpts);
        var chatPath = Path.Combine(clipDir, "chat.json");
        if (!File.Exists(chatPath)) AtomicFile.WriteAllText(chatPath, "[]");
    }

    public static void SaveManifest(string projectDir, JobManifest manifest)
    {
        manifest.ProjectDir = projectDir;
        AtomicFile.WriteJson(Path.Combine(projectDir, "manifest.json"), manifest, JsonOpts);
    }

    public static List<JobManifest> LoadProjects(string libraryRoot, int max = 50)
    {
        if (!Directory.Exists(libraryRoot)) return [];
        var list = new List<JobManifest>();
        foreach (var dir in Directory.GetDirectories(libraryRoot))
        {
            var mf = Path.Combine(dir, "manifest.json");
            if (!File.Exists(mf)) continue;
            try
            {
                var m = JsonSerializer.Deserialize<JobManifest>(File.ReadAllText(mf), JsonOpts);
                if (m != null)
                {
                    if (string.IsNullOrWhiteSpace(m.ProjectDir)) m.ProjectDir = dir;
                    list.Add(m);
                }
            }
            catch { /* skip corrupt folder */ }
        }
        return list.OrderByDescending(m => m.CreatedUtc).Take(max).ToList();
    }

    public static void DeleteProject(string projectDir)
    {
        if (!string.IsNullOrWhiteSpace(projectDir) && Directory.Exists(projectDir))
            Directory.Delete(projectDir, recursive: true);
    }

    /// <summary>
    /// Copies legacy jobs from %LOCALAPPDATA%\PeakCut\jobs into the new Library folder structure.
    /// NEVER deletes or modifies the original legacy files. Idempotent via LegacySourceId.
    /// </summary>
    public static int MigrateLegacyJobs(string libraryRoot, string? legacyJobsDir = null)
    {
        var legacyRoot = legacyJobsDir ?? Path.Combine(AppPaths.Root, "jobs");
        if (!Directory.Exists(legacyRoot)) return 0;
        if (string.Equals(Path.GetFullPath(legacyRoot).TrimEnd('\\'), Path.GetFullPath(libraryRoot).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            return 0;

        var existingLegacyIds = LoadProjects(libraryRoot, max: 500)
            .Where(m => !string.IsNullOrWhiteSpace(m.LegacySourceId))
            .Select(m => m.LegacySourceId!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        int migrated = 0;
        foreach (var oldDir in Directory.GetDirectories(legacyRoot))
        {
            var oldManifestPath = Path.Combine(oldDir, "manifest.json");
            if (!File.Exists(oldManifestPath)) continue;

            JobManifest? oldManifest;
            try
            {
                oldManifest = JsonSerializer.Deserialize<JobManifest>(File.ReadAllText(oldManifestPath), JsonOpts);
            }
            catch { continue; }
            if (oldManifest == null) continue;

            var legacyId = string.IsNullOrWhiteSpace(oldManifest.Id) ? Path.GetFileName(oldDir) : oldManifest.Id;
            if (existingLegacyIds.Contains(legacyId)) continue;

            var newDir = CreateProjectDirectory(libraryRoot, string.IsNullOrWhiteSpace(oldManifest.Title) ? legacyId : oldManifest.Title, oldManifest.CreatedUtc);

            SaveSource(newDir, new SourceMetadata
            {
                Input = oldManifest.Source,
                IsRemote = oldManifest.Source.StartsWith("http", StringComparison.OrdinalIgnoreCase),
                Title = oldManifest.Title,
                Duration = oldManifest.SourceDuration,
                AnalysedSeconds = oldManifest.AnalysedSeconds,
                CreatedUtc = oldManifest.CreatedUtc,
                LegacySourceId = legacyId
            });

            SaveAnalysis(newDir, new AnalysisRecord
            {
                AiProvider = oldManifest.AiProvider,
                StageSeconds = oldManifest.StageSeconds,
                TotalSeconds = oldManifest.TotalSeconds
            });

            var newClips = new List<ClipResult>();
            foreach (var c in oldManifest.Clips)
            {
                var clipDir = EnsureClipDirectory(newDir, c.Index);
                string newVideo = "";
                if (!string.IsNullOrWhiteSpace(c.VideoPath) && File.Exists(c.VideoPath))
                {
                    newVideo = Path.Combine(clipDir, "clip.mp4");
                    File.Copy(c.VideoPath, newVideo, overwrite: true);
                }

                string newThumb = "";
                if (!string.IsNullOrWhiteSpace(c.ThumbnailPath) && File.Exists(c.ThumbnailPath))
                {
                    newThumb = Path.Combine(clipDir, "thumb.jpg");
                    File.Copy(c.ThumbnailPath, newThumb, overwrite: true);
                }

                var oldAss = Path.Combine(oldDir, $"clip_{c.Index:00}.ass");
                if (File.Exists(oldAss))
                    File.Copy(oldAss, Path.Combine(clipDir, "captions.ass"), overwrite: true);

                var copied = new ClipResult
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
                    Layout = c.Layout,
                    VideoPath = newVideo,
                    ThumbnailPath = newThumb,
                    Status = c.Status,
                    WatchedFraction = c.WatchedFraction
                };

                SaveClipScaffold(clipDir, copied, new EditPlanDocument
                {
                    Start = copied.Start,
                    End = copied.End,
                    Layout = copied.Layout,
                    CaptionTheme = CaptionTheme.ViralYellow,
                    HookText = copied.Hook
                });
                newClips.Add(copied);
            }

            var newManifest = new JobManifest
            {
                Id = Path.GetFileName(newDir),
                ProjectDir = newDir,
                LegacySourceId = legacyId,
                Source = oldManifest.Source,
                Title = oldManifest.Title,
                CreatedUtc = oldManifest.CreatedUtc,
                SourceDuration = oldManifest.SourceDuration,
                AnalysedSeconds = oldManifest.AnalysedSeconds,
                StageSeconds = oldManifest.StageSeconds,
                TotalSeconds = oldManifest.TotalSeconds,
                Clips = newClips,
                AiProvider = oldManifest.AiProvider,
                Platform = oldManifest.Platform
            };

            newManifest.ReviewSheetPath = Pipeline.ReviewSheetGenerator.Write(newManifest, newDir);
            SaveManifest(newDir, newManifest);
            existingLegacyIds.Add(legacyId);
            migrated++;
        }

        return migrated;
    }

    public static string SanitizeFolderName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "untitled";
        var bad = Path.GetInvalidFileNameChars();
        var cleaned = new string(raw.Select(c => bad.Contains(c) || c == ' ' ? '_' : c).ToArray());
        while (cleaned.Contains("__")) cleaned = cleaned.Replace("__", "_");
        cleaned = cleaned.Trim('_', '.');
        if (cleaned.Length > 48) cleaned = cleaned[..48].Trim('_');
        return string.IsNullOrWhiteSpace(cleaned) ? "untitled" : cleaned;
    }
}
