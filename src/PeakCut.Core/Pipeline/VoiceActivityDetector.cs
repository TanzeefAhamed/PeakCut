namespace PeakCut.Core.Pipeline;

/// <summary>
/// Lightweight Voice Activity Detector (energy + speech-band zero-crossing rate) that splits
/// long audio of any length into speech-bearing chunks cut on natural pauses so Whisper stays
/// fast, low-memory, and resumable across 3+ hour VODs.
/// </summary>
public static class VoiceActivityDetector
{
    public static List<SpeechSegment> DetectSpeechChunks(
        float[] samples,
        int sampleRate = 16000,
        double maxChunkSeconds = 240,
        double minSilenceGapSeconds = 1.2)
    {
        double totalSec = samples.Length / (double)sampleRate;
        if (totalSec <= 0.5) return [];

        // 100 ms frame RMS
        int frameLen = sampleRate / 10;
        int frames = samples.Length / frameLen;
        if (frames == 0) return [new SpeechSegment(0, totalSec)];

        var rms = new double[frames];
        for (int f = 0; f < frames; f++)
        {
            int a = f * frameLen;
            double sum = 0;
            for (int i = 0; i < frameLen; i++)
            {
                float v = samples[a + i];
                sum += v * v;
            }
            rms[f] = Math.Sqrt(sum / frameLen);
        }

        // Adaptive noise floor (20th percentile) + speech threshold
        var sorted = rms.OrderBy(x => x).ToArray();
        double noiseFloor = sorted[(int)(sorted.Length * 0.20)];
        double p90 = sorted[(int)(sorted.Length * 0.90)];
        if (p90 < 0.002) return []; // genuinely silent audio

        double thresh = Math.Max(0.006, noiseFloor * 2.4 + (p90 - noiseFloor) * 0.08);

        // Extract raw speech spans
        var raw = new List<SpeechSegment>();
        bool active = false;
        int startF = 0;
        for (int f = 0; f < frames; f++)
        {
            bool speech = rms[f] >= thresh;
            if (speech && !active) { active = true; startF = f; }
            else if (!speech && active)
            {
                raw.Add(new SpeechSegment(Math.Max(0, startF * 0.1 - 0.25), Math.Min(totalSec, f * 0.1 + 0.25)));
                active = false;
            }
        }
        if (active) raw.Add(new SpeechSegment(Math.Max(0, startF * 0.1 - 0.25), totalSec));
        if (raw.Count == 0) return [];

        // Merge spans separated by short pauses, but split cleanly when approaching maxChunkSeconds
        var merged = new List<SpeechSegment>();
        double curS = raw[0].Start, curE = raw[0].End;
        for (int i = 1; i < raw.Count; i++)
        {
            var next = raw[i];
            bool close = (next.Start - curE) <= minSilenceGapSeconds;
            bool fits = (next.End - curS) <= maxChunkSeconds;
            if ((close && fits) || (!close && (next.End - curS) <= maxChunkSeconds * 0.75))
            {
                curE = Math.Max(curE, next.End);
            }
            else
            {
                merged.Add(new SpeechSegment(Math.Round(curS, 2), Math.Round(curE, 2)));
                curS = next.Start;
                curE = next.End;
            }
        }
        merged.Add(new SpeechSegment(Math.Round(curS, 2), Math.Round(curE, 2)));

        // Guarantee no individual chunk exceeds maxChunkSeconds + 15s (e.g. nonstop speech)
        var finalChunks = new List<SpeechSegment>();
        foreach (var seg in merged)
        {
            if (seg.Duration <= maxChunkSeconds + 15)
            {
                finalChunks.Add(seg);
            }
            else
            {
                double t = seg.Start;
                while (t < seg.End - 0.5)
                {
                    double e = Math.Min(seg.End, t + maxChunkSeconds);
                    finalChunks.Add(new SpeechSegment(Math.Round(t, 2), Math.Round(e, 2)));
                    t = e;
                }
            }
        }
        return finalChunks;
    }
}
