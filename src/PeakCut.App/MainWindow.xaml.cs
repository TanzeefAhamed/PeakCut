using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using PeakCut.Core;
using PeakCut.Core.Library;
using PeakCut.Core.Pipeline;
using PeakCut.Core.Tools;
using Whisper.net.Ggml;

namespace PeakCut.App;

public partial class MainWindow : Window
{
    private AppSettings _settings = new();
    private readonly ClipPipeline _pipeline = new();
    private CancellationTokenSource? _cts;
    private JobManifest? _currentJob;
    private ClipResult? _activeClip;
    private string? _pendingDroppedSource;
    private int _wizardStep = 1;
    private bool _suppressProviderChange;
    private bool _isPlaying;
    private readonly Stopwatch _jobClock = new();
    private readonly DispatcherTimer _playerTimer;
    private readonly Stack<Action> _undoStack = new();
    private WeightSuggestion? _pendingWeightSuggestion;

    public MainWindow()
    {
        InitializeComponent();
        _playerTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _playerTimer.Tick += PlayerTimer_Tick;
        Loaded += MainWindow_Loaded;
    }

    // ==================== Blurred Startup Loading Sequence ====================

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        bool reduceAnimations = !SystemParameters.ClientAreaAnimation;
        var bootSw = Stopwatch.StartNew();

        await SetLoadingAsync("Loading settings…", 0.25, reduceAnimations);
        _settings = await Task.Run(AppSettings.Load);

        await SetLoadingAsync("Checking Library & previous jobs…", 0.52, reduceAnimations);
        var libraryDir = _settings.ResolveLibraryFolder();
        int migrated = await Task.Run(() => LibraryStore.MigrateLegacyJobs(libraryDir));

        await SetLoadingAsync("Checking FFmpeg & media tools…", 0.78, reduceAnimations);
        var tools = await Task.Run(ToolLocator.Check);

        await SetLoadingAsync("Loading your library…", 0.94, reduceAnimations);
        var projects = await Task.Run(() => LibraryStore.LoadProjects(libraryDir));

        InitUiFromSettings(tools, projects);
        if (migrated > 0)
            HeaderStatus.Text = $"Copied {migrated} previous job(s) to Library";

        if (!string.IsNullOrWhiteSpace(App.QaCaptureDir))
        {
            await RunQaScreenshotTourAsync(App.QaCaptureDir!);
            Application.Current.Shutdown(0);
            return;
        }

        // Minimum ~1.5 s display time so the reveal feels intentional without fake extra waiting
        var remainingMs = Math.Max(0, 1500 - (int)bootSw.ElapsedMilliseconds);
        await SetLoadingAsync("Ready", 1.0, reduceAnimations);
        if (remainingMs > 0) await Task.Delay(remainingMs);

        RevealWorkspace(reduceAnimations);

