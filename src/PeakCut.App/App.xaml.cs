using System.IO;
using System.Windows;
using PeakCut.Core.Tools;

namespace PeakCut.App;

public partial class App : Application
{
    public static string? QaCaptureDir { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        for (int i = 0; i < e.Args.Length; i++)
        {
            if (e.Args[i] == "--qa-capture" && i + 1 < e.Args.Length)
                QaCaptureDir = e.Args[++i];
        }

        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash(args.Exception);
            MessageBox.Show(
                $"PeakCut hit an unexpected error:\n\n{args.Exception.Message}\n\nDetails were saved to %LOCALAPPDATA%\\PeakCut\\crash.log.",
                "PeakCut Error", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
            Shutdown(1);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex) LogCrash(ex);
        };
        base.OnStartup(e);
    }

    private static void LogCrash(Exception ex)
    {
        try
        {
            File.WriteAllText(Path.Combine(AppPaths.Ensure(AppPaths.Root), "crash.log"),
                $"{DateTime.Now:O}\n{ex}\n");
        }
        catch { }
    }
}
