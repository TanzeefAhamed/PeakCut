using System.Buffers.Binary;
using System.Text;
using PeakCut.Core.Tools;
using Whisper.net;
using Whisper.net.Ggml;
using Whisper.net.LibraryLoader;

namespace PeakCut.Core.Pipeline;

public sealed class TranscriberOptions
{
    public GgmlType Model { get; init; } = GgmlType.LargeV3Turbo;
    public QuantizationType Quantization { get; init; } = QuantizationType.Q5_0;
    public bool UseGpu { get; init; } = true;
    public string Language { get; init; } = "auto";
}

/// <summary>
/// TRANSCRIBE stage. Runs whisper.cpp locally through Whisper.net (CUDA → Vulkan → CPU).
/// Audio never leaves the machine. Produces word-level timestamps for captions and clip snapping.
/// </summary>
public static class Transcriber
{
    private static readonly SemaphoreSlim ModelLock = new(1, 1);

    public static string ModelFile(GgmlType t, QuantizationType q) =>
        Path.Combine(AppPaths.Models, $"ggml-{t}-{q}.bin".ToLowerInvariant());

    public static bool ModelExists(TranscriberOptions o) => File.Exists(ModelFile(o.Model, o.Quantization));

    public static async Task<string> EnsureModelAsync(TranscriberOptions o, Action<double, string>? progress, CancellationToken ct)
    {
        var path = ModelFile(o.Model, o.Quantization);
        if (File.Exists(path)) return path;
        await ModelLock.WaitAsync(ct);
        try
        {
            if (File.Exists(path)) return path;
            progress?.Invoke(0, $"Downloading Whisper {o.Model} model (one time)…");
            var tmp = path + ".part";
            await using (var model = await WhisperGgmlDownloader.Default.GetGgmlModelAsync(o.Model, o.Quantization, ct))
            await using (var fs = File.Create(tmp))
            {
                var buf = new byte[1 << 20];
                long total = 0;
                int n;
                while ((n = await model.ReadAsync(buf, ct)) > 0)
                {
                    await fs.WriteAsync(buf.AsMemory(0, n), ct);
                    total += n;
                    progress?.Invoke(-1, $"Downloading Whisper model… {total / 1048576} MB");
                }
            }
            File.Move(tmp, path, true);
            return path;
        }
        finally { ModelLock.Release(); }
    }

    public static string? LoadedRuntime => RuntimeOptions.LoadedLibrary?.ToString();

    public static async Task<Transcript> TranscribeAsync(string wavPath, TranscriberOptions o, Action<double, string> progress, CancellationToken ct)
    {
        var modelPath = await EnsureModelAsync(o, progress, ct);
        RuntimeOptions.RuntimeLibraryOrder = o.UseGpu
            ? [RuntimeLibrary.Cuda, RuntimeLibrary.Cuda12, RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx]
            : [RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx];

        var samples = ReadWav16kMono(wavPath);
        var duration = samples.Length / 16000.0;

        using var factory = WhisperFactory.FromPath(modelPath, new WhisperFactoryOptions { UseGpu = o.UseGpu });
        var builder = factory.CreateBuilder()
            .WithTokenTimestamps()
            .SplitOnWord()
            .WithMaxSegmentLength(1) // one word per segment → word-level timing
            .WithProgressHandler(p => progress(p / 100.0, $"Transcribing… {p}%"));
        builder = o.Language == "auto" ? builder.WithLanguageDetection() : builder.WithLanguage(o.Language);
        await using var processor = builder.Build();

        progress(0, $"Transcribing on {(o.UseGpu ? "GPU" : "CPU")}…");
        var words = new List<Word>();
        string lang = o.Language;
        await foreach (var seg in processor.ProcessAsync(samples, ct))
        {
            var text = seg.Text;
            if (string.IsNullOrWhiteSpace(text)) continue;
            if (text.Trim().StartsWith('[') || text.Trim().StartsWith('(')) continue; // [Music], (laughs)
            lang = seg.Language ?? lang;
            AppendWord(words, text, seg.Start.TotalSeconds, seg.End.TotalSeconds, seg.Probability);
        }
        progress(1, $"Transcribed {words.Count} words ({LoadedRuntime ?? "cpu"})");
        return Build(words, duration, lang);
    }

    /// <summary>whisper.cpp sometimes splits a word into pieces ("Every", "thing"); glue pieces with no leading space.</summary>
    internal static void AppendWord(List<Word> words, string raw, double start, double end, float prob)
    {
        bool continuation = raw.Length > 0 && !char.IsWhiteSpace(raw[0]) && words.Count > 0;
        var text = raw.Trim();
        if (text.Length == 0) return;
        if (continuation && (char.IsLetterOrDigit(text[0]) || text[0] is '\'' or '’' || char.IsPunctuation(text[0])))
        {
            var last = words[^1];
            words[^1] = last with { Text = last.Text + text, End = Math.Max(last.End, end), Probability = Math.Min(last.Probability, prob) };
            return;
        }
        words.Add(new Word(text, start, Math.Max(end, start + 0.05), prob));
    }

    /// <summary>Groups words into sentence-like lines for the LLM and the UI.</summary>
    public static Transcript Build(List<Word> words, double duration, string lang = "en")
    {
        var lines = new List<TranscriptLine>();
        int first = 0;
        for (int i = 0; i < words.Count; i++)
        {
            var w = words[i];
            bool endPunct = w.Text.EndsWith('.') || w.Text.EndsWith('?') || w.Text.EndsWith('!');
            bool gap = i + 1 < words.Count && words[i + 1].Start - w.End > 1.2;
            bool tooLong = i - first >= 24;
            if (endPunct || gap || tooLong || i == words.Count - 1)
            {
                var text = string.Join(' ', words.Skip(first).Take(i - first + 1).Select(x => x.Text));
                lines.Add(new TranscriptLine(words[first].Start, w.End, text, first, i));
                first = i + 1;
            }
        }
        return new Transcript { Words = words, Lines = lines, Duration = duration, Language = lang };
    }

    public static float[] ReadWav16kMono(string path)
    {
        var bytes = File.ReadAllBytes(path);
        // find "data" chunk
        int pos = 12;
        int dataStart = -1, dataLen = 0;
        while (pos + 8 <= bytes.Length)
        {
            var id = Encoding.ASCII.GetString(bytes, pos, 4);
            int size = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pos + 4));
            if (id == "data") { dataStart = pos + 8; dataLen = Math.Min(size < 0 ? int.MaxValue : size, bytes.Length - dataStart); break; }
            pos += 8 + size + (size & 1);
        }
        if (dataStart < 0) throw new InvalidDataException("WAV has no data chunk");
        var n = dataLen / 2;
        var samples = new float[n];
        for (int i = 0; i < n; i++)
            samples[i] = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(dataStart + i * 2)) / 32768f;
        return samples;
    }
}
