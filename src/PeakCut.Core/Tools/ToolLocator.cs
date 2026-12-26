using System.Net.Http.Headers;

namespace PeakCut.Core.Tools;

public sealed record ToolStatus(string Name, bool Found, string? Path, string Detail);

/// <summary>Finds (and where possible installs) the external tools PeakCut depends on.</summary>
public static class ToolLocator
{
    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        h.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("PeakCut", "1.0"));
        return h;
    }

    public static string? Find(string exe)
    {
        var local = Path.Combine(AppPaths.Tools, exe + ".exe");
        if (File.Exists(local)) return local;

        var dirs = new List<string>();
        foreach (var scope in new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
        {
            var p = Environment.GetEnvironmentVariable("PATH", scope);
            if (!string.IsNullOrEmpty(p)) dirs.AddRange(p.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
        }
        // winget installs ffmpeg links here
        dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Links"));
        dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"));

        foreach (var d in dirs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var ext in new[] { ".exe", ".cmd", ".bat", "" })
            {
                try
                {
                    var f = Path.Combine(d.Trim('"'), exe + ext);
                    if (File.Exists(f)) return f;
                }
                catch { /* bad PATH entry */ }
            }
        }
        return null;
    }

    public static string FFmpeg => Find("ffmpeg") ?? throw new ToolException("ffmpeg was not found. Install it with: winget install Gyan.FFmpeg");
    public static string FFprobe => Find("ffprobe") ?? throw new ToolException("ffprobe was not found. Install it with: winget install Gyan.FFmpeg");

    public static async Task<string> EnsureYtDlpAsync(Action<string>? log = null, CancellationToken ct = default)
    {
        var found = Find("yt-dlp");
        if (found != null) return found;
        var target = Path.Combine(AppPaths.Tools, "yt-dlp.exe");
        log?.Invoke("Downloading yt-dlp (one time)…");
        await DownloadFileAsync("https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe", target, null, ct);
        return target;
    }

    public static async Task DownloadFileAsync(string url, string target, IProgress<double>? progress, CancellationToken ct)
    {
        var tmp = target + ".part";
        using (var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            var total = resp.Content.Headers.ContentLength ?? -1;
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(tmp);
            var buf = new byte[1 << 16];
            long read = 0;
            int n;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                read += n;
                if (total > 0) progress?.Report((double)read / total);
            }
        }
        File.Move(tmp, target, overwrite: true);
    }

    public static IReadOnlyList<ToolStatus> Check()
    {
        var list = new List<ToolStatus>();
        foreach (var (name, exe, hint) in new[]
                 {
                     ("FFmpeg", "ffmpeg", "winget install Gyan.FFmpeg"),
                     ("yt-dlp", "yt-dlp", "downloaded automatically on first link"),
                 })
        {
            var p = Find(exe);
            list.Add(new ToolStatus(name, p != null, p, p != null ? "ready" : hint));
        }

        var settings = AppSettings.Load();
        var hasKey = !string.IsNullOrWhiteSpace(settings.GeminiApiKey)
                     || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GEMINI_API_KEY"))
                     || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GOOGLE_API_KEY"));
        list.Add(new ToolStatus(
            "Gemini API",
            hasKey,
            hasKey ? $"configured ({settings.GeminiModel})" : null,
            hasKey ? "ready" : "get a free key at aistudio.google.com/apikey (or use Offline mode)"));
        return list;
    }
}
