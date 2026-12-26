using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenCvSharp;
using PeakCut.Core.Tools;

namespace PeakCut.Core.Pipeline;

/// <summary>
/// Computes rich per-second signals across the ENTIRE video:
/// Loudness + SpeechRate + VocalExcitement (laughter/cheering/screaming) + SceneChange (FFmpeg scdet)
/// + FaceActivity (OpenCV face size/reaction deltas) + optional ChatSpike (if a chat log is next to the video).
/// Works cleanly on silent or music-only videos by shifting weight to audio + visual/scene signals.
/// </summary>
public static partial class SignalAnalyzer
{
    [GeneratedRegex(@"lavfi\.scd\.score:\s*([0-9]+(?:\.[0-9]+)?).*lavfi\.scd\.time:\s*([0-9]+(?:\.[0-9]+)?)", RegexOptions.IgnoreCase)]
    private static partial Regex ScdetRegex();

    public static async Task<SignalProfile> AnalyzeAsync(
        float[] samples,
        Transcript transcript,
        string? videoForVisuals,
        string? originalSourcePath,
        int sampleRate = 16000,
        CancellationToken ct = default)
    {
        int seconds = Math.Max(1, (int)Math.Ceiling(Math.Max(samples.Length / (double)sampleRate, transcript.Duration)));

        // 1. Loudness (RMS) & 2. VocalExcitement (high-energy + high zero-crossing / spectral burst proxy for laughter/screaming/cheering)
        var rms = new double[seconds];
        var excitement = new double[seconds];
        for (int s = 0; s < seconds; s++)
        {
            int a = s * sampleRate;
            int b = Math.Min(samples.Length, a + sampleRate);
            if (b <= a) continue;

            double sumSq = 0;
            int zcr = 0;
            double prev = samples[a];
            double peakAmp = 0;
            for (int i = a + 1; i < b; i++)
            {
                double v = samples[i];
                sumSq += v * v;
                double av = Math.Abs(v);
                if (av > peakAmp) peakAmp = av;
                if ((v >= 0 && prev < 0) || (v < 0 && prev >= 0)) zcr++;
                prev = v;
            }
            double r = Math.Sqrt(sumSq / (b - a));
            double zcrRate = zcr / (double)(b - a);
            rms[s] = r;
            // Excitement spikes when BOTH volume is elevated and vocal pitch/texture is intense (screaming/laughter/cheering)
            excitement[s] = r * (0.4 + Math.Min(1.6, zcrRate * 8.0)) * (0.6 + peakAmp);
        }

        // 3. Speech rate (words/sec)
        var wps = new double[seconds];
        foreach (var w in transcript.Words)
        {
            int s = (int)w.Mid;
            if (s >= 0 && s < seconds) wps[s] += 1;
        }

        double wordsPerMin = transcript.Words.Count / Math.Max(0.25, seconds / 60.0);
        bool isSilentOrMusic = wordsPerMin < 6.0;

        // 4. Scene changes (FFmpeg scdet filter on proxy video)
        var scene = new double[seconds];
        int sceneCount = 0;
        if (!string.IsNullOrWhiteSpace(videoForVisuals) && File.Exists(videoForVisuals))
        {
            (scene, sceneCount) = await DetectSceneChangesAsync(videoForVisuals, seconds, ct);
        }

        // 5. Face size & reaction change (sampled OpenCV on proxy)
        var faceAct = new double[seconds];
        if (!string.IsNullOrWhiteSpace(videoForVisuals) && File.Exists(videoForVisuals))
        {
            faceAct = await Task.Run(() => DetectFaceActivity(videoForVisuals, seconds, ct), ct);
        }

        // 6. Optional chat-message spikes if a chat log file exists alongside the video
        var (chat, usedChat) = TryParseSiblingChatLog(originalSourcePath, seconds);

        // Smooth & normalize each channel around its active mean
        var sLoud = Normalize(Smooth(rms, 1));
        var sWps = Normalize(Smooth(wps, 2));
        var sExc = Normalize(Smooth(excitement, 1));
        var sScene = Normalize(Smooth(scene, 1));
        var sFace = Normalize(Smooth(faceAct, 2));
        var sChat = usedChat ? Normalize(Smooth(chat, 2)) : new double[seconds];

        var points = new SecondSignal[seconds];
        for (int s = 0; s < seconds; s++)
        {
            double combined;
            if (isSilentOrMusic)
            {
                // Silent / music-only videos rely on loudness, audio intensity, scene cuts, face reactions, and chat
                combined = 0.35 * sLoud[s] + 0.20 * sExc[s] + 0.30 * sScene[s] + 0.15 * sFace[s] + (usedChat ? 0.25 * sChat[s] : 0);
            }
            else
            {
                combined = 0.30 * sLoud[s] + 0.22 * sWps[s] + 0.20 * sExc[s] + 0.14 * sScene[s] + 0.14 * sFace[s] + (usedChat ? 0.25 * sChat[s] : 0);
            }

            points[s] = new SecondSignal(
                s,
                Math.Round(sLoud[s], 3),
                Math.Round(sWps[s], 3),
                Math.Round(sExc[s], 3),
                Math.Round(sScene[s], 3),
                Math.Round(sFace[s], 3),
                Math.Round(sChat[s], 3),
                Math.Round(combined, 3));
        }

        // Find up to 16 well-spaced peaks across the entire video
        int minGap = Math.Clamp(seconds / 18, 10, 45);
        var heatPts = points.Select(p => new HeatPoint(p.Second, p.Loudness, p.SpeechRate, p.Combined)).ToList();
        var peaks = HeatAnalyzer.FindPeaks(heatPts, max: 16, minGap: minGap);

        return new SignalProfile
        {
            Points = points,
            Peaks = peaks,
            IsSilentOrMusicOnly = isSilentOrMusic,
            UsedChatLog = usedChat,
            SceneChangesDetected = sceneCount
        };
    }

