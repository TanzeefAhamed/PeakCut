using System.Globalization;
using System.Text.Json;
using PeakCut.Core.Tools;

namespace PeakCut.Core.Pipeline;

public sealed class MediaSource
{
    public required string Input { get; init; }
    public bool IsRemote { get; init; }
    /// <summary>Local video file (local sources) - remote sources only get video per clip.</summary>
    public string? VideoPath { get; set; }
    public required string AudioWav { get; init; }
    public string Title { get; set; } = "";
    public double Duration { get; set; }
    public double AnalysedSeconds { get; set; }
}

public sealed record VideoInfo(int Width, int Height, double Duration, bool HasAudio);

/// <summary>
/// FETCH stage. Local files: extract 16 kHz mono audio. Links: download audio only first (fast), so the
/// heavy video download happens later and only for the sections that were actually picked.
/// </summary>
public static class Fetcher
{
    public static bool LooksLikeUrl(string s) =>
        Uri.TryCreate(s.Trim(), UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);

    public static async Task<MediaSource> FetchAsync(JobOptions o, string jobDir, Action<double, string> progress, CancellationToken ct)
    {
        var wav = Path.Combine(jobDir, "audio.wav");
        var limit = o.AnalyseFirstMinutes > 0 ? o.AnalyseFirstMinutes * 60 : 0;

        if (!LooksLikeUrl(o.Source))
        {
            var file = Path.GetFullPath(o.Source.Trim('"'));
            if (!File.Exists(file)) throw new FileNotFoundException("Video file not found", file);
            var info = await ProbeAsync(file, ct);
            progress(0.2, "Extracting audio…");
            await ExtractWavAsync(file, wav, limit, info.Duration, progress, ct);
            return new MediaSource
            {
                Input = file, IsRemote = false, VideoPath = file, AudioWav = wav,
                Title = Path.GetFileNameWithoutExtension(file), Duration = info.Duration,
                AnalysedSeconds = limit > 0 ? Math.Min(limit, info.Duration) : info.Duration,
            };
        }

        var ytdlp = await ToolLocator.EnsureYtDlpAsync(m => progress(0.02, m), ct);
        progress(0.05, "Reading link metadata…");
        var meta = await ProcessRunner.RunAsync(ytdlp,
            ["--no-playlist", "--skip-download", "--print", "%(title)s\t%(duration)s", o.Source], ct: ct);
        meta.EnsureOk("yt-dlp metadata");
        var parts = meta.StdOut.Trim().Split('\n').Last().Split('\t');
        var title = parts.ElementAtOrDefault(0)?.Trim() ?? "video";
        double.TryParse(parts.ElementAtOrDefault(1), NumberStyles.Float, CultureInfo.InvariantCulture, out var dur);

        progress(0.1, "Downloading audio only…");
        var audioTmpl = Path.Combine(jobDir, "audio_src.%(ext)s");
        var args = new List<string> { "--no-playlist", "-f", "bestaudio/best", "-o", audioTmpl, "--newline", "--no-part", "--ffmpeg-location", ToolLocator.FFmpeg };
        if (limit > 0) { args.Add("--download-sections"); args.Add($"*0-{limit.ToString(CultureInfo.InvariantCulture)}"); }
        args.Add(o.Source);
        var dl = await ProcessRunner.RunAsync(ytdlp, args, jobDir, onLine: line =>
        {
            var pct = ParseYtDlpPercent(line);
            if (pct >= 0) progress(0.1 + pct * 0.75, $"Downloading audio {pct:P0}");
        }, ct: ct);
        dl.EnsureOk("yt-dlp audio download");

        var audioFile = Directory.GetFiles(jobDir, "audio_src.*").FirstOrDefault()
                        ?? throw new ToolException("yt-dlp finished but no audio file was produced.");
        progress(0.9, "Converting audio…");
        var analysed = limit > 0 && dur > 0 ? Math.Min(limit, dur) : (dur > 0 ? dur : 0);
        await ExtractWavAsync(audioFile, wav, limit, analysed, progress, ct);
        if (analysed <= 0) analysed = (await ProbeAsync(wav, ct)).Duration;

        return new MediaSource
        {
            Input = o.Source, IsRemote = true, AudioWav = wav, Title = title,
            Duration = dur > 0 ? dur : analysed, AnalysedSeconds = analysed,
        };
    }

