using System.Globalization;
using PeakCut.Core.Tools;

namespace PeakCut.Core.Pipeline;

/// <summary>
/// RENDER stage. Cuts each clip into a crisp 1080x1920 vertical short with the chosen layout
/// (Streamer split, TalkingHead crop, or Fit) and burned-in 1-to-3-word captions.
/// Uses NVIDIA NVENC when available and automatically falls back to libx264.
/// </summary>
public static class VideoRenderer
{
    private static bool? _nvencAvailable;

    public static async Task<bool> HasNvencAsync(CancellationToken ct = default)
    {
        if (_nvencAvailable.HasValue) return _nvencAvailable.Value;
        try
        {
            var r = await ProcessRunner.RunAsync(ToolLocator.FFmpeg, ["-hide_banner", "-encoders"], ct: ct);
            _nvencAvailable = r.Ok && r.StdOut.Contains("h264_nvenc", StringComparison.Ordinal);
        }
        catch { _nvencAvailable = false; }
        return _nvencAvailable.Value;
    }

    public static async Task<(string VideoPath, string ThumbnailPath)> RenderClipAsync(
        string inputVideo,
        bool isAlreadyTrimmed,
        ClipCandidate clip,
        LayoutPlan layout,
        string assPath,
        string outDir,
        bool useGpu,
        Action<double>? progress,
        CancellationToken ct)
    {
        var inv = CultureInfo.InvariantCulture;
        var outMp4 = Path.Combine(outDir, $"clip_{clip.Index:00}.mp4");
        var outThumb = Path.Combine(outDir, $"thumb_{clip.Index:00}.jpg");

        var filter = BuildFilterGraph(layout, assPath);
        bool tryNvenc = useGpu && await HasNvencAsync(ct);

        var ok = await RunEncodeAsync(inputVideo, isAlreadyTrimmed, clip, filter, outMp4, tryNvenc, progress, ct);
        if (!ok && tryNvenc)
        {
            // Fallback to software x264 if NVENC driver/session fails
            _nvencAvailable = false;
            ok = await RunEncodeAsync(inputVideo, isAlreadyTrimmed, clip, filter, outMp4, useNvenc: false, progress, ct);
        }
        if (!ok) throw new ToolException($"ffmpeg failed to render clip {clip.Index:00}.");

        // Extract a crisp thumbnail at 20% into the rendered clip
        double thumbTime = Math.Min(2.0, clip.Duration * 0.2);
        await ProcessRunner.RunAsync(ToolLocator.FFmpeg,
            ["-y", "-hide_banner", "-ss", thumbTime.ToString("0.###", inv), "-i", outMp4, "-vframes", "1", "-q:v", "3", outThumb],
            ct: ct);

        return (outMp4, outThumb);
    }

    private static async Task<bool> RunEncodeAsync(
        string inputVideo,
        bool isAlreadyTrimmed,
        ClipCandidate clip,
        string filterComplex,
        string outMp4,
        bool useNvenc,
        Action<double>? progress,
        CancellationToken ct)
    {
        var inv = CultureInfo.InvariantCulture;
        var args = new List<string> { "-y", "-hide_banner", "-nostats", "-progress", "pipe:1" };
        if (!isAlreadyTrimmed)
        {
            args.AddRange(["-ss", clip.Start.ToString("0.###", inv), "-t", clip.Duration.ToString("0.###", inv)]);
        }
        args.AddRange(["-i", inputVideo, "-filter_complex", filterComplex, "-map", "[vout]", "-map", "0:a?"]);

        if (useNvenc)
            args.AddRange(["-c:v", "h264_nvenc", "-preset", "p4", "-cq", "22", "-rc", "vbr", "-b:v", "0"]);
        else
            args.AddRange(["-c:v", "libx264", "-preset", "veryfast", "-crf", "20"]);

        args.AddRange(["-r", "30", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", outMp4]);

        var res = await ProcessRunner.RunAsync(ToolLocator.FFmpeg, args, onLine: line =>
        {
            if (clip.Duration > 0 && line.StartsWith("out_time_us=") && long.TryParse(line[12..], out var us))
                progress?.Invoke(Math.Clamp(us / 1e6 / clip.Duration, 0, 1));
        }, ct: ct);

        return res.Ok && File.Exists(outMp4) && new FileInfo(outMp4).Length > 0;
    }

    public static string BuildFilterGraph(LayoutPlan layout, string assPath)
    {
        var assEsc = EscapeFilterPath(assPath);

        return layout.Mode switch
        {
            LayoutMode.Streamer when layout.Primary is { } cam && layout.Secondary is { } game =>
                $"[0:v]split=2[vc][vg];" +
                $"[vc]crop={cam.W}:{cam.H}:{cam.X}:{cam.Y},scale=1080:768:force_original_aspect_ratio=increase,crop=1080:768[top];" +
                $"[vg]crop={game.W}:{game.H}:{game.X}:{game.Y},scale=1080:1152:force_original_aspect_ratio=increase,crop=1080:1152[bot];" +
                $"[top][bot]vstack=inputs=2,ass='{assEsc}'[vout]",

            LayoutMode.TalkingHead when layout.Primary is { } face =>
                $"[0:v]crop={face.W}:{face.H}:{face.X}:{face.Y},scale=1080:1920:force_original_aspect_ratio=increase,crop=1080:1920,ass='{assEsc}'[vout]",

            _ when layout.SourceHeight >= layout.SourceWidth =>
                $"[0:v]scale=1080:1920:force_original_aspect_ratio=increase,crop=1080:1920,ass='{assEsc}'[vout]",

            _ => // Landscape Fit: blurred vertical background + crisp centered foreground
                $"[0:v]split=2[bg][fg];" +
                $"[bg]scale=1080:1920:force_original_aspect_ratio=increase,crop=1080:1920,gblur=sigma=28[bgb];" +
                $"[fg]scale=1080:-2[fgs];" +
                $"[bgb][fgs]overlay=(W-w)/2:(H-h)/2,ass='{assEsc}'[vout]"
        };
    }

    /// <summary>Escapes Windows paths for ffmpeg's libass filter syntax (forward slashes + escaped colon).</summary>
    public static string EscapeFilterPath(string path) =>
        path.Replace('\\', '/').Replace(":", "\\:").Replace("'", "\\'");
}
