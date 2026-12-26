using System.Diagnostics;
using System.Text;

namespace PeakCut.Core.Tools;

public sealed record ProcessResult(int ExitCode, string StdOut, string StdErr)
{
    public bool Ok => ExitCode == 0;
}

/// <summary>Runs external tools (ffmpeg, yt-dlp, gemini) asynchronously with live line callbacks and cancellation.</summary>
public static class ProcessRunner
{
    public static async Task<ProcessResult> RunAsync(
        string fileName,
        IEnumerable<string> args,
        string? workingDir = null,
        string? stdin = null,
        Action<string>? onLine = null,
        CancellationToken ct = default,
        IDictionary<string, string>? env = null)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin != null,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = workingDir ?? Environment.CurrentDirectory,
        };
        if (stdin != null) psi.StandardInputEncoding = new UTF8Encoding(false);
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (env != null) foreach (var kv in env) psi.Environment[kv.Key] = kv.Value;

        using var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var so = new StringBuilder();
        var se = new StringBuilder();
        p.OutputDataReceived += (_, e) => { if (e.Data == null) return; lock (so) so.AppendLine(e.Data); onLine?.Invoke(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data == null) return; lock (se) se.AppendLine(e.Data); onLine?.Invoke(e.Data); };

        if (!p.Start()) throw new InvalidOperationException($"Could not start {fileName}");
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();

        if (stdin != null)
        {
            await p.StandardInput.WriteAsync(stdin.AsMemory(), ct);
            p.StandardInput.Close();
        }

        await using var reg = ct.Register(() => { try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { } });
        await p.WaitForExitAsync(ct).ConfigureAwait(false);
        p.WaitForExit(); // flush async readers
        ct.ThrowIfCancellationRequested();
        return new ProcessResult(p.ExitCode, so.ToString(), se.ToString());
    }

    /// <summary>Throws with the tail of stderr when the tool fails.</summary>
    public static ProcessResult EnsureOk(this ProcessResult r, string what)
    {
        if (r.Ok) return r;
        var tail = string.Join('\n', (r.StdErr + r.StdOut).Split('\n').TakeLast(12));
        throw new ToolException($"{what} failed (exit {r.ExitCode}).\n{tail.Trim()}");
    }
}

public sealed class ToolException(string message) : Exception(message);