    private static async Task<(double[] PerSecond, int Count)> DetectSceneChangesAsync(string videoPath, int seconds, CancellationToken ct)
    {
        var arr = new double[seconds];
        int count = 0;
        try
        {
            var r = await ProcessRunner.RunAsync(ToolLocator.FFmpeg,
                ["-hide_banner", "-i", videoPath, "-vf", "scdet=t=10", "-an", "-f", "null", "-"],
                ct: ct);
            var combined = r.StdErr + "\n" + r.StdOut;
            foreach (Match m in ScdetRegex().Matches(combined))
            {
                if (double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var score) &&
                    double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var time))
                {
                    int sec = Math.Clamp((int)time, 0, seconds - 1);
                    arr[sec] = Math.Max(arr[sec], score / 100.0);
                    count++;
                }
            }
        }
        catch { /* non-fatal */ }
        return (arr, count);
    }

    private static double[] DetectFaceActivity(string videoPath, int seconds, CancellationToken ct)
    {
        var arr = new double[seconds];
        if (!File.Exists(LayoutDetector.CascadePath)) return arr;
        try
        {
            using var cap = new VideoCapture(videoPath);
            if (!cap.IsOpened()) return arr;
            using var cascade = new CascadeClassifier(LayoutDetector.CascadePath);
            if (cascade.Empty()) return arr;

            // Sample up to 60 timestamps evenly across the entire video so even 3-hour VODs finish in ~2s
            int step = Math.Max(2, seconds / 60);
            using var frame = new Mat();
            using var gray = new Mat();
            double prevArea = 0, prevCx = 0;

            for (int s = 0; s < seconds; s += step)
            {
                ct.ThrowIfCancellationRequested();
                cap.Set(VideoCaptureProperties.PosMsec, s * 1000.0);
                if (!cap.Read(frame) || frame.Empty()) continue;

                Cv2.CvtColor(frame, gray, ColorConversionCodes.BGR2GRAY);
                var faces = cascade.DetectMultiScale(gray, 1.2, 4, HaarDetectionTypes.ScaleImage, new Size(24, 24));
                if (faces.Length == 0) continue;

                var best = faces.OrderByDescending(f => f.Width * f.Height).First();
                double area = (best.Width * best.Height) / (double)(frame.Width * frame.Height);
                double cx = (best.X + best.Width / 2.0) / frame.Width;
                double delta = prevArea > 0 ? Math.Abs(area - prevArea) * 20.0 + Math.Abs(cx - prevCx) * 4.0 : 0.25;
                prevArea = area;
                prevCx = cx;

                double val = Math.Min(3.0, area * 8.0 + delta);
                for (int k = s; k < Math.Min(seconds, s + step); k++) arr[k] = val;
            }
        }
        catch { /* non-fatal */ }
        return arr;
    }

    /// <summary>Parses an optional Twitch/YouTube chat log JSON if placed next to the source video.</summary>
    public static (double[] PerSecond, bool Found) TryParseSiblingChatLog(string? sourceVideoPath, int seconds)
    {
        var arr = new double[seconds];
        if (string.IsNullOrWhiteSpace(sourceVideoPath) || !File.Exists(sourceVideoPath)) return (arr, false);

        var basePath = Path.ChangeExtension(sourceVideoPath, null);
        string[] candidates = [$"{basePath}.chat.json", $"{basePath}.rechat.json", $"{basePath}.live_chat.json", $"{basePath}.chat.jsonl"];
        var found = candidates.FirstOrDefault(File.Exists);
        if (found == null) return (arr, false);

        try
        {
            var text = File.ReadAllText(found);
            int hits = 0;
            if (found.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (TryExtractTimestamp(line, out var sec) && sec >= 0 && sec < seconds) { arr[sec] += 1; hits++; }
                }
            }
            else
            {
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                var items = root.ValueKind == JsonValueKind.Array
                    ? root
                    : (root.TryGetProperty("comments", out var c) ? c : (root.TryGetProperty("messages", out var m) ? m : default));
                if (items.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in items.EnumerateArray())
                    {
                        double t = -1;
                        if (el.TryGetProperty("content_offset_seconds", out var cos) && cos.TryGetDouble(out var d1)) t = d1;
                        else if (el.TryGetProperty("timestamp", out var ts) && ts.TryGetDouble(out var d2)) t = d2;
                        else if (el.TryGetProperty("time", out var tm) && tm.TryGetDouble(out var d3)) t = d3;
                        int sec = (int)t;
                        if (sec >= 0 && sec < seconds) { arr[sec] += 1; hits++; }
                    }
                }
            }
            return (arr, hits > 0);
        }
        catch { return (arr, false); }
    }

    private static bool TryExtractTimestamp(string jsonLine, out int sec)
    {
        sec = -1;
        try
        {
            using var d = JsonDocument.Parse(jsonLine);
            if (d.RootElement.TryGetProperty("content_offset_seconds", out var a) && a.TryGetDouble(out var v1)) { sec = (int)v1; return true; }
            if (d.RootElement.TryGetProperty("time", out var b) && b.TryGetDouble(out var v2)) { sec = (int)v2; return true; }
        }
        catch { }
        return false;
    }

    private static double[] Smooth(double[] x, int radius)
    {
        var r = new double[x.Length];
        for (int i = 0; i < x.Length; i++)
        {
            double sum = 0; int n = 0;
            for (int j = Math.Max(0, i - radius); j <= Math.Min(x.Length - 1, i + radius); j++) { sum += x[j]; n++; }
            r[i] = n > 0 ? sum / n : 0;
        }
        return r;
    }

    private static double[] Normalize(double[] x)
    {
        var nz = x.Where(v => v > 1e-6).ToArray();
        if (nz.Length == 0) return new double[x.Length];
        double mean = nz.Average();
        var r = new double[x.Length];
        for (int i = 0; i < x.Length; i++) r[i] = Math.Min(4.0, x[i] / mean);
        return r;
    }
}