    /// <summary>Downloads only [start,end] of a remote video at up to 1080p.</summary>
    public static async Task<string> DownloadSectionAsync(string url, double start, double end, string outPath, Action<double>? progress, CancellationToken ct)
    {
        var ytdlp = await ToolLocator.EnsureYtDlpAsync(null, ct);
        var inv = CultureInfo.InvariantCulture;
        var args = new List<string>
        {
            "--no-playlist", "-f", "bv*[height<=1080]+ba/b[height<=1080]/b",
            "--download-sections", $"*{start.ToString("0.###", inv)}-{end.ToString("0.###", inv)}",
            "--force-keyframes-at-cuts", "--merge-output-format", "mp4", "--newline", "--no-part",
            "--ffmpeg-location", ToolLocator.FFmpeg, "-o", outPath, url,
        };
        var r = await ProcessRunner.RunAsync(ytdlp, args, Path.GetDirectoryName(outPath), onLine: l =>
        {
            var pct = ParseYtDlpPercent(l);
            if (pct >= 0) progress?.Invoke(pct);
        }, ct: ct);
        r.EnsureOk("yt-dlp section download");
        if (!File.Exists(outPath)) throw new ToolException($"Section download produced no file: {outPath}");
        return outPath;
    }

    public static double ParseYtDlpPercent(string line)
    {
        // "[download]  42.3% of ..."
        var i = line.IndexOf('%');
        if (!line.StartsWith("[download]") || i < 0) return -1;
        var s = line[10..i].Trim();
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? Math.Clamp(v / 100, 0, 1) : -1;
    }

    private static async Task ExtractWavAsync(string input, string wav, double limit, double expected, Action<double, string> progress, CancellationToken ct)
    {
        var args = new List<string> { "-y", "-hide_banner", "-nostats", "-progress", "pipe:1", "-i", input };
        if (limit > 0) { args.Add("-t"); args.Add(limit.ToString(CultureInfo.InvariantCulture)); }
        args.AddRange(["-vn", "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", wav]);
        var r = await ProcessRunner.RunAsync(ToolLocator.FFmpeg, args, onLine: l =>
        {
            if (expected > 0 && l.StartsWith("out_time_us=") && long.TryParse(l[12..], out var us))
                progress(0.2 + 0.8 * Math.Clamp(us / 1e6 / expected, 0, 1), "Extracting audio…");
        }, ct: ct);
        r.EnsureOk("ffmpeg audio extraction");
    }

    public static async Task<VideoInfo> ProbeAsync(string file, CancellationToken ct = default)
    {
        var r = await ProcessRunner.RunAsync(ToolLocator.FFprobe,
            ["-v", "error", "-print_format", "json", "-show_format", "-show_streams", file], ct: ct);
        r.EnsureOk("ffprobe");
        using var doc = JsonDocument.Parse(r.StdOut);
        int w = 0, h = 0;
        bool audio = false;
        foreach (var s in doc.RootElement.GetProperty("streams").EnumerateArray())
        {
            var type = s.GetProperty("codec_type").GetString();
            if (type == "video" && w == 0)
            {
                w = s.GetProperty("width").GetInt32();
                h = s.GetProperty("height").GetInt32();
                // honour phone rotation metadata
                if (s.TryGetProperty("side_data_list", out var sd))
                    foreach (var d in sd.EnumerateArray())
                        if (d.TryGetProperty("rotation", out var rot) && Math.Abs(rot.GetDouble()) % 180 == 90) (w, h) = (h, w);
            }
            if (type == "audio") audio = true;
        }
        double dur = 0;
        if (doc.RootElement.TryGetProperty("format", out var f) && f.TryGetProperty("duration", out var d2))
            double.TryParse(d2.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out dur);
        return new VideoInfo(w, h, dur, audio);
    }
}
