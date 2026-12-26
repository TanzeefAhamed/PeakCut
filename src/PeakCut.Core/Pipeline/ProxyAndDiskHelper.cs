using System.Globalization;
using PeakCut.Core.Tools;

namespace PeakCut.Core.Pipeline;

/// <summary>
/// Disk space guard, low-resolution proxy video builder (for fast scene detection, face scanning,
/// and multimodal AI frame/clip inspection), and lightweight frame/clip slicers.
/// </summary>
public static class ProxyAndDiskHelper
{
    public const long MinRequiredFreeBytes = 500L * 1024 * 1024; // 500 MB safety floor

    public static void EnsureDiskSpace(string folder, double estimatedVideoDurationSec = 0)
    {
        var full = Path.GetFullPath(folder);
        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root)) return;

        var drive = new DriveInfo(root);
        if (!drive.IsReady) return;

        // ~1.5 MB per minute headroom for WAV + 480p proxy + 2 rendered clips
        long needed = MinRequiredFreeBytes + (long)(Math.Max(0, estimatedVideoDurationSec) / 60.0 * 1.5 * 1024 * 1024);
        if (drive.AvailableFreeSpace < needed)
        {
            var freeMb = drive.AvailableFreeSpace / (1024 * 1024);
            var needMb = needed / (1024 * 1024);
            throw new IOException($"Not enough disk space on {drive.Name} ({freeMb} MB free, need at least {needMb} MB). Free up space or choose another Library folder in Settings.");
        }
    }

    /// <summary>Creates (or reuses cached) 480p low-bitrate proxy video for fast analysis and multimodal judging.</summary>
    public static async Task<string> EnsureProxyAsync(string sourceVideo, string projectDir, double limitSec, Action<double>? progress, CancellationToken ct)
    {
        var proxyPath = Path.Combine(projectDir, "proxy.mp4");
        if (File.Exists(proxyPath) && new FileInfo(proxyPath).Length > 10_000)
            return proxyPath;

        var tmp = proxyPath + ".tmp.mp4";
        var inv = CultureInfo.InvariantCulture;
        var args = new List<string> { "-y", "-hide_banner", "-nostats", "-progress", "pipe:1", "-i", sourceVideo };
        if (limitSec > 0) { args.Add("-t"); args.Add(limitSec.ToString("0.###", inv)); }
        // Fast 480p 5fps proxy with light mono audio: ~1.5 MB/min, great for scene detection + frames + Gemini video
        args.AddRange([
            "-vf", "scale='min(640,iw)':-2",
            "-r", "5",
            "-c:v", "libx264", "-preset", "ultrafast", "-crf", "32", "-pix_fmt", "yuv420p",
            "-ac", "1", "-ar", "16000", "-c:a", "aac", "-b:a", "48k",
            "-movflags", "+faststart",
            tmp
        ]);

        var res = await ProcessRunner.RunAsync(ToolLocator.FFmpeg, args, onLine: l =>
        {
            if (limitSec > 0 && l.StartsWith("out_time_us=") && long.TryParse(l[12..], out var us))
                progress?.Invoke(Math.Clamp(us / 1e6 / limitSec, 0, 1));
        }, ct: ct);

        if (res.Ok && File.Exists(tmp) && new FileInfo(tmp).Length > 0)
        {
            File.Move(tmp, proxyPath, overwrite: true);
            return proxyPath;
        }
        try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        return sourceVideo; // graceful fallback
    }

    /// <summary>Extracts N evenly-spaced small JPEG frames (base64) from [start, end] for vision-capable models.</summary>
    public static async Task<List<byte[]>> ExtractSampledFramesAsync(string videoPath, double start, double end, int count = 3, CancellationToken ct = default)
    {
        var frames = new List<byte[]>();
        if (!File.Exists(videoPath) || count <= 0) return frames;

        var inv = CultureInfo.InvariantCulture;
        double span = Math.Max(1.0, end - start);
        var tmpDir = Path.Combine(Path.GetTempPath(), $"peakcut_frames_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            for (int i = 0; i < count; i++)
            {
                double t = start + span * (i + 0.5) / count;
                var jpg = Path.Combine(tmpDir, $"f_{i}.jpg");
                var r = await ProcessRunner.RunAsync(ToolLocator.FFmpeg,
                    ["-y", "-hide_banner", "-loglevel", "error", "-ss", t.ToString("0.###", inv), "-i", videoPath, "-vframes", "1", "-vf", "scale=480:-2", "-q:v", "6", jpg],
                    ct: ct);
                if (r.Ok && File.Exists(jpg))
                    frames.Add(await File.ReadAllBytesAsync(jpg, ct));
            }
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
        return frames;
    }

    /// <summary>Slices a tiny proxy MP4 segment (&lt;5 MB) for video-capable models like Gemini.</summary>
    public static async Task<byte[]?> ExtractShortProxyClipAsync(string proxyVideo, double start, double end, CancellationToken ct = default)
    {
        if (!File.Exists(proxyVideo)) return null;
        var inv = CultureInfo.InvariantCulture;
        double dur = Math.Clamp(end - start, 3, 45);
        var tmp = Path.Combine(Path.GetTempPath(), $"peakcut_clip_{Guid.NewGuid():N}.mp4");
        try
        {
            var r = await ProcessRunner.RunAsync(ToolLocator.FFmpeg,
                ["-y", "-hide_banner", "-loglevel", "error", "-ss", start.ToString("0.###", inv), "-t", dur.ToString("0.###", inv), "-i", proxyVideo, "-c", "copy", tmp],
                ct: ct);
            if (!r.Ok || !File.Exists(tmp)) return null;
            var fi = new FileInfo(tmp);
            if (fi.Length == 0 || fi.Length > 6 * 1024 * 1024) return null; // cap at 6 MB inline
            return await File.ReadAllBytesAsync(tmp, ct);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }
}