        if (!_settings.FirstRunCompleted)
            OpenWizard();
    }

    private async Task SetLoadingAsync(string status, double fraction, bool instant)
    {
        LoadingStatusText.Text = status;
        double targetW = Math.Max(20, 280 * Math.Clamp(fraction, 0, 1));
        if (instant)
        {
            LoadingBarFill.Width = targetW;
        }
        else
        {
            LoadingBarFill.BeginAnimation(WidthProperty, new DoubleAnimation(targetW, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }
        await Task.Yield();
    }

    private void RevealWorkspace(bool instant)
    {
        if (instant)
        {
            WorkspaceBlur.Radius = 0;
            LoadingOverlay.Opacity = 0;
            LoadingOverlay.Visibility = Visibility.Collapsed;
            LoadingOverlay.IsHitTestVisible = false;
            return;
        }

        var blurAnim = new DoubleAnimation(24, 0, TimeSpan.FromMilliseconds(460))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        WorkspaceBlur.BeginAnimation(BlurEffect.RadiusProperty, blurAnim);

        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(380))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fade.Completed += (_, _) =>
        {
            LoadingOverlay.Visibility = Visibility.Collapsed;
            LoadingOverlay.IsHitTestVisible = false;
        };
        LoadingOverlay.BeginAnimation(OpacityProperty, fade);
    }

    // ==================== Window Chrome & Keyboard Shortcuts ====================

    private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) ToggleMaximize();
        else DragMove();
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void ToggleMaximize() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (LoadingOverlay.Visibility == Visibility.Visible || WizardOverlay.Visibility == Visibility.Visible)
            return;

        // Ignore playback shortcuts while typing in text inputs
        bool typing = Keyboard.FocusedElement is TextBox or PasswordBox;

        if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control && ScreenStudio.Visibility == Visibility.Visible && !typing)
        {
            StudioUndo_Click(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }

        if (typing || ScreenStudio.Visibility != Visibility.Visible) return;

        if (e.Key == Key.Space)
        {
            PlayPause_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.Left)
        {
            SeekRelative(-5);
            e.Handled = true;
        }
        else if (e.Key == Key.Right)
        {
            SeekRelative(5);
            e.Handled = true;
        }
    }

    // ==================== Navigation (Sidebar has ONLY Home, Library, Settings) ====================

    private void NavHome_Click(object sender, RoutedEventArgs e) => ShowScreen(ScreenHome);
    private void NavLibrary_Click(object sender, RoutedEventArgs e) { RefreshLibrary(); ShowScreen(ScreenLibrary); }
    private void NavSettings_Click(object sender, RoutedEventArgs e) { RefreshDoctor(); ShowScreen(ScreenSettings); }
    private void ActiveAiFooter_Click(object sender, MouseButtonEventArgs e) { NavSettings.IsChecked = true; RefreshDoctor(); ShowScreen(ScreenSettings); }
    private void StudioBackToLibrary_Click(object sender, RoutedEventArgs e) { NavLibrary.IsChecked = true; RefreshLibrary(); ShowScreen(ScreenLibrary); }

    private void ShowScreen(UIElement target)
    {
        if (target != ScreenStudio) StopPlayer();

        ScreenHome.Visibility = target == ScreenHome ? Visibility.Visible : Visibility.Collapsed;
        ScreenWorking.Visibility = target == ScreenWorking ? Visibility.Visible : Visibility.Collapsed;
        ScreenStudio.Visibility = target == ScreenStudio ? Visibility.Visible : Visibility.Collapsed;
        ScreenLibrary.Visibility = target == ScreenLibrary ? Visibility.Visible : Visibility.Collapsed;
        ScreenSettings.Visibility = target == ScreenSettings ? Visibility.Visible : Visibility.Collapsed;

        // Clear sidebar check while inside automatic Working/Studio views
        if (target == ScreenWorking || target == ScreenStudio)
        {
            NavHome.IsChecked = false;
            NavLibrary.IsChecked = false;
            NavSettings.IsChecked = false;
        }

        if (SystemParameters.ClientAreaAnimation)
        {
            ContentHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0.25, 1.0, TimeSpan.FromMilliseconds(180)));
            ContentSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }
    }

    // ==================== Home: Drop Video Starts Immediately; "Make 2 Shorts" Only For Links ====================

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        bool ok = e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        if (ok) DropZone.BorderBrush = (Brush)FindResource("PeakBlue");
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        DropZone.BorderBrush = (Brush)FindResource("DividerBrush");
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            StartOrSetupFirst(files[0]);
    }

    private void DropZone_Click(object sender, MouseButtonEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Choose a video to turn into 2 shorts",
            Filter = "Video Files|*.mp4;*.mkv;*.mov;*.webm;*.avi|All Files|*.*"
        };
        if (dlg.ShowDialog() == true)
            StartOrSetupFirst(dlg.FileName);
    }

    private void LinkInput_TextChanged(object sender, TextChangedEventArgs e) =>
        MakeFromLinkBtn.IsEnabled = !string.IsNullOrWhiteSpace(LinkInput.Text);

    private void MakeFromLink_Click(object sender, RoutedEventArgs e)
    {
        var url = LinkInput.Text.Trim();
        if (!Fetcher.LooksLikeUrl(url))
        {
            ShowHomeError("That does not look like a web link.", "Paste a full URL starting with https:// (for example a YouTube or Twitch link), or drop a local video file in the box above.");
            return;
        }
        StartOrSetupFirst(url);
    }

    private void StartOrSetupFirst(string source)
    {
        HideHomeError();
        if (!_settings.FirstRunCompleted)
        {
            _pendingDroppedSource = source;
            OpenWizard();
            return;
        }
        _ = RunJobAsync(source);
    }

    private void ShowHomeError(string title, string fix)
    {
        HomeErrorTitle.Text = title;
        HomeErrorFix.Text = fix;
        HomeErrorBanner.Visibility = Visibility.Visible;
    }

    private void HideHomeError() => HomeErrorBanner.Visibility = Visibility.Collapsed;

    // ==================== Working Screen & Pipeline Execution ====================

    private async Task RunJobAsync(string source)
    {
        // For very long local videos (>30 min) with an online AI provider, show estimated AI call count upfront
        if (!Fetcher.LooksLikeUrl(source) && File.Exists(source) && _settings.ActiveProvider != AiProvider.Offline)
        {
            try
            {
                var info = await Fetcher.ProbeAsync(source);
                if (info.Duration > 1800)
                {
                    int estCalls = CandidateFinder.EstimateAiCalls(info.Duration, hasSpeech: true);
                    var ok = MessageBox.Show(
                        $"This video is {(int)(info.Duration / 60)} minutes long.\n\nEstimated AI calls with {AppSettings.Catalog[_settings.ActiveProvider].DisplayName}: about {estCalls} calls (PeakCut sends short low-res clips, never the full source).\n\nContinue?",
                        "Long Video AI Estimate", MessageBoxButton.YesNo, MessageBoxImage.Information);
                    if (ok != MessageBoxResult.Yes) return;
                }
            }
            catch { /* probe errors handled in pipeline */ }
        }

        ResetWorkingScreen(source);
        ShowScreen(ScreenWorking);

        _cts = new CancellationTokenSource();
        _jobClock.Restart();
        HeaderStatus.Text = "Working…";

        var opts = new JobOptions
        {
            Source = source,
            MaxClips = 2,
            MonetizeOnTikTok61Plus = TikTok61Check.IsChecked == true,
            Layout = ParseCombo(LayoutCombo, LayoutMode.Auto),
            Platform = ParseCombo(PlatformCombo, TargetPlatform.Auto),
            Style = ParseCombo(StyleCombo, ContentStyle.Auto),
            CaptionTheme = ParseCombo(CaptionThemeCombo, CaptionTheme.Auto),
            AnalyseFirstMinutes = double.TryParse(MinutesInput.Text.Trim(), out var mins) ? Math.Max(0, mins) : 0,
            HookBanner = HookBannerCheck.IsChecked == true
        };

        var progress = new Progress<PipelineEvent>(OnPipelineEvent);
        try
        {
            var manifest = await _pipeline.RunAsync(opts, _settings, progress, _cts.Token);
            WorkingProgress.Value = 100;
            WorkingPercentText.Text = "100%";
            HeaderStatus.Text = $"Finished in {manifest.TotalSeconds:0.0}s";

            RefreshLibrary();
            OpenInStudio(manifest);
        }
        catch (OperationCanceledException)
        {
            HeaderStatus.Text = "Cancelled";
            NavHome.IsChecked = true;
            ShowScreen(ScreenHome);
        }
        catch (Exception ex)
        {
            HeaderStatus.Text = "Stopped with error";
            NavHome.IsChecked = true;
            ShowScreen(ScreenHome);
            ShowHomeError("PeakCut could not finish this video.", ExplainFix(ex));
        }
        finally
        {
            _jobClock.Stop();
            _cts?.Dispose();
            _cts = null;
        }
    }

    private void CancelJob_Click(object sender, RoutedEventArgs e)
    {
        CancelJobBtn.IsEnabled = false;
        CancelJobBtn.Content = "Cancelling…";
        _cts?.Cancel();
    }

    private void ResetWorkingScreen(string source)
    {
        WorkingSourceTitle.Text = Fetcher.LooksLikeUrl(source) ? source : System.IO.Path.GetFileName(source);
        WorkingProgress.Value = 0;
        WorkingPercentText.Text = "0%";
        WorkingEtaText.Text = "";
        CancelJobBtn.IsEnabled = true;
        CancelJobBtn.Content = "Cancel";

        var muted = (Brush)FindResource("MutedText");
        foreach (var (icon, msg) in AllStepRows())
        {
            icon.Text = "○";
            icon.Foreground = muted;
            msg.Text = "Waiting";
        }
    }

    private void OnPipelineEvent(PipelineEvent ev)
    {
        var (icon, msg) = ev.Stage switch
        {
            Stage.Fetch => (StepIconFetch, StepMsgFetch),
            Stage.Transcribe => (StepIconTranscribe, StepMsgTranscribe),
            Stage.Heat => (StepIconHeat, StepMsgHeat),
            Stage.Pick => (StepIconPick, StepMsgPick),
            Stage.Layouts => (StepIconLayouts, StepMsgLayouts),
            Stage.Render => (StepIconRender, StepMsgRender),
            _ => (StepIconFetch, StepMsgFetch)
        };

        if (ev.State == StageState.Done)
        {
            icon.Text = "✓";
            icon.Foreground = (Brush)FindResource("OkBrush");
            msg.Text = $"{ev.Message} ({ev.ElapsedSeconds:0.0}s)";
        }
        else
        {
            icon.Text = "●";
            icon.Foreground = (Brush)FindResource("PeakBlue");
            msg.Text = ev.Message;
        }

        int idx = (int)ev.Stage;
        double stageFrac = ev.Progress < 0 ? 0.5 : Math.Clamp(ev.Progress, 0, 1);
        double overall = Math.Clamp((idx + stageFrac) / 6.0, 0, 0.99);
        WorkingProgress.Value = overall * 100.0;
        WorkingPercentText.Text = $"{overall * 100:0}%";

        // Show time remaining ONLY when measured from real progress (>12%)
        if (overall >= 0.12 && _jobClock.Elapsed.TotalSeconds >= 2.0)
        {
            double remaining = _jobClock.Elapsed.TotalSeconds * (1.0 - overall) / overall;
            WorkingEtaText.Text = remaining >= 60
                ? $"About {(int)(remaining / 60)}m {(int)(remaining % 60)}s remaining"
                : $"About {Math.Max(1, (int)remaining)}s remaining";
        }
    }

    private (TextBlock Icon, TextBlock Msg)[] AllStepRows() =>
    [
        (StepIconFetch, StepMsgFetch), (StepIconTranscribe, StepMsgTranscribe),
        (StepIconHeat, StepMsgHeat), (StepIconPick, StepMsgPick),
        (StepIconLayouts, StepMsgLayouts), (StepIconRender, StepMsgRender)
    ];

    private static string ExplainFix(Exception ex)
    {
        var msg = ex.Message;
        if (msg.Contains("ffmpeg", StringComparison.OrdinalIgnoreCase))
            return $"{msg} — Install FFmpeg with: winget install Gyan.FFmpeg, then restart PeakCut.";
        if (msg.Contains("not found", StringComparison.OrdinalIgnoreCase))
            return $"{msg} — Check that the file still exists and was not moved.";
        return $"{msg} — Check Settings to verify your AI key or switch to Offline mode, then try again.";
    }

    // ==================== Studio (Clip 1 / Clip 2, 9:16 Player, /10 Score, Export, Undo) ====================

    private void OpenInStudio(JobManifest job)
    {
        _currentJob = job;
        _undoStack.Clear();
        StudioUndoBtn.IsEnabled = false;
        StudioProjectTitle.Text = job.Title;

        ClipTabsPanel.Children.Clear();
        for (int i = 0; i < job.Clips.Count; i++)
        {
            var clip = job.Clips[i];
            var tab = new RadioButton
            {
                Content = $"Clip {clip.Index}",
                Style = (Style)FindResource("ClipTabButton"),
                GroupName = "StudioClipTabs",
                IsChecked = i == 0,
                Tag = clip
            };
            tab.Checked += (_, _) => SelectStudioClip(clip);
            ClipTabsPanel.Children.Add(tab);
        }

        if (job.Clips.Count > 0) SelectStudioClip(job.Clips[0]);
        else ClearStudioClip();

        ShowScreen(ScreenStudio);
    }

    private void SelectStudioClip(ClipResult clip)
    {
        StopPlayer();
        _activeClip = clip;

        StudioClipScore.Text = clip.FormattedScore;
        StudioClipMeta.Text = clip.ScoreScale >= 100
            ? $"{clip.Duration:0}s · {clip.Layout} framing · {clip.MomentType} moment"
            : $"{clip.Duration:0}s · {clip.Layout} framing · Phase 1 score (out of {clip.ScoreScale})";

        if (clip.Rubric is { } rb)
        {
            var w = PlaybookLoader.Load().Weights;
            RubricHookText.Text = $"Hook {rb.Hook}/{w.Hook}";
            RubricEmotionText.Text = $"Emotion {rb.Emotion}/{w.Emotion}";
            RubricStandaloneText.Text = $"Standalone {rb.Standalone}/{w.Standalone}";
            RubricPayoffText.Text = $"Payoff {rb.Payoff}/{w.Payoff}";
            RubricShareText.Text = $"Share {rb.Shareability}/{w.Shareability}";
            RubricPacingText.Text = $"Pacing {rb.Pacing}/{w.Pacing}";
            StudioRubricGrid.Visibility = Visibility.Visible;
        }
        else
        {
            StudioRubricGrid.Visibility = Visibility.Collapsed;
        }

        if (clip.HasOriginalityWarning && !string.IsNullOrWhiteSpace(clip.OriginalityWarning))
        {
            StudioOriginalityText.Text = clip.OriginalityWarning;
            StudioOriginalityBanner.Visibility = Visibility.Visible;
        }
        else
        {
            StudioOriginalityBanner.Visibility = Visibility.Collapsed;
        }

        if (!string.IsNullOrWhiteSpace(_currentJob?.SelectionNote))
        {
            StudioSelectionNote.Text = _currentJob.SelectionNote;
            StudioSelectionNote.Visibility = Visibility.Visible;
        }
        else
        {
            StudioSelectionNote.Visibility = Visibility.Collapsed;
        }

        RefreshPerformanceInsights();
        StudioClipTitle.Text = clip.Title;
        StudioClipWhy.Text = clip.Why;
        StudioClipHook.Text = clip.Hook;
        StudioClipCaption.Text = string.IsNullOrWhiteSpace(clip.Hashtags)
            ? clip.Caption
            : $"{clip.Caption}\n\n{clip.Hashtags}";
        UpdateStudioApprovalUi(clip);

        if (File.Exists(clip.VideoPath))
        {
            ClipPlayer.Source = new Uri(clip.VideoPath);
            ClipPlayer.Position = TimeSpan.Zero;
            ClipPlayer.Play();
            _isPlaying = true;
            PlayPauseBtn.Content = "Pause";
            _playerTimer.Start();
        }
    }

    private void ClearStudioClip()
    {
        _activeClip = null;
        StudioClipScore.Text = "—";
        StudioClipMeta.Text = "No clips were generated for this video.";
        StudioClipTitle.Text = "No moments met the minimum length";
        StudioClipWhy.Text = "Try a longer video or check that the audio contains clear speech.";
        StudioClipHook.Text = "—";
        StudioClipCaption.Text = "";
        ExportClipBtn.IsEnabled = false;
    }

    private void UpdateStudioApprovalUi(ClipResult clip)
    {
        if (clip.Status == ClipStatus.Approved)
        {
            ExportClipBtn.IsEnabled = true;
            ExportClipBtn.Content = "Export Again";
            StudioStatusText.Text = "Approved";
            StudioStatusText.Foreground = (Brush)FindResource("OkBrush");
        }
        else if (clip.Status == ClipStatus.Rejected)
        {
            ExportClipBtn.IsEnabled = clip.WatchedFraction >= 0.6;
            ExportClipBtn.Content = ExportClipBtn.IsEnabled ? "Export Short" : "Watch clip to unlock Export";
            StudioStatusText.Text = "Skipped";
            StudioStatusText.Foreground = (Brush)FindResource("WarnBrush");
        }
        else if (clip.WatchedFraction >= 0.6)
        {
            ExportClipBtn.IsEnabled = true;
            ExportClipBtn.Content = "Export Short";
            StudioStatusText.Text = "Ready to export";
            StudioStatusText.Foreground = (Brush)FindResource("OkBrush");
        }
        else
        {
            ExportClipBtn.IsEnabled = false;
            ExportClipBtn.Content = "Watch clip to unlock Export";
            StudioStatusText.Text = "Watch to unlock export";
            StudioStatusText.Foreground = (Brush)FindResource("MutedText");
        }
    }

    private void ClipPlayer_MediaOpened(object sender, RoutedEventArgs e)
    {
        SeekSlider.Value = 0;
        UpdateTimeLabel();
    }

    private void ClipPlayer_MediaEnded(object sender, RoutedEventArgs e)
    {
        if (_activeClip != null)
        {
            _activeClip.WatchedFraction = 1.0;
            UpdateStudioApprovalUi(_activeClip);
        }
        ClipPlayer.Position = TimeSpan.Zero;
        ClipPlayer.Play();
    }

    private void PlayerTimer_Tick(object? sender, EventArgs e)
    {
        if (!ClipPlayer.NaturalDuration.HasTimeSpan) return;
        var total = ClipPlayer.NaturalDuration.TimeSpan.TotalSeconds;
        var pos = ClipPlayer.Position.TotalSeconds;
        if (total <= 0) return;

        var frac = Math.Clamp(pos / total, 0, 1);
        SeekSlider.Value = frac * 100;
        UpdateTimeLabel();

        if (_activeClip != null && frac > _activeClip.WatchedFraction)
        {
            _activeClip.WatchedFraction = frac;
            if (frac >= 0.6) UpdateStudioApprovalUi(_activeClip);
        }
    }

    private void UpdateTimeLabel()
    {
        var pos = ClipPlayer.Position;
        var dur = ClipPlayer.NaturalDuration.HasTimeSpan ? ClipPlayer.NaturalDuration.TimeSpan : TimeSpan.Zero;
        PlayerTimeText.Text = $"{(int)pos.TotalMinutes}:{pos.Seconds:00} / {(int)dur.TotalMinutes}:{dur.Seconds:00}";
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (_activeClip == null) return;
        if (_isPlaying) { ClipPlayer.Pause(); _isPlaying = false; PlayPauseBtn.Content = "Play"; }
        else { ClipPlayer.Play(); _isPlaying = true; PlayPauseBtn.Content = "Pause"; }
    }

    private void SeekBack_Click(object sender, RoutedEventArgs e) => SeekRelative(-5);
    private void SeekForward_Click(object sender, RoutedEventArgs e) => SeekRelative(5);

    private void SeekRelative(double deltaSeconds)
    {
        if (!ClipPlayer.NaturalDuration.HasTimeSpan) return;
        var dur = ClipPlayer.NaturalDuration.TimeSpan.TotalSeconds;
        var target = Math.Clamp(ClipPlayer.Position.TotalSeconds + deltaSeconds, 0, dur);
        ClipPlayer.Position = TimeSpan.FromSeconds(target);
        UpdateTimeLabel();
    }

    private void SeekSlider_Seek(object sender, MouseButtonEventArgs e)
    {
        if (!ClipPlayer.NaturalDuration.HasTimeSpan) return;
        var dur = ClipPlayer.NaturalDuration.TimeSpan.TotalSeconds;
        ClipPlayer.Position = TimeSpan.FromSeconds(dur * (SeekSlider.Value / 100.0));
        UpdateTimeLabel();
    }

    private void StopPlayer()
    {
        _playerTimer.Stop();
        ClipPlayer.Stop();
        _isPlaying = false;
        PlayPauseBtn.Content = "Play";
    }

    private void ExportClip_Click(object sender, RoutedEventArgs e)
    {
        if (_currentJob == null || _activeClip == null) return;
        var prevStatus = _activeClip.Status;
        var clip = _activeClip;
        var job = _currentJob;

        var dlg = new SaveFileDialog
        {
            Title = "Export vertical short",
            Filter = "MP4 Video|*.mp4",
            FileName = LibraryStore.SanitizeFolderName($"{clip.Index:00}_{clip.Title}") + ".mp4"
        };
        if (dlg.ShowDialog() != true) return;

        var dest = ClipPipeline.ApproveClip(job, clip, dlg.FileName);
        PushUndo(() =>
        {
            clip.Status = prevStatus;
            LibraryStore.SaveManifest(job.ProjectDir, job);
            if (_activeClip == clip) UpdateStudioApprovalUi(clip);
        });
        UpdateStudioApprovalUi(clip);
        HeaderStatus.Text = $"Exported {System.IO.Path.GetFileName(dest)}";
    }

    private void RejectClip_Click(object sender, RoutedEventArgs e)
    {
        if (_currentJob == null || _activeClip == null) return;
        var prevStatus = _activeClip.Status;
        var clip = _activeClip;
        var job = _currentJob;

        ClipPipeline.RejectClip(job, clip);
        PushUndo(() =>
        {
            clip.Status = prevStatus;
            LibraryStore.SaveManifest(job.ProjectDir, job);
            if (_activeClip == clip) UpdateStudioApprovalUi(clip);
        });
        UpdateStudioApprovalUi(clip);
    }

    private void CopyPostPack_Click(object sender, RoutedEventArgs e)
    {
        if (_activeClip == null) return;
        var pack = $"{_activeClip.Title}\n\n{_activeClip.Caption}\n\n{_activeClip.Hashtags}".Trim();
        Clipboard.SetText(pack);
        HeaderStatus.Text = "Copied title, caption & hashtags";
    }

    private void PushUndo(Action undo)
    {
        _undoStack.Push(undo);
        StudioUndoBtn.IsEnabled = _undoStack.Count > 0;
    }

    private void StudioUndo_Click(object sender, RoutedEventArgs e)
    {
        if (_undoStack.Count == 0) return;
        _undoStack.Pop().Invoke();
        StudioUndoBtn.IsEnabled = _undoStack.Count > 0;
        HeaderStatus.Text = "Undid last change";
    }

    private void OpenProjectFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_currentJob != null && Directory.Exists(_currentJob.ProjectDir))
            Process.Start(new ProcessStartInfo("explorer.exe", _currentJob.ProjectDir) { UseShellExecute = true });
    }

    private void SavePostResults_Click(object sender, RoutedEventArgs e)
    {
        if (_currentJob == null || _activeClip == null) return;
        long.TryParse(PerfViewsBox.Text.Trim(), out var views);
        double.TryParse(PerfViewedPctBox.Text.Trim(), out var viewedPct);
        double.TryParse(PerfAvgWatchBox.Text.Trim(), out var avgWatch);
        long.TryParse(PerfSendsBox.Text.Trim(), out var sends);

        PerformanceStore.SaveEntry(_settings.ResolveLibraryFolder(), new PostPerformanceEntry
        {
            ProjectId = _currentJob.Id,
            ClipIndex = _activeClip.Index,
            ClipTitle = _activeClip.Title,
            Platform = _currentJob.Platform,
            Views = views,
            ViewedVsSwipedPct = Math.Clamp(viewedPct, 0, 100),
            AvgPercentWatched = Math.Clamp(avgWatch, 0, 300),
            Sends = sends,
            Rubric = _activeClip.Rubric
        });
        RefreshPerformanceInsights();
        HeaderStatus.Text = "Saved post performance results";
    }

    private void RefreshPerformanceInsights()
    {
        var entries = PerformanceStore.LoadAll(_settings.ResolveLibraryFolder());
        var playbook = PlaybookLoader.Load();
        _pendingWeightSuggestion = PerformanceStore.SuggestWeightAdjustments(entries, playbook.Weights);
        if (_pendingWeightSuggestion != null)
        {
            PerfInsightsText.Text = _pendingWeightSuggestion.Summary + "\n" + string.Join("\n", _pendingWeightSuggestion.Insights);
            ApplyWeightsBtn.Visibility = Visibility.Visible;
        }
        else
        {
            PerfInsightsText.Text = entries.Count == 0
                ? "Log views, viewed-vs-swiped %, avg % watched, and sends after posting to compare against the rubric."
                : $"{entries.Count} post(s) logged. Log at least 3 posts with rubric scores to unlock weight suggestions.";
            ApplyWeightsBtn.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplySuggestedWeights_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingWeightSuggestion == null) return;
        var w = _pendingWeightSuggestion.SuggestedWeights;
        var res = MessageBox.Show(
            $"Update your 100-point rubric weights to:\n\nHook {w.Hook} · Emotion {w.Emotion} · Standalone {w.Standalone} · Payoff {w.Payoff} · Shareability {w.Shareability} · Pacing {w.Pacing}\n\nApply these weights?",
            "Apply Rubric Weight Update", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (res != MessageBoxResult.Yes) return;
        PlaybookLoader.SaveUserApprovedWeights(w);
        ApplyWeightsBtn.Visibility = Visibility.Collapsed;
        HeaderStatus.Text = "Updated rubric weights";
    }

    // ==================== Library Screen ====================

    private void RefreshLibrary(List<JobManifest>? preloaded = null)
    {
        var libDir = _settings.ResolveLibraryFolder();
        var projects = preloaded ?? LibraryStore.LoadProjects(libDir);
        LibrarySubtitle.Text = $"{projects.Count} project(s) in {libDir}";
        LibraryList.ItemsSource = projects.Select(p => new LibraryRowVm(p)).ToList();
        LibraryEmptyText.Visibility = projects.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OpenLibraryItem_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is LibraryRowVm vm) OpenInStudio(vm.Manifest);
    }

    private void DeleteLibraryItem_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not LibraryRowVm vm) return;
        var res = MessageBox.Show(
            $"Delete '{vm.Title}' from your Library?\n\nFolder:\n{vm.Manifest.ProjectDir}\n\nThis removes the generated clips and cannot be undone. Your original source video is not touched.",
            "Confirm Delete", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (res != MessageBoxResult.Yes) return;

        LibraryStore.DeleteProject(vm.Manifest.ProjectDir);
        RefreshLibrary();
        HeaderStatus.Text = $"Deleted {vm.Title}";
    }

    private void OpenLibraryFolder_Click(object sender, RoutedEventArgs e)
    {
        Process.Start(new ProcessStartInfo("explorer.exe", _settings.ResolveLibraryFolder()) { UseShellExecute = true });
    }

    // ==================== Settings & DPAPI Provider Management ====================

    private void InitUiFromSettings(IReadOnlyList<ToolStatus> tools, List<JobManifest> projects)
    {
        _suppressProviderChange = true;
        SettingsProviderCombo.ItemsSource = Enum.GetValues<AiProvider>()
            .Select(p => new ProviderComboItem(p, AppSettings.Catalog[p].DisplayName)).ToList();
        SettingsProviderCombo.DisplayMemberPath = nameof(ProviderComboItem.Label);

        WizardProviderCombo.ItemsSource = Enum.GetValues<AiProvider>()
            .Select(p => new ProviderComboItem(p, AppSettings.Catalog[p].DisplayName)).ToList();
        WizardProviderCombo.DisplayMemberPath = nameof(ProviderComboItem.Label);

        SelectProviderCombo(SettingsProviderCombo, _settings.ActiveProvider);
        SelectProviderCombo(WizardProviderCombo, _settings.ActiveProvider);
        _suppressProviderChange = false;

        SettingsLibraryBox.Text = _settings.ResolveLibraryFolder();
        SettingsCustomPromptBox.Text = _settings.CustomViralInstructions;
        SelectComboText(WhisperModelCombo, _settings.WhisperModel.ToString());
        UseGpuCheck.IsChecked = _settings.UseGpu;
        HookBannerCheck.IsChecked = _settings.HookBanner;

        LoadProviderIntoSettings(_settings.ActiveProvider);
        UpdateSidebarAi();
        PopulateDoctor(tools);
        RefreshLibrary(projects);
    }

    private void SettingsProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressProviderChange || SettingsProviderCombo.SelectedItem is not ProviderComboItem item) return;
        LoadProviderIntoSettings(item.Provider);
    }

    private void LoadProviderIntoSettings(AiProvider p)
    {
        var meta = AppSettings.Catalog[p];
        var cfg = _settings.GetProviderConfig(p);
        SettingsProviderHint.Text = meta.Tagline;

        bool needsKey = p != AiProvider.Offline;
        SettingsApiKeyBox.IsEnabled = needsKey;
        SettingsApiKeyBox.Password = _settings.ResolveApiKey(p);
        SettingsKeyLabel.Text = _settings.HasStoredKey(p)
            ? "API Key (encrypted with Windows DPAPI ✓)"
            : (string.IsNullOrEmpty(meta.EnvVar) ? "API Key (optional)" : $"API Key (or {meta.EnvVar})");
        SettingsGetKeyBtn.Visibility = string.IsNullOrEmpty(meta.KeyUrl) ? Visibility.Collapsed : Visibility.Visible;

        SettingsBaseUrlBox.IsEnabled = needsKey;
        SettingsBaseUrlBox.Text = cfg.BaseUrl;

        var modelIds = cfg.LiveModels.Select(m => m.Id).ToList();
        if (!modelIds.Contains(cfg.Model)) modelIds.Insert(0, cfg.Model);
        SettingsModelCombo.ItemsSource = modelIds;
        SettingsModelCombo.Text = cfg.Model;
        SettingsModelCombo.IsEnabled = needsKey;
        FetchModelsBtn.IsEnabled = needsKey;
        UpdateCapabilitiesLabel(p, cfg.Model);
    }

    private void SettingsModelCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SettingsProviderCombo.SelectedItem is ProviderComboItem item && SettingsModelCombo.SelectedItem is string id)
            UpdateCapabilitiesLabel(item.Provider, id);
    }

    private void UpdateCapabilitiesLabel(AiProvider p, string modelId)
    {
        var cfg = _settings.GetProviderConfig(p);
        var info = cfg.LiveModels.FirstOrDefault(m => string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase))
                   ?? AiProviderClient.InferCapabilities(p, modelId);
        ModelCapabilitiesText.Text = p == AiProvider.Offline
            ? "Capabilities: Local audio loudness & speech speed"
            : $"Capabilities: {info.CapabilitySummary}";
    }

    private void ChangeLibraryFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Choose your PeakCut Library folder", InitialDirectory = _settings.ResolveLibraryFolder() };
        if (dlg.ShowDialog() != true) return;
        _settings.LibraryFolder = dlg.FolderName;
        _settings.Save();
        SettingsLibraryBox.Text = dlg.FolderName;
        LibraryStore.MigrateLegacyJobs(dlg.FolderName);
        RefreshLibrary();
        SettingsStatusMsg.Foreground = (Brush)FindResource("OkBrush");
        SettingsStatusMsg.Text = $"Library folder updated to {dlg.FolderName}.";
    }

    private void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsProviderCombo.SelectedItem is not ProviderComboItem item) return;
        var p = item.Provider;
        var meta = AppSettings.Catalog[p];
        var baseUrl = SettingsBaseUrlBox.Text.Trim();

        if (!string.IsNullOrWhiteSpace(baseUrl) && !string.IsNullOrEmpty(meta.DefaultBaseUrl) &&
            !string.Equals(baseUrl.TrimEnd('/'), meta.DefaultBaseUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
        {
            var warn = MessageBox.Show(
                $"You changed {meta.DisplayName}'s Base URL to:\n{baseUrl}\n\nYour API key will be sent to that server. Continue?",
                "Custom Base URL Warning", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (warn != MessageBoxResult.Yes) return;
        }

        _settings.ActiveProvider = p;
        _settings.SetApiKey(p, SettingsApiKeyBox.Password);
        var cfg = _settings.GetProviderConfig(p);
        cfg.Model = string.IsNullOrWhiteSpace(SettingsModelCombo.Text) ? meta.FallbackModel : SettingsModelCombo.Text.Trim();
        cfg.BaseUrl = string.IsNullOrWhiteSpace(baseUrl) ? meta.DefaultBaseUrl : baseUrl;

        _settings.CustomViralInstructions = SettingsCustomPromptBox.Text.Trim();
        if (Enum.TryParse<GgmlType>((WhisperModelCombo.SelectedItem as ComboBoxItem)?.Content?.ToString(), out var wm))
            _settings.WhisperModel = wm;
        _settings.UseGpu = UseGpuCheck.IsChecked == true;
        _settings.FirstRunCompleted = true;
        _settings.Save();

        LoadProviderIntoSettings(p);
        UpdateSidebarAi();
        RefreshDoctor();
        SettingsStatusMsg.Foreground = (Brush)FindResource("OkBrush");
        SettingsStatusMsg.Text = $"Saved. Active AI: {_settings.ActiveSummary()}.";
    }

    private async void FetchLiveModels_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsProviderCombo.SelectedItem is not ProviderComboItem item) return;
        var p = item.Provider;
        FetchModelsBtn.IsEnabled = false;
        SettingsStatusMsg.Foreground = (Brush)FindResource("MutedText");
        SettingsStatusMsg.Text = "Fetching live models & capabilities…";
        try
        {
            var key = !string.IsNullOrWhiteSpace(SettingsApiKeyBox.Password) ? SettingsApiKeyBox.Password.Trim() : _settings.ResolveApiKey(p);
            var list = await AiProviderClient.FetchModelsAsync(p, key, SettingsBaseUrlBox.Text.Trim());
            var cfg = _settings.GetProviderConfig(p);
            cfg.LiveModels = list;
            cfg.ModelsFetchedUtc = DateTime.UtcNow;
            var best = AiProviderClient.PickBestFallback(p, list);
            if (!list.Any(m => string.Equals(m.Id, SettingsModelCombo.Text, StringComparison.OrdinalIgnoreCase)))
                cfg.Model = best;
            _settings.Save();

            SettingsModelCombo.ItemsSource = list.Select(m => m.Id).ToList();
            SettingsModelCombo.Text = cfg.Model;
            UpdateCapabilitiesLabel(p, cfg.Model);
            SettingsStatusMsg.Foreground = (Brush)FindResource("OkBrush");
            SettingsStatusMsg.Text = $"Loaded {list.Count} live model(s) for {AppSettings.Catalog[p].DisplayName}.";
        }
        catch (Exception ex)
        {
            SettingsStatusMsg.Foreground = (Brush)FindResource("ErrBrush");
            SettingsStatusMsg.Text = ex.Message;
        }
        finally
        {
            FetchModelsBtn.IsEnabled = p != AiProvider.Offline;
        }
    }

    private async void TestSettingsConnection_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsProviderCombo.SelectedItem is not ProviderComboItem item) return;
        SettingsTestBtn.IsEnabled = false;
        SettingsStatusMsg.Foreground = (Brush)FindResource("MutedText");
        SettingsStatusMsg.Text = "Testing connection & finding best active model…";
        var p = item.Provider;
        var key = !string.IsNullOrWhiteSpace(SettingsApiKeyBox.Password) ? SettingsApiKeyBox.Password.Trim() : _settings.ResolveApiKey(p);
        var cfg = _settings.GetProviderConfig(p);
        var model = string.IsNullOrWhiteSpace(SettingsModelCombo.Text) ? AppSettings.Catalog[p].FallbackModel : SettingsModelCombo.Text.Trim();
        var (ok, chosen, msg) = await AiProviderClient.FindWorkingModelAsync(p, key, model, SettingsBaseUrlBox.Text.Trim(), cfg.LiveModels);
        if (ok)
        {
            cfg.Model = chosen;
            SettingsModelCombo.Text = chosen;
            UpdateCapabilitiesLabel(p, chosen);
        }
        SettingsStatusMsg.Foreground = (Brush)FindResource(ok ? "OkBrush" : "ErrBrush");
        SettingsStatusMsg.Text = ok ? $"✓ {msg}" : msg;
        SettingsTestBtn.IsEnabled = true;
    }

    private void SettingsGetKey_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsProviderCombo.SelectedItem is ProviderComboItem item)
        {
            var url = AppSettings.Catalog[item.Provider].KeyUrl;
            if (!string.IsNullOrWhiteSpace(url))
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
    }

    private void OpenWizardFromSettings_Click(object sender, RoutedEventArgs e) => OpenWizard();

    private void UpdateSidebarAi()
    {
        var meta = AppSettings.Catalog[_settings.ActiveProvider];
        var cfg = _settings.GetProviderConfig(_settings.ActiveProvider);
        SidebarAiName.Text = meta.DisplayName;
        SidebarAiSub.Text = _settings.ActiveProvider == AiProvider.Offline
            ? "No key needed"
            : (_settings.HasUsableProvider(_settings.ActiveProvider) ? cfg.Model : "Key needed · Click to set");
    }

    private void RefreshDoctor() => PopulateDoctor(ToolLocator.Check());

    private void PopulateDoctor(IReadOnlyList<ToolStatus> tools)
    {
        var ok = (Brush)FindResource("OkBrush");
        var warn = (Brush)FindResource("WarnBrush");
        DoctorList.ItemsSource = tools.Select(t => new
        {
            Badge = t.Found ? "OK" : "Setup",
            BadgeColor = t.Found ? ok : warn,
            t.Name,
            Info = t.Found ? t.Path : t.Detail
        }).ToList();
    }

    // ==================== First-Run Wizard ====================

    private void OpenWizard()
    {
        _wizardStep = 1;
        WizardLibraryBox.Text = _settings.ResolveLibraryFolder();
        SelectProviderCombo(WizardProviderCombo, _settings.ActiveProvider);
        WizardApiKeyBox.Password = _settings.ResolveApiKey(_settings.ActiveProvider);
        UpdateWizardUi();
        WizardOverlay.Visibility = Visibility.Visible;
    }

    private void UpdateWizardUi()
    {
        WizardStep1.Visibility = _wizardStep == 1 ? Visibility.Visible : Visibility.Collapsed;
        WizardStep2.Visibility = _wizardStep == 2 ? Visibility.Visible : Visibility.Collapsed;
        WizardStep3.Visibility = _wizardStep == 3 ? Visibility.Visible : Visibility.Collapsed;
        WizardBackBtn.Visibility = _wizardStep > 1 ? Visibility.Visible : Visibility.Collapsed;

        WizardStepIndicator.Text = _wizardStep switch
        {
            1 => "Step 1 of 3 — Choose your Library folder",
            2 => "Step 2 of 3 — Choose your AI (or Offline mode)",
            _ => "Step 3 of 3 — Test & finish"
        };
        WizardNextBtn.Content = _wizardStep == 3 ? "Finish Setup" : "Continue";

        if (_wizardStep == 2) UpdateWizardProviderFields();
        if (_wizardStep == 3)
        {
            var p = SelectedWizardProvider();
            var meta = AppSettings.Catalog[p];
            WizardSummaryText.Text = p == AiProvider.Offline
                ? $"Library: {WizardLibraryBox.Text}\nAI Mode: Offline (no API key required — scores moments locally)."
                : $"Library: {WizardLibraryBox.Text}\nAI Provider: {meta.DisplayName}\nClick Test AI Connection to confirm your key works, or finish now.";
            WizardTestBtn.Visibility = p == AiProvider.Offline ? Visibility.Collapsed : Visibility.Visible;
            WizardTestStatus.Text = "";
        }
    }

    private AiProvider SelectedWizardProvider() =>
        (WizardProviderCombo.SelectedItem as ProviderComboItem)?.Provider ?? AiProvider.Gemini;

    private void WizardProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateWizardProviderFields();

    private void UpdateWizardProviderFields()
    {
        var p = SelectedWizardProvider();
        var meta = AppSettings.Catalog[p];
        bool offline = p == AiProvider.Offline;
        WizardKeyPanel.Visibility = offline ? Visibility.Collapsed : Visibility.Visible;
        WizardOfflineHint.Visibility = offline ? Visibility.Visible : Visibility.Collapsed;
        WizardGetKeyBtn.Visibility = string.IsNullOrEmpty(meta.KeyUrl) ? Visibility.Collapsed : Visibility.Visible;
        WizardKeyLabel.Text = $"{meta.DisplayName} API Key (encrypted with Windows DPAPI)";
        WizardApiKeyBox.Password = _settings.ResolveApiKey(p);
    }

    private void WizardBrowseLibrary_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Choose your PeakCut Library folder", InitialDirectory = WizardLibraryBox.Text };
        if (dlg.ShowDialog() == true) WizardLibraryBox.Text = dlg.FolderName;
    }

    private void WizardGetKey_Click(object sender, RoutedEventArgs e)
    {
        var url = AppSettings.Catalog[SelectedWizardProvider()].KeyUrl;
        if (!string.IsNullOrWhiteSpace(url))
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    private async void WizardTest_Click(object sender, RoutedEventArgs e)
    {
        var p = SelectedWizardProvider();
        var key = WizardApiKeyBox.Password.Trim();
        WizardTestBtn.IsEnabled = false;
        WizardTestStatus.Foreground = (Brush)FindResource("MutedText");
        WizardTestStatus.Text = "Testing key & discovering live models…";

        try
        {
            var cfg = _settings.GetProviderConfig(p);
            var models = await AiProviderClient.FetchModelsAsync(p, key, cfg.BaseUrl);
            if (models.Count > 0)
            {
                cfg.LiveModels = models;
                cfg.ModelsFetchedUtc = DateTime.UtcNow;
            }
            var (ok, chosen, msg) = await AiProviderClient.FindWorkingModelAsync(p, key, cfg.Model, cfg.BaseUrl, models);
            if (ok) cfg.Model = chosen;
            WizardTestStatus.Foreground = (Brush)FindResource(ok ? "OkBrush" : "ErrBrush");
            WizardTestStatus.Text = ok ? $"✓ {msg} ({models.Count} live models found)" : msg;
        }
        catch (Exception ex)
        {
            WizardTestStatus.Foreground = (Brush)FindResource("ErrBrush");
            WizardTestStatus.Text = ex.Message;
        }
        finally { WizardTestBtn.IsEnabled = true; }
    }

    private void WizardBack_Click(object sender, RoutedEventArgs e)
    {
        if (_wizardStep > 1) { _wizardStep--; UpdateWizardUi(); }
    }

    private void WizardNext_Click(object sender, RoutedEventArgs e)
    {
        if (_wizardStep < 3)
        {
            _wizardStep++;
            UpdateWizardUi();
            return;
        }

        // Commit wizard setup
        var p = SelectedWizardProvider();
        _settings.LibraryFolder = WizardLibraryBox.Text.Trim();
        _settings.ActiveProvider = p;
        if (p != AiProvider.Offline) _settings.SetApiKey(p, WizardApiKeyBox.Password);
        _settings.FirstRunCompleted = true;
        _settings.Save();

        LibraryStore.MigrateLegacyJobs(_settings.ResolveLibraryFolder());
        SettingsLibraryBox.Text = _settings.ResolveLibraryFolder();
        SelectProviderCombo(SettingsProviderCombo, p);
        LoadProviderIntoSettings(p);
        UpdateSidebarAi();
        RefreshLibrary();
        RefreshDoctor();

        WizardOverlay.Visibility = Visibility.Collapsed;

        // If the user dropped a video before finishing setup, start it immediately now
        if (!string.IsNullOrWhiteSpace(_pendingDroppedSource))
        {
            var queued = _pendingDroppedSource;
            _pendingDroppedSource = null;
            _ = RunJobAsync(queued);
        }
    }

    // ==================== QA Screenshot Tour (--qa-capture) ====================

    private async Task RunQaScreenshotTourAsync(string outDir)
    {
        Directory.CreateDirectory(outDir);

        // 1. Blurred Loading Overlay
        LoadingOverlay.Visibility = Visibility.Visible;
        LoadingOverlay.Opacity = 1;
        WorkspaceBlur.Radius = 24;
        LoadingStatusText.Text = "Checking FFmpeg & media tools…";
        LoadingBarFill.Width = 210;
        await SaveWindowPngAsync(System.IO.Path.Combine(outDir, "01_loading.png"));

        // Reveal workspace cleanly
        WorkspaceBlur.Radius = 0;
        LoadingOverlay.Visibility = Visibility.Collapsed;

        // 2. First-Run Wizard
        OpenWizard();
        await SaveWindowPngAsync(System.IO.Path.Combine(outDir, "02_wizard.png"));
        WizardOverlay.Visibility = Visibility.Collapsed;

        // 3. Home screen
        NavHome.IsChecked = true;
        ShowScreen(ScreenHome);
        await SaveWindowPngAsync(System.IO.Path.Combine(outDir, "03_home.png"));

        // 4. Working screen (realistic in-progress state)
        ResetWorkingScreen("Sample_Stream_Highlight.mp4");
        OnPipelineEvent(new PipelineEvent(Stage.Fetch, StageState.Done, 1, "Sample_Stream_Highlight (75s ready)", 1.2));
        OnPipelineEvent(new PipelineEvent(Stage.Transcribe, StageState.Done, 1, "218 words (Vulkan)", 4.8));
        OnPipelineEvent(new PipelineEvent(Stage.Heat, StageState.Done, 1, "4 energy peak(s)", 0.1));
        OnPipelineEvent(new PipelineEvent(Stage.Pick, StageState.Running, 0.5, "Finding the best moments…"));
        WorkingEtaText.Text = "About 14s remaining";
        ShowScreen(ScreenWorking);
        await SaveWindowPngAsync(System.IO.Path.Combine(outDir, "04_working.png"));

        // 5. Library screen
        NavLibrary.IsChecked = true;
        RefreshLibrary();
        ShowScreen(ScreenLibrary);
        await SaveWindowPngAsync(System.IO.Path.Combine(outDir, "05_library.png"));

        // 6. Studio screen (open first real project in library if present)
        var projects = LibraryStore.LoadProjects(_settings.ResolveLibraryFolder());
        if (projects.Count > 0)
        {
            OpenInStudio(projects[0]);
            await Task.Delay(700); // allow MediaElement to render first frame
            ClipPlayer.Pause();
            _isPlaying = false;
            PlayPauseBtn.Content = "Play";
            await SaveWindowPngAsync(System.IO.Path.Combine(outDir, "06_studio.png"));
            StopPlayer();
        }

        // 7. Settings screen (Advanced collapsed + Advanced expanded)
        NavSettings.IsChecked = true;
        SettingsAdvancedExpander.IsExpanded = false;
        ShowScreen(ScreenSettings);
        await SaveWindowPngAsync(System.IO.Path.Combine(outDir, "07_settings.png"));

        SettingsAdvancedExpander.IsExpanded = true;
        await SaveWindowPngAsync(System.IO.Path.Combine(outDir, "08_settings_advanced.png"));
    }

    private async Task SaveWindowPngAsync(string filePath)
    {
        UpdateLayout();
        await Task.Delay(180);
        var dpi = VisualTreeHelper.GetDpi(this);
        int w = Math.Max(1, (int)Math.Round(ActualWidth * dpi.DpiScaleX));
        int h = Math.Max(1, (int)Math.Round(ActualHeight * dpi.DpiScaleY));
        var rtb = new RenderTargetBitmap(w, h, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        rtb.Render(this);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        await using var fs = File.Create(filePath);
        encoder.Save(fs);
    }

    // ==================== Helpers & ViewModels ====================

    private static T ParseCombo<T>(ComboBox cb, T fallback) where T : struct, Enum =>
        Enum.TryParse<T>((cb.SelectedItem as ComboBoxItem)?.Content?.ToString(), true, out var v) ? v : fallback;

    private static void SelectComboText(ComboBox cb, string value)
    {
        foreach (ComboBoxItem item in cb.Items)
            if (string.Equals(item.Content?.ToString(), value, StringComparison.OrdinalIgnoreCase))
            { cb.SelectedItem = item; return; }
    }

    private static void SelectProviderCombo(ComboBox cb, AiProvider p)
    {
        if (cb.ItemsSource is IEnumerable<ProviderComboItem> items)
            cb.SelectedItem = items.FirstOrDefault(x => x.Provider == p);
    }

    private sealed record ProviderComboItem(AiProvider Provider, string Label);

    private sealed class LibraryRowVm(JobManifest manifest)
    {
        public JobManifest Manifest { get; } = manifest;
        public string Title => Manifest.Title;
        public string FirstThumb => Manifest.Clips.FirstOrDefault(c => File.Exists(c.ThumbnailPath))?.ThumbnailPath ?? "";
        public string Meta => $"{Manifest.Clips.Count} clip(s) · {Manifest.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm} · {Manifest.AiProvider}";
    }
}
