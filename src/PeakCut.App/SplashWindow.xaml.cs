using System.Windows;
using System.Windows.Media.Animation;
using PeakCut.Core;
using PeakCut.Core.Tools;

namespace PeakCut.App;

public partial class SplashWindow : Window
{
    public SplashWindow()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        // Fade in splash card + start equalizer pulse
        RootCard.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(320)));
        if (Resources["EqualizerAnim"] is Storyboard sb) sb.Begin();

        await StepAsync("Checking FFmpeg & media tools…", 0.32, 320);
        var tools = await Task.Run(ToolLocator.Check);

        await StepAsync("Loading studio settings & history…", 0.68, 300);
        var settings = await Task.Run(AppSettings.Load);

        var okCount = tools.Count(t => t.Found);
        await StepAsync($"Ready ({okCount}/{tools.Count} tools detected) — launching…", 1.0, 320);

        // Open MainWindow with fade-in, then fade out splash
        var main = new MainWindow(settings, tools);
        Application.Current.MainWindow = main;
        main.Opacity = 0;
        main.Show();
        main.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(320)));

        var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(260));
        fadeOut.Completed += (_, _) => Close();
        RootCard.BeginAnimation(OpacityProperty, fadeOut);
    }

    private async Task StepAsync(string text, double frac, int ms)
    {
        StatusText.Text = text;
        var targetW = Math.Max(12, (ActualWidth - 96) * frac);
        ProgressFill.BeginAnimation(WidthProperty, new DoubleAnimation(targetW, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
        await Task.Delay(ms);
    }
}
