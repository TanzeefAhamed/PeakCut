using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using PeakCut.Core;
using PeakCut.Core.Pipeline;
using PeakCut.Core.Tools;
using Whisper.net.Ggml;

namespace PeakCut.App;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly ClipPipeline _pipeline = new();
    private CancellationTokenSource? _cts;
    private JobManifest? _currentJob;
    private HeatMap? _lastHeat;
    private readonly DispatcherTimer _playerTimer;
    private bool _isPlaying;
    private AiProvider _editingProvider;
    private bool _suppressProviderEvent;

    public MainWindow() : this(AppSettings.Load(), ToolLocator.Check()) { }

    public MainWindow(AppSettings settings, IReadOnlyList<ToolStatus> tools)
    {
        InitializeComponent();
        _settings = settings;
        _editingProvider = settings.ActiveProvider;
        _playerTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _playerTimer.Tick += PlayerTimer_Tick;

        LoadSettingsIntoUi();
        PopulateDoctor(tools);
        RefreshHistory();
    }

    // ==================== Window Chrome & Drag-Drop ====================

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

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            SourceInput.Text = files[0];
            NavStudio.IsChecked = true;
        }
    }

    private void BrowseFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Choose a video or stream recording",
            Filter = "Video Files|*.mp4;*.mkv;*.mov;*.webm;*.avi|All Files|*.*"
        };
        if (dlg.ShowDialog() == true) SourceInput.Text = dlg.FileName;
    }

    private void ActiveBrainCard_Click(object sender, RoutedEventArgs e) => NavSettings.IsChecked = true;

    // ==================== Navigation with Smooth Transitions ====================

    private void Nav_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        ViewStudio.Visibility = NavStudio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ViewReview.Visibility = NavReview.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ViewHistory.Visibility = NavHistory.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ViewSettings.Visibility = NavSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        if (NavHistory.IsChecked == true) RefreshHistory();
        if (NavReview.IsChecked != true) StopPlayer();

        ContentHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0.2, 1.0, TimeSpan.FromMilliseconds(200)));
        ContentSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
    }

    // ==================== Pipeline Execution ====================

    private async void RunPipeline_Click(object sender, RoutedEventArgs e)
    {
        var source = SourceInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(source))
        {
            MessageBox.Show("Drop a video file or paste a YouTube/Twitch link first.", "PeakCut", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        ResetStageCards();
        RunButton.IsEnabled = false;
        CancelButton.Visibility = Visibility.Visible;
        HeaderStatus.Text = "Running pipeline…";
        RunEtaText.Text = $"Using {_settings.ActiveSummary()}…";
        _cts = new CancellationTokenSource();

        int maxClips = int.TryParse((MaxClipsCombo.SelectedItem as ComboBoxItem)?.Content?.ToString(), out var mc) ? mc : 4;
        var layout = ParseCombo<LayoutMode>(LayoutCombo, LayoutMode.Auto);
        var platform = ParseCombo<TargetPlatform>(PlatformCombo, TargetPlatform.TikTok);
        var style = ParseCombo<ContentStyle>(StyleCombo, ContentStyle.GamingStream);
        var captionTheme = ParseCombo<CaptionTheme>(CaptionThemeCombo, CaptionTheme.ViralYellow);
        double.TryParse(MinutesInput.Text.Trim(), out var mins);

        var opts = new JobOptions
        {
            Source = source,
            MaxClips = maxClips,
            Layout = layout,
            Platform = platform,
            Style = style,
            CaptionTheme = captionTheme,
            AnalyseFirstMinutes = Math.Max(0, mins),
            HookBanner = HookBannerCheck.IsChecked == true
        };

        var progress = new Progress<PipelineEvent>(OnPipelineEvent);
        try
        {
            var manifest = await _pipeline.RunAsync(opts, _settings, progress, _cts.Token);
            TotalElapsedText.Text = $"TOTAL {manifest.TotalSeconds:0.0}s";
            OverallProgress.Value = 100;
            HeaderStatus.Text = $"Done · {manifest.Clips.Count} clip(s)";
            RunEtaText.Text = $"Finished in {manifest.TotalSeconds:0.0}s";

            LoadJobIntoReview(manifest);
            RefreshHistory();
            NavReview.IsChecked = true;
        }
        catch (OperationCanceledException)
        {
            HeaderStatus.Text = "Cancelled";
            RunEtaText.Text = "Run cancelled.";
        }
        catch (Exception ex)
        {
            HeaderStatus.Text = "Error";
            RunEtaText.Text = ex.Message;
            MessageBox.Show(ex.Message, "PeakCut Pipeline Error", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            RunButton.IsEnabled = true;
            CancelButton.Visibility = Visibility.Collapsed;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private void CancelPipeline_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    private void OnPipelineEvent(PipelineEvent ev)
    {
        var (card, label) = ev.Stage switch
        {
            Stage.Fetch => (StageCardFetch, StageFetchMsg),
            Stage.Transcribe => (StageCardTranscribe, StageTranscribeMsg),
            Stage.Heat => (StageCardHeat, StageHeatMsg),
            Stage.Pick => (StageCardPick, StagePickMsg),
            Stage.Layouts => (StageCardLayouts, StageLayoutsMsg),
            Stage.Render => (StageCardRender, StageRenderMsg),
            _ => (StageCardFetch, StageFetchMsg)
        };

        label.Text = ev.State == StageState.Done ? $"✓ {ev.Message} ({ev.ElapsedSeconds:0.0}s)" : ev.Message;
        label.Foreground = ev.State == StageState.Done
            ? (Brush)FindResource("GreenBrush")
            : (Brush)FindResource("TextBrush");
        card.BorderBrush = ev.State == StageState.Done
            ? (Brush)FindResource("GreenBrush")
            : (Brush)FindResource("AccentBrush");

        int idx = (int)ev.Stage;
        double p = ev.Progress < 0 ? 0.5 : Math.Clamp(ev.Progress, 0, 1);
        OverallProgress.Value = ((idx + p) / 6.0) * 100.0;
        HeaderStatus.Text = $"{ev.Stage}: {ev.Message}";

        if (ev.Stage == Stage.Heat && ev.Payload is HeatMap hm)
        {
            _lastHeat = hm;
            DrawHeatGraph(hm);
        }
    }

    private void ResetStageCards()
    {
        var border = (Brush)FindResource("BorderBrush");
        var muted = (Brush)FindResource("MutedBrush");
        foreach (var (c, t) in new[]
                 {
                     (StageCardFetch, StageFetchMsg), (StageCardTranscribe, StageTranscribeMsg),
                     (StageCardHeat, StageHeatMsg), (StageCardPick, StagePickMsg),
                     (StageCardLayouts, StageLayoutsMsg), (StageCardRender, StageRenderMsg)
                 })
        {
            c.BorderBrush = border;
            t.Text = "Waiting";
            t.Foreground = muted;
        }
        OverallProgress.Value = 0;
        TotalElapsedText.Text = "";
    }

    // ==================== Live Hype Heat Graph ====================

    private void HeatCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_lastHeat != null) DrawHeatGraph(_lastHeat);
    }

    private void DrawHeatGraph(HeatMap hm)
    {
        HeatCanvas.Children.Clear();
        if (hm.Points.Count == 0 || HeatCanvas.ActualWidth < 20) return;

        double w = HeatCanvas.ActualWidth;
        double h = HeatCanvas.ActualHeight;
        double max = Math.Max(1.0, hm.MaxHeat);
        var peakSet = hm.Peaks.Select(p => p.Second).ToHashSet();

        int bars = Math.Min(140, hm.Points.Count);
        double barW = w / bars;
        var accent = (Brush)FindResource("AccentBrush");
        var dim = new SolidColorBrush(Color.FromRgb(56, 68, 94));

        for (int i = 0; i < bars; i++)
        {
            int a = (int)((long)i * hm.Points.Count / bars);
            int b = Math.Max(a + 1, (int)((long)(i + 1) * hm.Points.Count / bars));
            double val = 0;
            bool isPeak = false;
            for (int k = a; k < b && k < hm.Points.Count; k++)
            {
                if (hm.Points[k].Heat > val) val = hm.Points[k].Heat;
                if (peakSet.Contains(k)) isPeak = true;
            }

            double bh = Math.Max(3, (val / max) * (h - 24));
            var rect = new Rectangle
            {
                Width = Math.Max(2, barW - 2),
                Height = bh,
                RadiusX = 2,
                RadiusY = 2,
                Fill = isPeak ? accent : dim
            };
            Canvas.SetLeft(rect, i * barW + 1);
            Canvas.SetTop(rect, h - bh);
            HeatCanvas.Children.Add(rect);

            if (isPeak && val >= max * 0.78)
            {
                var lbl = new TextBlock
                {
                    Text = $"{val:0.00}x",
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 10,
                    FontWeight = FontWeights.Bold,
                    Foreground = accent
                };
                Canvas.SetLeft(lbl, Math.Clamp(i * barW - 10, 2, w - 38));
                Canvas.SetTop(lbl, Math.Max(2, h - bh - 16));
                HeatCanvas.Children.Add(lbl);
            }
        }

        HeatSummaryText.Text = $"{hm.Peaks.Count} peak(s) · max {hm.MaxHeat:0.00}x average";
    }

    // ==================== Clip Review & Locked-Until-Watched ====================

    private void LoadJobIntoReview(JobManifest job)
    {
        _currentJob = job;
        ReviewJobTitle.Text = $"{job.Title} · {job.Clips.Count} clip(s) · {job.Platform}";
        ClipsList.ItemsSource = job.Clips.Select(c => new ClipVm(c)).ToList();
        if (ClipsList.Items.Count > 0) ClipsList.SelectedIndex = 0;
    }

    private void ClipsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        StopPlayer();
        if (ClipsList.SelectedItem is not ClipVm vm) return;

        InspectorHook.Text = $"Hook: {vm.Clip.Hook}";
        InspectorCaption.Text = string.IsNullOrWhiteSpace(vm.Clip.Hashtags)
            ? vm.Clip.Caption
            : $"{vm.Clip.Caption}\n\n{vm.Clip.Hashtags}";
        UpdateApproveButton(vm.Clip);

        if (File.Exists(vm.Clip.VideoPath))
        {
            ClipPlayer.Source = new Uri(vm.Clip.VideoPath);
            ClipPlayer.Position = TimeSpan.Zero;
            ClipPlayer.Play();
            _isPlaying = true;
            PlayPauseBtn.Content = "⏸ Pause";
            _playerTimer.Start();
        }
    }

    private void ClipPlayer_MediaOpened(object sender, RoutedEventArgs e) => WatchProgress.Value = 0;

    private void ClipPlayer_MediaEnded(object sender, RoutedEventArgs e)
    {
        if (ClipsList.SelectedItem is ClipVm vm)
        {
            vm.Clip.WatchedFraction = 1.0;
            UpdateApproveButton(vm.Clip);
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
        WatchProgress.Value = frac * 100;
        WatchTimeText.Text = $"{(int)pos / 60}:{(int)pos % 60:00}";

        if (ClipsList.SelectedItem is ClipVm vm && frac > vm.Clip.WatchedFraction)
        {
            vm.Clip.WatchedFraction = frac;
            if (frac >= 0.6) UpdateApproveButton(vm.Clip);
        }
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (_isPlaying) { ClipPlayer.Pause(); _isPlaying = false; PlayPauseBtn.Content = "▶ Play"; }
        else { ClipPlayer.Play(); _isPlaying = true; PlayPauseBtn.Content = "⏸ Pause"; }
    }

    private void StopPlayer()
    {
        _playerTimer.Stop();
        ClipPlayer.Stop();
        _isPlaying = false;
        PlayPauseBtn.Content = "▶ Play";
    }

    private void UpdateApproveButton(ClipResult clip)
    {
        if (clip.Status == ClipStatus.Approved)
        {
            ApproveBtn.IsEnabled = true;
            ApproveBtn.Content = "✓ Approved & Exported";
        }
        else if (clip.WatchedFraction >= 0.6)
        {
            ApproveBtn.IsEnabled = true;
            ApproveBtn.Content = "✓ Approve & Export to Ready Folder";
        }
        else
        {
            ApproveBtn.IsEnabled = false;
            ApproveBtn.Content = "🔒 Watch Clip to Unlock Approve";
        }
    }

    private void ApproveClip_Click(object sender, RoutedEventArgs e)
    {
        if (_currentJob == null || ClipsList.SelectedItem is not ClipVm vm) return;
        var dest = ClipPipeline.ApproveClip(_currentJob, vm.Clip);
        UpdateApproveButton(vm.Clip);
        ClipsList.Items.Refresh();
        HeaderStatus.Text = $"Exported: {System.IO.Path.GetFileName(dest)}";
    }

    private void RejectClip_Click(object sender, RoutedEventArgs e)
    {
        if (_currentJob == null || ClipsList.SelectedItem is not ClipVm vm) return;
        ClipPipeline.RejectClip(_currentJob, vm.Clip);
        ClipsList.Items.Refresh();
    }

    private void CopyCaption_Click(object sender, RoutedEventArgs e)
    {
        if (ClipsList.SelectedItem is not ClipVm vm) return;
        var pack = $"{vm.Clip.Title}\n\n{vm.Clip.Caption}\n\n{vm.Clip.Hashtags}".Trim();
        Clipboard.SetText(pack);
        HeaderStatus.Text = "Copied Title + Caption + Hashtags!";
    }

    private void OpenReviewHtml_Click(object sender, RoutedEventArgs e)
    {
        if (_currentJob?.ReviewSheetPath is { } p && File.Exists(p))
            Process.Start(new ProcessStartInfo(p) { UseShellExecute = true });
    }

    private void OpenJobFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_currentJob?.ReviewSheetPath is { } p && File.Exists(p))
            Process.Start(new ProcessStartInfo("explorer.exe", System.IO.Path.GetDirectoryName(p)!) { UseShellExecute = true });
    }

    // ==================== Multi-Provider BYOK AI Hub ====================

    private void LoadSettingsIntoUi()
    {
        SelectCombo(WhisperModelCombo, _settings.WhisperModel.ToString());
        SelectCombo(PlatformCombo, _settings.DefaultPlatform.ToString());
        SelectCombo(StyleCombo, _settings.DefaultStyle.ToString());
        SelectCombo(CaptionThemeCombo, _settings.DefaultCaptionTheme.ToString());
        UseGpuCheck.IsChecked = _settings.UseGpu;
        HookBannerCheck.IsChecked = _settings.HookBanner;
        CustomInstructionsBox.Text = _settings.CustomViralInstructions;

        RefreshProviderList();
        LoadProviderEditor(_editingProvider);
        UpdateActiveBrainBadge();
    }

    private void RefreshProviderList()
    {
        _suppressProviderEvent = true;
        var green = (Brush)FindResource("GreenBrush");
        var muted = (Brush)FindResource("MutedBrush");
        var items = Enum.GetValues<AiProvider>().Select(p =>
        {
            var meta = AppSettings.Catalog[p];
            bool ready = _settings.HasUsableProvider(p);
            return new ProviderListItem(
                p, meta.DisplayName, meta.Tagline,
                ready ? green : muted,
                p == _settings.ActiveProvider ? "ACTIVE" : "");
        }).ToList();

        ProviderList.ItemsSource = items;
        ProviderList.SelectedItem = items.FirstOrDefault(x => x.Provider == _editingProvider);
        _suppressProviderEvent = false;
    }

    private void ProviderList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressProviderEvent || ProviderList.SelectedItem is not ProviderListItem item) return;
        CommitProviderEditorToSettings();
        _editingProvider = item.Provider;
        LoadProviderEditor(_editingProvider);
    }

    private void LoadProviderEditor(AiProvider p)
    {
        var meta = AppSettings.Catalog[p];
        var cfg = _settings.GetProviderConfig(p);

        SelProviderTitle.Text = meta.DisplayName;
        SelProviderSub.Text = meta.Tagline;
        UseProviderBtn.Content = p == _settings.ActiveProvider ? "✓ Active AI Brain" : "Set as Active AI";
        UseProviderBtn.IsEnabled = p != _settings.ActiveProvider;

        ApiKeyLabel.Text = string.IsNullOrEmpty(meta.EnvVar)
            ? "API Key (optional)"
            : $"API Key (or set {meta.EnvVar} env var)";
        ProviderApiKeyBox.Text = cfg.ApiKey;
        ProviderApiKeyBox.IsEnabled = p != AiProvider.Offline;
        GetKeyBtn.Visibility = string.IsNullOrEmpty(meta.KeyUrl) ? Visibility.Collapsed : Visibility.Visible;

        ProviderBaseUrlBox.Text = cfg.BaseUrl;
        ProviderBaseUrlBox.IsEnabled = p != AiProvider.Offline;

        // Combine cached live models + curated presets
        var models = cfg.CachedModels.Concat(meta.PresetModels).Distinct().ToList();
        if (!string.IsNullOrWhiteSpace(cfg.Model) && !models.Contains(cfg.Model)) models.Insert(0, cfg.Model);
        ProviderModelCombo.ItemsSource = models;
        ProviderModelCombo.Text = cfg.Model;
        ProviderModelCombo.IsEnabled = p != AiProvider.Offline;
        FetchModelsBtn.IsEnabled = p != AiProvider.Offline;
        ApiTestStatus.Text = "";
    }

    private void CommitProviderEditorToSettings()
    {
        var cfg = _settings.GetProviderConfig(_editingProvider);
        cfg.ApiKey = ProviderApiKeyBox.Text.Trim();
        cfg.Model = string.IsNullOrWhiteSpace(ProviderModelCombo.Text)
            ? AppSettings.Catalog[_editingProvider].DefaultModel
            : ProviderModelCombo.Text.Trim();
        cfg.BaseUrl = ProviderBaseUrlBox.Text.Trim();
    }

    private void SetActiveProvider_Click(object sender, RoutedEventArgs e)
    {
        CommitProviderEditorToSettings();
        _settings.ActiveProvider = _editingProvider;
        SaveAllSettings();
        RefreshProviderList();
        LoadProviderEditor(_editingProvider);
        UpdateActiveBrainBadge();
        HeaderStatus.Text = $"Active AI: {_settings.ActiveSummary()}";
    }

    private void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        CommitProviderEditorToSettings();
        SaveAllSettings();
        RefreshProviderList();
        UpdateActiveBrainBadge();
        HeaderStatus.Text = "Settings saved";
    }

    private void SaveAllSettings()
    {
        if (Enum.TryParse<GgmlType>((WhisperModelCombo.SelectedItem as ComboBoxItem)?.Content?.ToString(), out var wm))
            _settings.WhisperModel = wm;
        _settings.UseGpu = UseGpuCheck.IsChecked == true;
        _settings.CustomViralInstructions = CustomInstructionsBox.Text.Trim();
        _settings.DefaultPlatform = ParseCombo<TargetPlatform>(PlatformCombo, TargetPlatform.TikTok);
        _settings.DefaultStyle = ParseCombo<ContentStyle>(StyleCombo, ContentStyle.GamingStream);
        _settings.DefaultCaptionTheme = ParseCombo<CaptionTheme>(CaptionThemeCombo, CaptionTheme.ViralYellow);
        _settings.Save();
        PopulateDoctor(ToolLocator.Check());
    }

    private void OpenProviderKeyUrl_Click(object sender, RoutedEventArgs e)
    {
        var url = AppSettings.Catalog[_editingProvider].KeyUrl;
        if (!string.IsNullOrWhiteSpace(url))
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    private async void FetchModels_Click(object sender, RoutedEventArgs e)
    {
        CommitProviderEditorToSettings();
        FetchModelsBtn.IsEnabled = false;
        ApiTestStatus.Foreground = (Brush)FindResource("MutedBrush");
        ApiTestStatus.Text = "Fetching live models…";
        try
        {
            var key = _settings.ResolveApiKey(_editingProvider);
            var cfg = _settings.GetProviderConfig(_editingProvider);
            var list = await AiProviderClient.FetchModelsAsync(_editingProvider, key, cfg.BaseUrl);
            cfg.CachedModels = list;
            _settings.Save();
            ProviderModelCombo.ItemsSource = list;
            if (!list.Contains(ProviderModelCombo.Text) && list.Count > 0) ProviderModelCombo.Text = list[0];
            ApiTestStatus.Foreground = (Brush)FindResource("GreenBrush");
            ApiTestStatus.Text = $"✓ Loaded {list.Count} model(s) for your key";
        }
        catch (Exception ex)
        {
            ApiTestStatus.Foreground = (Brush)FindResource("RedBrush");
            ApiTestStatus.Text = $"✕ {ex.Message}";
        }
        finally
        {
            FetchModelsBtn.IsEnabled = _editingProvider != AiProvider.Offline;
        }
    }

    private async void TestApiKey_Click(object sender, RoutedEventArgs e)
    {
        CommitProviderEditorToSettings();
        TestKeyBtn.IsEnabled = false;
        ApiTestStatus.Foreground = (Brush)FindResource("MutedBrush");
        ApiTestStatus.Text = "Testing connection…";
        var key = _settings.ResolveApiKey(_editingProvider);
        var cfg = _settings.GetProviderConfig(_editingProvider);
        var (ok, msg) = await AiProviderClient.TestConnectionAsync(_editingProvider, key, cfg.Model, cfg.BaseUrl);
        ApiTestStatus.Foreground = (Brush)FindResource(ok ? "GreenBrush" : "RedBrush");
        ApiTestStatus.Text = ok ? $"✓ {msg}" : $"✕ {msg}";
        TestKeyBtn.IsEnabled = true;
    }

    private void UpdateActiveBrainBadge()
    {
        var meta = AppSettings.Catalog[_settings.ActiveProvider];
        var cfg = _settings.GetProviderConfig(_settings.ActiveProvider);
        ActiveBrainTitle.Text = meta.DisplayName;
        ActiveBrainModel.Text = _settings.ActiveProvider == AiProvider.Offline ? "Local loudness + speed" : cfg.Model;
    }

    // ==================== History & Doctor ====================

    private void RefreshHistory()
    {
        var jobs = ClipPipeline.LoadRecentJobs(_settings);
        HistoryList.ItemsSource = jobs.Select(j => new HistoryVm(j)).ToList();
    }

    private void HistoryList_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (HistoryList.SelectedItem is HistoryVm vm)
        {
            LoadJobIntoReview(vm.Job);
            NavReview.IsChecked = true;
        }
    }

    private void PopulateDoctor(IReadOnlyList<ToolStatus> tools)
    {
        var green = (Brush)FindResource("GreenBrush");
        var amber = (Brush)FindResource("AmberBrush");
        DoctorList.ItemsSource = tools.Select(t => new
        {
            Badge = t.Found ? "[OK]" : "[!!]",
            BadgeColor = t.Found ? green : amber,
            t.Name,
            Info = t.Found ? t.Path : t.Detail
        }).ToList();
    }

    private static T ParseCombo<T>(ComboBox cb, T fallback) where T : struct, Enum =>
        Enum.TryParse<T>((cb.SelectedItem as ComboBoxItem)?.Content?.ToString(), true, out var v) ? v : fallback;

    private static void SelectCombo(ComboBox cb, string value)
    {
        foreach (ComboBoxItem item in cb.Items)
            if (string.Equals(item.Content?.ToString(), value, StringComparison.OrdinalIgnoreCase))
            { cb.SelectedItem = item; return; }
    }

    private sealed record ProviderListItem(AiProvider Provider, string DisplayName, string Tagline, Brush DotColor, string ActiveBadge);

    private sealed class ClipVm(ClipResult clip)
    {
        public ClipResult Clip { get; } = clip;
        public string ThumbnailPath => Clip.ThumbnailPath;
        public string Title => Clip.Title;
        public string Why => Clip.Why;
        public string IndexLabel => $"#{Clip.Index:00}";
        public string MetaLabel => $"{Clip.Duration:0}s · {Clip.Layout}";
        public string ScoreLabel => $"{Clip.Score:0.0}";
        public string StatusLabel => Clip.Status switch
        {
            ClipStatus.Approved => "✓ Approved",
            ClipStatus.Rejected => "✕ Rejected",
            _ => Clip.WatchedFraction >= 0.6 ? "Unlocked" : "🔒 Locked"
        };
    }

    private sealed class HistoryVm(JobManifest job)
    {
        public JobManifest Job { get; } = job;
        public string Title => Job.Title;
        public string Summary => $"{Job.Clips.Count} clip(s) · {Job.Platform} · {Job.TotalSeconds:0.0}s · {Job.AiProvider} · {Job.CreatedUtc.ToLocalTime():g}";
    }
}
