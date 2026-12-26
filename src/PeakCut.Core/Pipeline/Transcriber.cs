using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using PeakCut.Core.Library;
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
/// TRANSCRIBE stage. Runs Voice Activity Detection (VAD) + chunked local whisper.cpp transcription
/// through Whisper.net (CUDA -> Vulkan -> CPU). Caches every chunk atomically to disk so a crash
/// or cancel on a long VOD resumes right where it stopped.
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

    public static async Task<Transcript> TranscribeAsync(
        string wavPath,
        TranscriberOptions o,
        Action<double, string> progress,
        CancellationToken ct,
        string? cacheDir = null)
    {
        var samples = ReadWav16kMono(wavPath);
        var duration = samples.Length / 16000.0;

        // 1. Voice Activity Detection to skip dead silence and split long VODs into resumable <=4-min chunks
        var speechChunks = VoiceActivityDetector.DetectSpeechChunks(samples, sampleRate: 16000, maxChunkSeconds: 240);
        if (cacheDir != null)
        {
            Directory.CreateDirectory(cacheDir);
            AtomicFile.WriteJson(Path.Combine(cacheDir, "vad.json"), speechChunks, LibraryStore.JsonOpts);
        }

        if (speechChunks.Count == 0)
        {
            progress(1, "No speech detected (silent or music-only video)");
            return Build([], duration, o.Language == "auto" ? "und" : o.Language);
        }

        var modelPath = await EnsureModelAsync(o, progress, ct);
        RuntimeOptions.RuntimeLibraryOrder = o.UseGpu
            ? [RuntimeLibrary.Cuda, RuntimeLibrary.Cuda12, RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx]
            : [RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx];

        using var factory = WhisperFactory.FromPath(modelPath, new WhisperFactoryOptions { UseGpu = o.UseGpu });

        var allWords = new List<Word>();
        string lang = o.Language;

        for (int idx = 0; idx < speechChunks.Count; idx++)
        {
            ct.ThrowIfCancellationRequested();
            var seg = speechChunks[idx];
            string? chunkCacheFile = cacheDir != null ? Path.Combine(cacheDir, $"tx_chunk_{idx:000}.json") : null;

            if (chunkCacheFile != null && File.Exists(chunkCacheFile))
            {
                try
                {
                    var cached = JsonSerializer.Deserialize<List<Word>>(File.ReadAllText(chunkCacheFile), LibraryStore.JsonOpts);
                    if (cached != null)
                    {
                        allWords.AddRange(cached);
                        progress((idx + 1.0) / speechChunks.Count, $"Resumed cached chunk {idx + 1}/{speechChunks.Count}…");
                        continue;
                    }
                }
                catch { /* re-transcribe if corrupted */ }
            }

            int startSample = Math.Clamp((int)(seg.Start * 16000), 0, samples.Length);
            int endSample = Math.Clamp((int)(seg.End * 16000), startSample, samples.Length);
            if (endSample - startSample < 1600) continue; // <0.1s

            var slice = new float[endSample - startSample];
            Array.Copy(samples, startSample, slice, 0, slice.Length);

            int chunkIndex = idx;
            var builder = factory.CreateBuilder()
                .WithTokenTimestamps()
                .SplitOnWord()
                .WithMaxSegmentLength(1)
                .WithProgressHandler(p =>
                {
                    double overall = (chunkIndex + p / 100.0) / speechChunks.Count;
                    progress(overall, speechChunks.Count > 1
                        ? $"Transcribing speech chunk {chunkIndex + 1}/{speechChunks.Count} ({p}%)…"
                        : $"Transcribing speech… {p}%");
                });
            builder = o.Language == "auto" ? builder.WithLanguageDetection() : builder.WithLanguage(o.Language);
            await using var processor = builder.Build();

            var chunkWords = new List<Word>();
            await foreach (var s in processor.ProcessAsync(slice, ct))
            {
                var text = s.Text;
                if (string.IsNullOrWhiteSpace(text)) continue;
                var trimmed = text.Trim();
                if (trimmed.StartsWith('[') || trimmed.StartsWith('(')) continue;
                lang = s.Language ?? lang;
                AppendWord(chunkWords, text, seg.Start + s.Start.TotalSeconds, seg.Start + s.End.TotalSeconds, s.Probability);
            }

            if (chunkCacheFile != null)
                AtomicFile.WriteJson(chunkCacheFile, chunkWords, LibraryStore.JsonOpts);

            allWords.AddRange(chunkWords);
        }

        progress(1, $"Transcribed {allWords.Count} words across {speechChunks.Count} speech chunk(s) ({LoadedRuntime ?? "cpu"})");
        return Build(allWords, duration, lang);
    }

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
