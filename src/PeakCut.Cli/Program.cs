using System.Globalization;
using PeakCut.Core;
using PeakCut.Core.Pipeline;
using PeakCut.Core.Tools;

namespace PeakCut.Cli;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return 0;
        }

        var cmd = args[0].ToLowerInvariant();
        try
        {
            return cmd switch
            {
                "doctor" => RunDoctor(),
                "run" => await RunJobAsync(args[1..]),
                _ => await RunJobAsync(args)
            };
        }
        catch (OperationCanceledException)
        {
            WriteColor("\nCancelled.", ConsoleColor.Yellow);
            return 130;
        }
        catch (Exception ex)
        {
            WriteColor($"\nError: {ex.Message}", ConsoleColor.Red);
            return 1;
        }
    }

    private static int RunDoctor()
    {
        WriteHeader();
        Console.WriteLine("Checking local environment...\n");
        foreach (var t in ToolLocator.Check())
        {
            WriteColor(t.Found ? "  [OK] " : "  [!!] ", t.Found ? ConsoleColor.Green : ConsoleColor.Yellow, newline: false);
            Console.WriteLine($"{t.Name,-12} {(t.Found ? t.Path : t.Detail)}");
        }

        var s = AppSettings.Load();
        Console.WriteLine($"\n  AI Provider : {s.Provider} (model: {s.GeminiModel})");
        Console.WriteLine($"  Whisper     : {s.WhisperModel} ({s.WhisperQuantization}), GPU={s.UseGpu}");
        Console.WriteLine($"  Jobs Folder : {s.ResolveOutputRoot()}");
        return 0;
    }

    private static async Task<int> RunJobAsync(string[] args)
    {
        if (args.Length == 0) { PrintUsage(); return 1; }

        var settings = AppSettings.Load();
        string? source = null;
        int maxClips = settings.DefaultMaxClips;
        double minSec = 20, maxSec = 60, firstMinutes = 0;
        var layout = settings.DefaultLayout;
        bool hookBanner = settings.HookBanner;
        string? outRoot = null;

        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            switch (a)
            {
                case "--clips" or "-n" when i + 1 < args.Length:
                    maxClips = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--min" when i + 1 < args.Length:
                    minSec = double.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--max" when i + 1 < args.Length:
                    maxSec = double.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--minutes" when i + 1 < args.Length:
                    firstMinutes = double.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--layout" when i + 1 < args.Length:
                    layout = Enum.Parse<LayoutMode>(args[++i], ignoreCase: true);
                    break;
                case "--provider" when i + 1 < args.Length:
                    settings.Provider = Enum.Parse<AiProvider>(args[++i], ignoreCase: true);
                    break;
                case "--model" when i + 1 < args.Length:
                    settings.GeminiModel = args[++i];
                    break;
                case "--whisper" when i + 1 < args.Length:
                    settings.WhisperModel = Enum.Parse<Whisper.net.Ggml.GgmlType>(args[++i], ignoreCase: true);
                    break;
                case "--no-hook":
                    hookBanner = false;
                    break;
                case "--cpu":
                    settings.UseGpu = false;
                    break;
                case "--out" or "-o" when i + 1 < args.Length:
                    outRoot = args[++i];
                    break;
                default:
                    if (!a.StartsWith('-') && source == null) source = a;
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(source))
        {
            WriteColor("Missing <link-or-file> argument.", ConsoleColor.Red);
            return 1;
        }

        WriteHeader();
        Console.WriteLine($"  Source : {source}");
        Console.WriteLine($"  Target : up to {maxClips} clips ({minSec:0}-{maxSec:0}s), layout={layout}, provider={settings.Provider}\n");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        var lastStage = (Stage)(-1);
        var consoleLock = new object();
        var progress = new Progress<PipelineEvent>(ev =>
        {
            lock (consoleLock)
            {
                if (ev.Stage != lastStage && ev.State == StageState.Running)
                {
                    lastStage = ev.Stage;
                    WriteColor($"  ■ {ev.Stage.ToString().ToUpperInvariant(),-11}", ConsoleColor.Cyan, newline: false);
                    Console.WriteLine(ev.Message);
                }
                else if (ev.State == StageState.Done)
                {
                    WriteColor($"  ✓ {ev.Stage.ToString().ToUpperInvariant(),-11}", ConsoleColor.Green, newline: false);
                    Console.WriteLine($"{ev.Message} ({ev.ElapsedSeconds:0.0}s)");
                }
            }
        });

        var pipeline = new ClipPipeline();
        var manifest = await pipeline.RunAsync(new JobOptions
        {
            Source = source,
            MaxClips = maxClips,
            MinClipSeconds = minSec,
            MaxClipSeconds = maxSec,
            Layout = layout,
            AnalyseFirstMinutes = firstMinutes,
            HookBanner = hookBanner,
            OutputRoot = outRoot
        }, settings, progress, cts.Token);

        Console.WriteLine();
        WriteColor($"Done in {manifest.TotalSeconds:0.0}s — {manifest.Clips.Count} clip(s) ready for review:", ConsoleColor.White);
        foreach (var c in manifest.Clips)
        {
            WriteColor($"  #{c.Index:00} [{c.Score:0.0}/10] ", ConsoleColor.Yellow, newline: false);
            Console.WriteLine($"{c.Title} ({c.Duration:0}s, {c.Layout})");
            Console.WriteLine($"       Hook : {c.Hook}");
            Console.WriteLine($"       Why  : {c.Why}");
            Console.WriteLine($"       File : {c.VideoPath}");
        }
        Console.WriteLine($"\n  Review Sheet: {manifest.ReviewSheetPath}");
        return 0;
    }

    private static void WriteHeader()
    {
        WriteColor("  PEAKCUT", ConsoleColor.Blue, newline: false);
        Console.WriteLine(" — AI Viral Shorts Clipper (.NET 10 / Whisper.net / Gemini)\n");
    }

    private static void PrintUsage()
    {
        WriteHeader();
        Console.WriteLine("""
Usage:
  peakcut run <link-or-file> [options]
  peakcut doctor

Options:
  -n, --clips <N>          Max clips to pick (default: 4)
  --min <sec>              Minimum clip length in seconds (default: 20)
  --max <sec>              Maximum clip length in seconds (default: 60)
  --minutes <M>            Only analyse first M minutes of a long stream (default: 0 = full)
  --layout <mode>          Auto | Streamer | TalkingHead | Fit (default: Auto)
  --provider <p>           GeminiCli | GeminiApi | Offline (default: GeminiCli)
  --whisper <model>        Tiny | Base | Small | Medium | LargeV3Turbo (default: LargeV3Turbo)
  --no-hook                Disable top hook banner
  --cpu                    Force CPU for Whisper & FFmpeg
  -o, --out <dir>          Custom output folder
""");
    }

    private static void WriteColor(string text, ConsoleColor color, bool newline = true)
    {
        var prev = Console.ForegroundColor;
        Console.ForegroundColor = color;
        if (newline) Console.WriteLine(text); else Console.Write(text);
        Console.ForegroundColor = prev;
    }
}
