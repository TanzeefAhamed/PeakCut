using System.IO;
using System.Windows;
using PeakCut.Core.Tools;

namespace PeakCut.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash(args.Exception);
            MessageBox.Show(args.Exception.ToString(), "PeakCut Startup Error", MessageBoxButton.OK, MessageBoxImage.Error);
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
