namespace PeakCut.Core.Pipeline;

/// <summary>
/// HEAT stage. Scores every second by loudness + talking speed (the two signals shown in the reel).
/// Heat is a ratio against the average second, so 1.0 = normal and 1.4+ = shouting / rapid talking.
/// </summary>
public static class HeatAnalyzer
{
    public static HeatMap Analyze(float[] samples, Transcript t, int sampleRate = 16000, double loudWeight = 0.6)
    {
        int seconds = (int)Math.Ceiling(samples.Length / (double)sampleRate);
        if (seconds == 0) return new HeatMap { Points = [], Peaks = [] };

        // RMS per second
        var rms = new double[seconds];
        for (int s = 0; s < seconds; s++)
        {
            int a = s * sampleRate, b = Math.Min(samples.Length, a + sampleRate);
            double sum = 0;
            for (int i = a; i < b; i++) sum += samples[i] * samples[i];
            rms[s] = b > a ? Math.Sqrt(sum / (b - a)) : 0;
        }

        // words per second (count words by their midpoint)
        var wps = new double[seconds];
        foreach (var w in t.Words)
        {
            int s = (int)w.Mid;
            if (s >= 0 && s < seconds) wps[s] += 1;
        }

        var loud = Smooth(rms, 1);
        var speed = Smooth(wps, 2);
        double meanLoud = MeanNonZero(loud), meanSpeed = MeanNonZero(speed);

        var points = new HeatPoint[seconds];
        for (int s = 0; s < seconds; s++)
        {
            double l = meanLoud > 0 ? loud[s] / meanLoud : 0;
            double v = meanSpeed > 0 ? speed[s] / meanSpeed : 0;
            double heat = loudWeight * l + (1 - loudWeight) * v;
            points[s] = new HeatPoint(s, Math.Round(loud[s], 5), Math.Round(speed[s], 3), Math.Round(heat, 3));
        }

        return new HeatMap { Points = points, Peaks = FindPeaks(points, 12, 8) };
    }

    /// <summary>Local maxima above mean + 0.75σ, at least <paramref name="minGap"/> seconds apart, best first.</summary>
    public static List<HeatPeak> FindPeaks(IReadOnlyList<HeatPoint> pts, int max, int minGap)
    {
        if (pts.Count == 0) return [];
        double mean = pts.Average(p => p.Heat);
        double sd = Math.Sqrt(pts.Average(p => (p.Heat - mean) * (p.Heat - mean)));
        double threshold = mean + 0.75 * sd;

        var candidates = new List<HeatPeak>();
        for (int i = 0; i < pts.Count; i++)
        {
            double h = pts[i].Heat;
            if (h < threshold) continue;
            bool isMax = (i == 0 || h >= pts[i - 1].Heat) && (i == pts.Count - 1 || h >= pts[i + 1].Heat);
            if (isMax) candidates.Add(new HeatPeak(i, h));
        }

        var chosen = new List<HeatPeak>();
        foreach (var c in candidates.OrderByDescending(c => c.Heat))
        {
            if (chosen.Any(x => Math.Abs(x.Second - c.Second) < minGap)) continue;
            chosen.Add(c);
            if (chosen.Count >= max) break;
        }
        return chosen;
    }

    private static double[] Smooth(double[] x, int radius)
    {
        var r = new double[x.Length];
        for (int i = 0; i < x.Length; i++)
        {
            double sum = 0;
            int n = 0;
            for (int j = Math.Max(0, i - radius); j <= Math.Min(x.Length - 1, i + radius); j++) { sum += x[j]; n++; }
            r[i] = sum / n;
        }
        return r;
    }

    private static double MeanNonZero(double[] x)
    {
        var nz = x.Where(v => v > 1e-6).ToArray();
        return nz.Length == 0 ? 0 : nz.Average();
    }
}
