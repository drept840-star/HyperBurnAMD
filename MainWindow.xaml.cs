using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.Win32;

namespace HyperBurnAMD;

public partial class MainWindow : Window
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private readonly BurnEngine _engine = new();
    private readonly AutoSubSyncService _autoSync = new();
    private readonly VideoPreviewPlayer _previewPlayer;
    private readonly DispatcherTimer _seekDebounceTimer;
    private readonly ObservableCollection<WorkerViewModel> _workerRows = new();
    private readonly Random _rng = new();

    private GpuHardwareInfo _hwInfo = new();
    private AutoSubSyncInfo _autoSyncInfo = new();
    private MediaInfo? _currentMedia;
    private string _videoPath = "";
    private string _externalSubPath = "";
    private string _qualityPreset = "speed";
    private double _previewTimestampSec;
    private double _pendingSeekSec;
    private SubtitleDocument? _previewSubDoc;
    private CancellationTokenSource? _activeCts;
    private CancellationTokenSource? _subLoadCts;
    private int? _activeBitmapTrackIdx;
    private bool _isLoadingPreviewSub;
    private string _previewSubError = "";
    private bool _isUpdatingTimelineUi;
    private bool _isDraggingTimeline;
    private bool _isHoveringPreview;
    private bool _hasUserSeeked;
    private bool _suppressSubReload;
    private bool _suppressSyncSourceReset;
    private bool _hasSyncOrigin;
    private bool _syncOriginWasExternal;
    private string _syncOriginExternalPath = "";
    private int _syncOriginEmbeddedTrackIndex = -1;
    private int _syncOriginOffsetMs;
    private bool _isBusy;
    private bool _isReady;

    private static string PreviewSubCacheDir => Path.Combine(Path.GetTempPath(), "HyperBurnAMD", "preview_subs");

    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ApplyDarkTitleBar();

        _previewPlayer = new VideoPreviewPlayer(Dispatcher);
        _previewPlayer.FirstFrameReady += PreviewPlayer_FirstFrameReady;
        _previewPlayer.PositionChanged += PreviewPlayer_PositionChanged;
        _previewPlayer.PlayStateChanged += PreviewPlayer_PlayStateChanged;
        _previewPlayer.ErrorOccurred += PreviewPlayer_ErrorOccurred;

        _seekDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(65) };
        _seekDebounceTimer.Tick += SeekDebounceTimer_Tick;

        WorkersItemsControl.ItemsSource = _workerRows;
        TempDirText.Text = Path.Combine(Path.GetTempPath(), "HyperBurnAMD");

        SubSourceCombo.ItemsSource = new List<SubtitleSourceOption>
        {
            new() { IsExternal = true, DisplayName = "External Subtitle File (.srt / .ass / .vtt)" }
        };
        SubSourceCombo.SelectedIndex = 0;

        WorkersSlider.Value = Math.Clamp(Environment.ProcessorCount >= 12 ? 6 : 4, 2, 8);

        _isReady = true;
        RebuildWorkerSlots((int)WorkersSlider.Value);
        UpdatePreviewStageLayout();
        UpdateLivePreview();
        UpdateDockSummary();
        UpdateAutoSyncUi();
        _ = InitializeHardwareAsync();
        _ = InitializeAutoSubSyncAsync();
    }

    private void ApplyDarkTitleBar()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int dark = 1;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        }
        catch { }
    }

    private void NavTab_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        bool onSubs = NavSubtitles.IsChecked == true;
        ViewMedia.Visibility = NavMedia.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ViewSubtitles.Visibility = onSubs ? Visibility.Visible : Visibility.Collapsed;
        ViewEngine.Visibility = NavEngine.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ViewMonitor.Visibility = NavMonitor.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        if (!onSubs)
        {
            _previewPlayer.Pause();
        }
        else
        {
            UpdatePreviewStageLayout();
            UpdateLivePreview();
        }
    }

    private async Task InitializeHardwareAsync()
    {
        AppendLog("Probing AMD GPU & FFmpeg AMF encoders...");
        _hwInfo = await _engine.DetectHardwareAsync();

        GpuBadgeText.Text = _hwInfo.IsAmdDetected
            ? $"{_hwInfo.GpuName} · AMF"
            : _hwInfo.GpuName;

        GpuBadgeDot.Fill = _hwInfo.IsAmdDetected
            ? new SolidColorBrush(Color.FromRgb(16, 185, 129))
            : new SolidColorBrush(Color.FromRgb(245, 158, 11));

        if (_hwInfo.HasFfmpeg)
        {
            FfmpegStatusText.Text = "✓ FFmpeg Ready";
            FfmpegStatusBtn.IsEnabled = false;
            AppendLog($"Hardware ready: {_hwInfo.GpuName} | H.264 AMF={_hwInfo.HasH264Amf}, HEVC AMF={_hwInfo.HasHevcAmf}, AV1 AMF={_hwInfo.HasAv1Amf}");

            if (!_hwInfo.HasH264Amf)
                EncoderCombo.SelectedIndex = 3;
        }
        else
        {
            FfmpegStatusText.Text = "⬇ Install FFmpeg";
            FfmpegStatusBtn.IsEnabled = true;
            AppendLog("FFmpeg not found. Click '⬇ Install FFmpeg' in the top bar.");
        }

        UpdateDockSummary();
    }

    private async void FfmpegStatusBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        SetBusy(true);
        NavMonitor.IsChecked = true;
        FfmpegStatusBtn.IsEnabled = false;
        _activeCts = new CancellationTokenSource();

        try
        {
            var prog = new Progress<(double pct, string status)>(p =>
            {
                MainProgressBar.Value = p.pct;
                PercentText.Text = $"{p.pct:0.0}%";
                StageText.Text = p.status;
                TaskbarProgress.ProgressState = TaskbarItemProgressState.Normal;
                TaskbarProgress.ProgressValue = p.pct / 100.0;
            });

            await _engine.DownloadFfmpegAsync(prog, _activeCts.Token);
            AppendLog("FFmpeg downloaded and configured in .\\bin\\!");
            await InitializeHardwareAsync();
            StageText.Text = "FFmpeg installed — Ready to burn!";
        }
        catch (Exception ex)
        {
            AppendLog($"FFmpeg download error: {ex.Message}");
            MessageBox.Show($"Could not download FFmpeg:\n{ex.Message}", "Download Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
            FfmpegStatusBtn.IsEnabled = true;
        }
        finally
        {
            TaskbarProgress.ProgressState = TaskbarItemProgressState.None;
            SetBusy(false);
        }
    }

    // ==================== DRAG & DROP / FILE LOADING ====================

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (_isBusy || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;

        string[] videoExts = { ".mkv", ".mp4", ".mov", ".avi", ".webm", ".ts", ".m2ts", ".flv", ".wmv" };
        string[] subExts = { ".srt", ".ass", ".ssa", ".vtt" };

        // Load videos first so a dropped subtitle cleanly overrides any auto-matched sidecar
        foreach (string file in files.Where(f => videoExts.Contains(Path.GetExtension(f).ToLowerInvariant())))
            await LoadVideoFileAsync(file);
        foreach (string file in files.Where(f => subExts.Contains(Path.GetExtension(f).ToLowerInvariant())))
            LoadExternalSubtitle(file);
    }

    private async void DropZone_Click(object sender, MouseButtonEventArgs e) => await BrowseVideoAsync();
    private async void BrowseVideo_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        await BrowseVideoAsync();
    }

    private async Task BrowseVideoAsync()
    {
        if (_isBusy) return;
        var dlg = new OpenFileDialog
        {
            Title = "Select Movie / Video File",
            Filter = "Video Files|*.mkv;*.mp4;*.mov;*.avi;*.webm;*.ts;*.m2ts|All Files|*.*"
        };
        if (dlg.ShowDialog() == true)
            await LoadVideoFileAsync(dlg.FileName);
    }

    private async Task LoadVideoFileAsync(string path)
    {
        _previewPlayer.Clear();
        _subLoadCts?.Cancel();
        _seekDebounceTimer.Stop();

        bool switchingVideo = _currentMedia != null && !string.Equals(_videoPath, path, StringComparison.OrdinalIgnoreCase);
        if (switchingVideo)
        {
            _externalSubPath = "";
            SubPathText.Text = "No external subtitle selected...";
            _previewSubDoc = null;
            _previewSubError = "";
            _hasUserSeeked = false;
            ResetSyncOrigin();
        }

        _videoPath = path;
        HeroMovieTitle.Text = Path.GetFileName(path);
        MediaInfoText.Text = "Probing video streams & extracting preview frame...";
        OpenFolderBtn.Visibility = Visibility.Collapsed;
        PreviewFrameImage.Source = null;
        HeroThumbImage.Source = null;
        HeroThumbPlaceholder.Visibility = Visibility.Visible;
        PreviewEmptyPlaceholder.Visibility = Visibility.Visible;

        AutoSuggestOutputPath();

        // Auto-match subtitle in same folder if user hasn't dropped a custom one beforehand
        if (string.IsNullOrEmpty(_externalSubPath))
        {
            string baseNoExt = Path.Combine(Path.GetDirectoryName(path) ?? "", Path.GetFileNameWithoutExtension(path));
            foreach (string ext in new[] { ".srt", ".ass", ".vtt", ".ssa" })
            {
                if (File.Exists(baseNoExt + ext))
                {
                    _externalSubPath = baseNoExt + ext;
                    SubPathText.Text = _externalSubPath;
                    AppendLog($"Auto-matched subtitle: {Path.GetFileName(_externalSubPath)}");
                    break;
                }
            }
        }

        if (!_hwInfo.HasFfmpeg)
        {
            MediaInfoText.Text = "Video loaded — Click '⬇ Install FFmpeg' in the top bar first.";
            UpdatePreviewControlsEnabled();
            UpdateLivePreview();
            UpdateDockSummary();
            return;
        }

        try
        {
            _currentMedia = await _engine.ProbeMediaAsync(path, CancellationToken.None);
            string durStr = TimeSpan.FromSeconds(_currentMedia.DurationSec).ToString(@"hh\:mm\:ss");
            string audioDesc = _currentMedia.AudioCodecs.Count > 0
                ? string.Join(" / ", _currentMedia.AudioCodecs.Distinct().Take(2)).ToUpperInvariant()
                : "No Audio";

            MediaInfoText.Text = $"{_currentMedia.Width}×{_currentMedia.Height}  ·  {_currentMedia.Fps:0.##} FPS  ·  {durStr}  ·  {_currentMedia.VideoCodec.ToUpperInvariant()}  ·  Audio: {audioDesc}";

            var options = new List<SubtitleSourceOption>
            {
                new() { IsExternal = true, DisplayName = "External Subtitle File (.srt / .ass / .vtt)" }
            };
            foreach (var tr in _currentMedia.SubtitleTracks)
                options.Add(new SubtitleSourceOption { IsExternal = false, EmbeddedTrack = tr, DisplayName = tr.DisplayName });

            _suppressSubReload = true;
            try
            {
                SubSourceCombo.ItemsSource = options;
                SubSourceCombo.SelectedIndex = string.IsNullOrEmpty(_externalSubPath) && _currentMedia.SubtitleTracks.Count > 0 ? 1 : 0;
                bool isExt = SubSourceCombo.SelectedItem is not SubtitleSourceOption opt || opt.IsExternal;
                ExternalSubRow.Visibility = isExt ? Visibility.Visible : Visibility.Collapsed;
            }
            finally
            {
                _suppressSubReload = false;
            }

            _isUpdatingTimelineUi = true;
            PreviewTimelineSlider.Minimum = 0;
            PreviewTimelineSlider.Maximum = Math.Max(0.1, _currentMedia.DurationSec);
            PreviewTimelineSlider.Value = 0;
            _isUpdatingTimelineUi = false;
            PreviewTimeTotalText.Text = FormatTimestamp(_currentMedia.DurationSec);
            PreviewTimeCurrentText.Text = "00:00:00";

            int? bitmapTrackIdx = GetSelectedBitmapTrackIndex();
            _activeBitmapTrackIdx = bitmapTrackIdx;
            _previewPlayer.Configure(
                _hwInfo.FfmpegPath, path,
                _currentMedia.Width, _currentMedia.Height, _currentMedia.Fps, _currentMedia.DurationSec,
                _currentMedia.DisplayAspectRatio, bitmapTrackIdx, hasAudio: _currentMedia.AudioCodecs.Count > 0);

            UpdatePreviewStageLayout();
            UpdatePreviewControlsEnabled();

            AppendLog($"Loaded: {Path.GetFileName(path)} ({MediaInfoText.Text})");
            UpdateDockSummary();
            UpdateAutoSyncUi();

            // Load real subtitle cues and land on a scene with dialogue (or ~18% in)
            _previewTimestampSec = Math.Clamp(_currentMedia.DurationSec * 0.18, 0, Math.Max(0, _currentMedia.DurationSec - 1));
            await ReloadPreviewSubtitleAsync(autoJumpToCue: true);
        }
        catch (Exception ex)
        {
            _currentMedia = null;
            MediaInfoText.Text = "Failed to probe video file.";
            AppendLog($"Probe error: {ex.Message}");
            UpdatePreviewControlsEnabled();
            UpdateLivePreview();
        }
    }

    private SubtitleTrackInfo? GetSelectedEmbeddedTrack() =>
        SubSourceCombo.SelectedItem is SubtitleSourceOption { IsExternal: false, EmbeddedTrack: not null } opt
            ? opt.EmbeddedTrack
            : null;

    private int? GetSelectedBitmapTrackIndex()
    {
        var tr = GetSelectedEmbeddedTrack();
        return tr is { IsBitmap: true } ? tr.TrackIndex : null;
    }

    private bool HasSubtitleSourceConfigured()
    {
        if (GetSelectedEmbeddedTrack() != null) return true;
        return !string.IsNullOrWhiteSpace(_externalSubPath) && File.Exists(_externalSubPath);
    }

    private void PreviewPlayer_FirstFrameReady(WriteableBitmap bmp)
    {
        PreviewFrameImage.Source = bmp;
        PreviewEmptyPlaceholder.Visibility = Visibility.Collapsed;
        HeroThumbImage.Source = bmp;
        HeroThumbPlaceholder.Visibility = Visibility.Collapsed;
        UpdatePreviewStageLayout();
        UpdatePlayBadgeVisibility();
    }

    private void PreviewPlayer_PositionChanged(double sec)
    {
        _previewTimestampSec = sec;
        if (!_isDraggingTimeline)
        {
            _isUpdatingTimelineUi = true;
            PreviewTimelineSlider.Value = Math.Clamp(sec, PreviewTimelineSlider.Minimum, PreviewTimelineSlider.Maximum);
            _isUpdatingTimelineUi = false;
        }
        PreviewTimeCurrentText.Text = FormatTimestamp(sec);
        UpdateLivePreview();
    }

    private void PreviewPlayer_PlayStateChanged(bool isPlaying)
    {
        PreviewPlayBtn.Content = isPlaying ? "⏸  Pause" : "▶  Play";
        PreviewPlayBadgeIcon.Text = isPlaying ? "⏸" : "▶";
        PreviewPlayBadgeIcon.Margin = isPlaying ? new Thickness(0) : new Thickness(3, 0, 0, 0);
        UpdatePlayBadgeVisibility();
    }

    private void PreviewPlayer_ErrorOccurred(string message)
    {
        PreviewFrameTimeText.Text = $"Preview error: {message}";
        AppendLog($"Preview error: {message}");
    }

    private void PreviewViewport_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_isReady) return;
        UpdatePreviewStageLayout();
        UpdateLivePreview();
    }

    private void PreviewViewport_MouseEnter(object sender, MouseEventArgs e)
    {
        _isHoveringPreview = true;
        UpdatePlayBadgeVisibility();
    }

    private void PreviewViewport_MouseLeave(object sender, MouseEventArgs e)
    {
        _isHoveringPreview = false;
        UpdatePlayBadgeVisibility();
    }

    private void UpdatePlayBadgeVisibility()
    {
        bool show = _isHoveringPreview && _currentMedia != null && _previewPlayer.HasMedia;
        PreviewPlayBadge.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdatePreviewStageLayout()
    {
        double availW = PreviewViewport.ActualWidth;
        double availH = PreviewViewport.ActualHeight;
        if (availW <= 10 || availH <= 10) return;

        double dar = _currentMedia is { DisplayAspectRatio: > 0.1 }
            ? _currentMedia.DisplayAspectRatio
            : 16.0 / 9.0;

        double stageW, stageH;
        if (availW / availH >= dar)
        {
            stageH = availH;
            stageW = availH * dar;
        }
        else
        {
            stageW = availW;
            stageH = availW / dar;
        }

        PreviewVideoStage.Width = Math.Max(40, stageW);
        PreviewVideoStage.Height = Math.Max(40, stageH);
    }

    private void UpdatePreviewControlsEnabled()
    {
        bool hasVideo = _currentMedia != null && _previewPlayer.HasMedia;
        bool hasAudio = hasVideo && _currentMedia!.AudioCodecs.Count > 0;
        bool hasCues = hasVideo && _previewSubDoc is { Cues.Count: > 0 };

        PreviewTimelineSlider.IsEnabled = hasVideo;
        PreviewPlayBtn.IsEnabled = hasVideo;
        PreviewMuteBtn.IsEnabled = hasAudio;
        PreviewVolumeSlider.IsEnabled = hasAudio;
        PreviewMuteBtn.Content = !hasAudio ? "🔇" : (_previewPlayer.IsMuted || _previewPlayer.Volume <= 0.001f ? "🔇" : "🔊");
        PrevSceneBtn.IsEnabled = hasVideo;
        NextSceneBtn.IsEnabled = hasVideo;
        RandomSceneBtn.IsEnabled = hasVideo;
        PrevLineBtn.IsEnabled = hasCues;
        NextLineBtn.IsEnabled = hasCues;
    }

    private void PreviewMuteBtn_Click(object sender, RoutedEventArgs e)
    {
        _previewPlayer.IsMuted = !_previewPlayer.IsMuted;
        PreviewMuteBtn.Content = _previewPlayer.IsMuted || _previewPlayer.Volume <= 0.001f ? "🔇" : "🔊";
    }

    private void PreviewVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isReady) return;
        float vol = (float)(PreviewVolumeSlider.Value / 100.0);
        _previewPlayer.Volume = vol;
        if (vol > 0.001f && _previewPlayer.IsMuted)
            _previewPlayer.IsMuted = false;
        PreviewMuteBtn.Content = _previewPlayer.IsMuted || vol <= 0.001f ? "🔇" : "🔊";
    }

    private async Task ReloadPreviewSubtitleAsync(bool autoJumpToCue)
    {
        _subLoadCts?.Cancel();
        _subLoadCts = new CancellationTokenSource();
        var ct = _subLoadCts.Token;

        _previewSubError = "";
        int? prevBitmapIdx = _activeBitmapTrackIdx;
        var embedded = GetSelectedEmbeddedTrack();

        if (embedded != null)
        {
            if (embedded.IsBitmap)
            {
                _isLoadingPreviewSub = false;
                _previewSubDoc = null;
                _activeBitmapTrackIdx = embedded.TrackIndex;
                _previewPlayer.SetBitmapSubtitleTrack(embedded.TrackIndex);
                UpdatePreviewControlsEnabled();
                UpdateLivePreview();
                if (_currentMedia != null)
                    await RefreshPreviewFrameAsync(_previewTimestampSec);
                return;
            }

            _activeBitmapTrackIdx = null;
            _previewPlayer.SetBitmapSubtitleTrack(null);
            _previewSubDoc = null;
            _isLoadingPreviewSub = true;
            UpdatePreviewControlsEnabled();
            UpdateLivePreview();

            if (_currentMedia == null || !_hwInfo.HasFfmpeg)
            {
                _isLoadingPreviewSub = false;
                return;
            }

            try
            {
                var doc = await SubtitleProcessor.ExtractEmbeddedSubtitleDocumentAsync(
                    _hwInfo.FfmpegPath, _videoPath, embedded, PreviewSubCacheDir, ct);
                if (ct.IsCancellationRequested) return;

                _previewSubDoc = doc;
                _isLoadingPreviewSub = false;
                AppendLog($"Loaded {doc.Cues.Count:N0} subtitle lines from {embedded.DisplayName}");
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) return;
                _isLoadingPreviewSub = false;
                _previewSubError = $"Could not load embedded subtitles: {ex.Message.Split('\n')[0]}";
                AppendLog($"Subtitle preview error: {ex.Message}");
            }
        }
        else if (!string.IsNullOrWhiteSpace(_externalSubPath) && File.Exists(_externalSubPath))
        {
            _activeBitmapTrackIdx = null;
            _previewPlayer.SetBitmapSubtitleTrack(null);
            _isLoadingPreviewSub = false;
            try
            {
                _previewSubDoc = SubtitleProcessor.LoadExternalSubtitleDocument(_externalSubPath);
                AppendLog($"Loaded {_previewSubDoc.Cues.Count:N0} subtitle lines for live preview: {Path.GetFileName(_externalSubPath)}");
            }
            catch (Exception ex)
            {
                _previewSubDoc = null;
                _previewSubError = $"Could not parse subtitle file: {ex.Message}";
                AppendLog($"Subtitle parse error: {ex.Message}");
            }
        }
        else
        {
            _activeBitmapTrackIdx = null;
            _previewPlayer.SetBitmapSubtitleTrack(null);
            _isLoadingPreviewSub = false;
            _previewSubDoc = null;
        }

        UpdatePreviewControlsEnabled();

        if (_currentMedia != null)
        {
            double targetSec = _previewTimestampSec;
            if (autoJumpToCue && _previewSubDoc is { Cues.Count: > 0 })
            {
                int syncMs = GetSyncOffsetMs();
                double preferredMin = _currentMedia.DurationSec * 0.15;
                double? cueTime = _previewSubDoc.FindFirstCueAtOrAfter(preferredMin, syncMs)
                                  ?? _previewSubDoc.FindFirstCueAtOrAfter(0, syncMs);
                if (cueTime.HasValue)
                    targetSec = cueTime.Value;
            }

            if (autoJumpToCue || prevBitmapIdx != _activeBitmapTrackIdx || _previewPlayer.Bitmap == null)
                await RefreshPreviewFrameAsync(targetSec);
            else
                UpdateLivePreview();
        }
        else
        {
            UpdateLivePreview();
        }
    }

    private async Task RefreshPreviewFrameAsync(double sec)
    {
        if (_currentMedia == null || !_previewPlayer.HasMedia) return;
        double clamped = Math.Clamp(sec, 0, Math.Max(0, _currentMedia.DurationSec - 0.1));
        _previewTimestampSec = clamped;
        await _previewPlayer.SeekFrameAsync(clamped);
    }

    private void RequestDebouncedSeek(double sec, bool immediate)
    {
        if (_currentMedia == null || !_previewPlayer.HasMedia) return;
        double clamped = Math.Clamp(sec, 0, Math.Max(0, _currentMedia.DurationSec - 0.1));
        _pendingSeekSec = clamped;
        _previewTimestampSec = clamped;
        PreviewTimeCurrentText.Text = FormatTimestamp(clamped);
        UpdateLivePreview();

        if (immediate)
        {
            _seekDebounceTimer.Stop();
            _ = _previewPlayer.SeekFrameAsync(clamped);
        }
        else
        {
            _seekDebounceTimer.Stop();
            _seekDebounceTimer.Start();
        }
    }

    private void SeekDebounceTimer_Tick(object? sender, EventArgs e)
    {
        _seekDebounceTimer.Stop();
        _ = _previewPlayer.SeekFrameAsync(_pendingSeekSec);
    }

    private void TogglePreviewPlayback()
    {
        if (_currentMedia == null || !_previewPlayer.HasMedia || _isBusy) return;
        if (_previewPlayer.IsPlaying)
        {
            _previewPlayer.Pause();
        }
        else
        {
            double start = _previewTimestampSec >= Math.Max(0, _currentMedia.DurationSec - 0.5)
                ? 0
                : _previewTimestampSec;
            _ = _previewPlayer.PlayAsync(start);
        }
    }

    private void PreviewPlayBtn_Click(object sender, RoutedEventArgs e) => TogglePreviewPlayback();

    private void PreviewViewport_Click(object sender, MouseButtonEventArgs e)
    {
        if (_currentMedia != null && _previewPlayer.HasMedia)
            TogglePreviewPlayback();
    }

    private void PreviewTimelineSlider_DragStarted(object sender, DragStartedEventArgs e)
    {
        _isDraggingTimeline = true;
        _hasUserSeeked = true;
        _previewPlayer.Pause();
    }

    private void PreviewTimelineSlider_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        _isDraggingTimeline = false;
        _hasUserSeeked = true;
        RequestDebouncedSeek(PreviewTimelineSlider.Value, immediate: true);
    }

    private void PreviewTimelineSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isReady || _isUpdatingTimelineUi || _currentMedia == null) return;
        _hasUserSeeked = true;
        if (_isDraggingTimeline)
        {
            RequestDebouncedSeek(PreviewTimelineSlider.Value, immediate: false);
        }
        else if (_previewPlayer.IsPlaying)
        {
            double target = Math.Clamp(PreviewTimelineSlider.Value, 0, Math.Max(0, _currentMedia.DurationSec - 0.1));
            _previewTimestampSec = target;
            PreviewTimeCurrentText.Text = FormatTimestamp(target);
            UpdateLivePreview();
            _ = _previewPlayer.PlayAsync(target);
        }
        else
        {
            // Click-to-seek directly on the track
            RequestDebouncedSeek(PreviewTimelineSlider.Value, immediate: true);
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_isReady || ViewSubtitles.Visibility != Visibility.Visible) return;
        if (Keyboard.FocusedElement is TextBox) return;
        if (_currentMedia == null || !_previewPlayer.HasMedia) return;

        if (e.Key == Key.Space)
        {
            e.Handled = true;
            TogglePreviewPlayback();
        }
        else if (e.Key == Key.M)
        {
            e.Handled = true;
            if (PreviewMuteBtn.IsEnabled)
                PreviewMuteBtn_Click(this, new RoutedEventArgs());
        }
        else if (e.Key == Key.Left && Keyboard.FocusedElement is not Slider)
        {
            e.Handled = true;
            _hasUserSeeked = true;
            double delta = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 1 : 5;
            RequestDebouncedSeek(_previewTimestampSec - delta, immediate: true);
        }
        else if (e.Key == Key.Right && Keyboard.FocusedElement is not Slider)
        {
            e.Handled = true;
            _hasUserSeeked = true;
            double delta = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 1 : 5;
            RequestDebouncedSeek(_previewTimestampSec + delta, immediate: true);
        }
    }

    private async void PrevLine_Click(object sender, RoutedEventArgs e)
    {
        if (_previewSubDoc == null || _currentMedia == null) return;
        double? t = _previewSubDoc.FindPrevCueTime(_previewTimestampSec, GetSyncOffsetMs());
        if (t.HasValue)
        {
            _hasUserSeeked = true;
            await RefreshPreviewFrameAsync(t.Value);
        }
    }

    private async void NextLine_Click(object sender, RoutedEventArgs e)
    {
        if (_previewSubDoc == null || _currentMedia == null) return;
        double? t = _previewSubDoc.FindNextCueTime(_previewTimestampSec, GetSyncOffsetMs());
        if (t.HasValue)
        {
            _hasUserSeeked = true;
            await RefreshPreviewFrameAsync(t.Value);
        }
    }

    private async void PrevScene_Click(object sender, RoutedEventArgs e)
    {
        _hasUserSeeked = true;
        await RefreshPreviewFrameAsync(_previewTimestampSec - 300);
    }

    private async void NextScene_Click(object sender, RoutedEventArgs e)
    {
        _hasUserSeeked = true;
        await RefreshPreviewFrameAsync(_previewTimestampSec + 300);
    }

    private async void RandomScene_Click(object sender, RoutedEventArgs e)
    {
        if (_currentMedia == null || _currentMedia.DurationSec < 1) return;
        _hasUserSeeked = true;
        double min = _currentMedia.DurationSec * 0.08;
        double max = _currentMedia.DurationSec * 0.88;

        double target;
        if (_previewSubDoc is { Cues.Count: > 0 })
        {
            target = _previewSubDoc.FindRandomCueTime(min, max, GetSyncOffsetMs(), _rng)
                     ?? (min + _rng.NextDouble() * (max - min));
        }
        else
        {
            target = min + _rng.NextDouble() * (max - min);
        }

        await RefreshPreviewFrameAsync(target);
    }

    private static string FormatTimestamp(double sec)
    {
        if (sec < 0 || double.IsNaN(sec) || double.IsInfinity(sec)) sec = 0;
        var ts = TimeSpan.FromSeconds(sec);
        return ts.TotalHours >= 1
            ? ts.ToString(@"hh\:mm\:ss")
            : $"00:{ts:mm\\:ss}";
    }

    private void BrowseSub_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var dlg = new OpenFileDialog
        {
            Title = "Select Subtitle File",
            Filter = "Subtitle Files|*.srt;*.ass;*.ssa;*.vtt|All Files|*.*"
        };
        if (dlg.ShowDialog() == true)
            LoadExternalSubtitle(dlg.FileName);
    }

    private void LoadExternalSubtitle(string path)
    {
        if (!_suppressSyncSourceReset)
            ResetSyncOrigin();
        _externalSubPath = path;
        SubPathText.Text = path;
        _suppressSubReload = true;
        try
        {
            if (SubSourceCombo.Items.Count > 0)
                SubSourceCombo.SelectedIndex = 0;
            ExternalSubRow.Visibility = Visibility.Visible;
        }
        finally
        {
            _suppressSubReload = false;
        }
        UpdateDockSummary();
        UpdateAutoSyncUi();
        _ = ReloadPreviewSubtitleAsync(autoJumpToCue: !_hasUserSeeked);
    }

    private void SubSourceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isReady) return;
        if (!_suppressSyncSourceReset)
            ResetSyncOrigin();
        bool isExt = SubSourceCombo.SelectedItem is not SubtitleSourceOption opt || opt.IsExternal;
        ExternalSubRow.Visibility = isExt ? Visibility.Visible : Visibility.Collapsed;
        UpdateDockSummary();
        UpdateAutoSyncUi();
        if (!_suppressSubReload)
            _ = ReloadPreviewSubtitleAsync(autoJumpToCue: false);
    }

    private void JumpToAutoSyncBtn_Click(object sender, RoutedEventArgs e)
    {
        NavSubtitles.IsChecked = true;
    }

    private void FormatRadio_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        AutoSuggestOutputPath();
    }

    private void AutoSuggestOutputPath()
    {
        if (string.IsNullOrWhiteSpace(_videoPath)) return;
        string ext = FormatMp4Radio.IsChecked == true ? ".mp4" : ".mkv";
        string dir = Path.GetDirectoryName(_videoPath) ?? "";
        string name = Path.GetFileNameWithoutExtension(_videoPath);
        OutputPathText.Text = Path.Combine(dir, $"{name}_BURNED{ext}");
    }

    private void BrowseOutput_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        string ext = FormatMp4Radio.IsChecked == true ? ".mp4" : ".mkv";
        var dlg = new SaveFileDialog
        {
            Title = "Choose Output Movie Path",
            FileName = Path.GetFileName(OutputPathText.Text),
            DefaultExt = ext,
            Filter = ext == ".mp4" ? "MP4 Video|*.mp4|MKV Video|*.mkv" : "MKV Video|*.mkv|MP4 Video|*.mp4"
        };
        if (dlg.ShowDialog() == true)
            OutputPathText.Text = dlg.FileName;
    }

    private void OutputPathText_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isReady) return;
        var di = BurnEngine.TryGetDriveInfo(OutputPathText.Text.Trim());
        if (di != null && di.DriveType == DriveType.Removable)
        {
            bool fat32 = di.DriveFormat.Equals("FAT32", StringComparison.OrdinalIgnoreCase);
            OutputDriveHintText.Foreground = fat32
                ? new SolidColorBrush(Color.FromRgb(245, 158, 11))
                : new SolidColorBrush(Color.FromRgb(0, 212, 255));
            string suffix = fat32
                ? " — FAT32 4 GB max! Recommend 'TV / USB Fast' preset."
                : " — Direct DMA USB transfer active.";
            OutputDriveHintText.Text = string.Create(CultureInfo.InvariantCulture,
                $"🔌 USB Drive Detected ({di.Name} · {di.DriveFormat} · {di.AvailableFreeSpace / 1073741824.0:0.0} GB free){suffix}");
            OutputDriveHintText.Visibility = Visibility.Visible;
        }
        else
        {
            OutputDriveHintText.Visibility = Visibility.Collapsed;
        }
    }

    private void BrowseTemp_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var dlg = new OpenFolderDialog { Title = "Select Fast NVMe / SSD Temp Workspace Folder" };
        if (dlg.ShowDialog() == true)
            TempDirText.Text = dlg.FolderName;
    }

    // ==================== AUTOSUBSYNC INTEGRATION ====================

    private async Task InitializeAutoSubSyncAsync()
    {
        try
        {
            _autoSyncInfo = await _autoSync.DetectAsync();
            if (_autoSyncInfo.IsInstalled)
                AppendLog($"AutoSubSync ready: v{_autoSyncInfo.Version} ({_autoSyncInfo.SourceLabel})");
            else
                AppendLog($"AutoSubSync (assy-cli) not installed. {_autoSyncInfo.InstallerHint}");
        }
        catch (Exception ex)
        {
            AppendLog($"AutoSubSync detection error: {ex.Message}");
        }
        UpdateAutoSyncUi();
    }

    private void ResetSyncOrigin()
    {
        _hasSyncOrigin = false;
        _syncOriginWasExternal = false;
        _syncOriginExternalPath = "";
        _syncOriginEmbeddedTrackIndex = -1;
        _syncOriginOffsetMs = 0;
        if (_isReady)
        {
            RevertSyncBtn.IsEnabled = false;
            RevertSyncBtn.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateAutoSyncUi()
    {
        if (!_isReady) return;

        if (_autoSyncInfo.IsInstalled)
        {
            AutoSyncDot.Fill = new SolidColorBrush(Color.FromRgb(16, 185, 129));
            AutoSyncBadgeText.Text = string.IsNullOrWhiteSpace(_autoSyncInfo.Version)
                ? "Ready"
                : $"v{_autoSyncInfo.Version}";
            AutoSyncBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(16, 185, 129));
            AutoSyncBadgeText.ToolTip = _autoSyncInfo.InstallerHint;
            InstallAutoSyncBtn.Visibility = Visibility.Collapsed;

            if (!_isBusy && (AutoSyncStatusText.Text.StartsWith("Checking", StringComparison.Ordinal) ||
                             AutoSyncStatusText.Text.StartsWith("Not installed", StringComparison.Ordinal)))
            {
                AutoSyncStatusText.Foreground = (Brush)FindResource("TextDim");
                AutoSyncStatusText.Text = "Syncs against audio or embedded reference track (original file is kept safe).";
            }
        }
        else
        {
            AutoSyncDot.Fill = new SolidColorBrush(Color.FromRgb(245, 158, 11));
            AutoSyncBadgeText.Text = "Not Installed";
            AutoSyncBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(245, 158, 11));
            AutoSyncBadgeText.ToolTip = _autoSyncInfo.InstallerHint;
            InstallAutoSyncBtn.Visibility = Visibility.Visible;
            InstallAutoSyncBtn.IsEnabled = !_isBusy;

            if (!_isBusy)
            {
                AutoSyncStatusText.Foreground = (Brush)FindResource("TextSecondary");
                AutoSyncStatusText.Text = string.IsNullOrWhiteSpace(_autoSyncInfo.InstallerHint)
                    ? "Not installed — click ⬇ Install to set up AutoSubSync (assy-cli)."
                    : $"Not installed — {_autoSyncInfo.InstallerHint}.";
            }
        }

        var embedded = GetSelectedEmbeddedTrack();
        bool isBitmap = embedded is { IsBitmap: true };
        bool hasVideo = _currentMedia != null && !string.IsNullOrWhiteSpace(_videoPath) && File.Exists(_videoPath);
        bool hasSub = HasSubtitleSourceConfigured() || _hasSyncOrigin;
        bool canSync = _autoSyncInfo.IsInstalled && hasVideo && hasSub && !isBitmap && !_isBusy;

        AutoSyncBtn.IsEnabled = canSync;
        SyncPreferEmbeddedCheck.IsEnabled = !_isBusy && (embedded == null || (_hasSyncOrigin && _syncOriginWasExternal));

        if (isBitmap && _autoSyncInfo.IsInstalled && !_isBusy)
        {
            AutoSyncBtn.ToolTip = "Bitmap subtitles (PGS / DVD / DVB / XSUB) cannot be auto-synced — select a text subtitle.";
        }
        else
        {
            AutoSyncBtn.ToolTip = "Automatically align subtitle timing against the loaded video using AutoSubSync";
        }

        RevertSyncBtn.Visibility = _hasSyncOrigin ? Visibility.Visible : Visibility.Collapsed;
        RevertSyncBtn.IsEnabled = _hasSyncOrigin && !_isBusy;
    }

    private async void InstallAutoSyncBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        SetBusy(true);
        _activeCts = new CancellationTokenSource();
        AutoSyncProgressBar.Visibility = Visibility.Visible;
        AutoSyncBtn.Visibility = Visibility.Collapsed;
        CancelAutoSyncBtn.Visibility = Visibility.Visible;
        CancelAutoSyncBtn.IsEnabled = true;
        TaskbarProgress.ProgressState = TaskbarItemProgressState.Indeterminate;
        AutoSyncStatusText.Foreground = (Brush)FindResource("TextSecondary");
        AutoSyncStatusText.Text = "Starting AutoSubSync installation...";

        var progress = new Progress<(string status, string? logLine)>(p =>
        {
            AutoSyncStatusText.Text = p.status;
            if (!string.IsNullOrWhiteSpace(p.logLine))
                AppendLog(p.logLine);
        });

        try
        {
            _autoSyncInfo = await _autoSync.InstallAsync(progress, _activeCts.Token);
            AutoSyncStatusText.Foreground = new SolidColorBrush(Color.FromRgb(16, 185, 129));
            AutoSyncStatusText.Text = $"✓ AutoSubSync v{_autoSyncInfo.Version} installed & ready!";
        }
        catch (OperationCanceledException)
        {
            AutoSyncStatusText.Foreground = new SolidColorBrush(Color.FromRgb(245, 158, 11));
            AutoSyncStatusText.Text = "Installation cancelled.";
            AppendLog("AutoSubSync installation cancelled.");
        }
        catch (Exception ex)
        {
            AutoSyncStatusText.Foreground = new SolidColorBrush(Color.FromRgb(245, 158, 11));
            AutoSyncStatusText.Text = $"Install failed: {ex.Message.Split('\n')[0]}";
            AppendLog($"AutoSubSync install error: {ex.Message}");
            MessageBox.Show(ex.Message, "AutoSubSync Install Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            TaskbarProgress.ProgressState = TaskbarItemProgressState.None;
            AutoSyncProgressBar.Visibility = Visibility.Collapsed;
            CancelAutoSyncBtn.Visibility = Visibility.Collapsed;
            AutoSyncBtn.Visibility = Visibility.Visible;
            SetBusy(false);
            UpdateAutoSyncUi();
        }
    }

    private async void AutoSyncBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        if (!_autoSyncInfo.IsInstalled)
        {
            MessageBox.Show("Click '⬇ Install' in the Auto-Sync card first to install AutoSubSync (assy-cli).",
                "AutoSubSync Missing", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (_currentMedia == null || string.IsNullOrWhiteSpace(_videoPath) || !File.Exists(_videoPath))
        {
            MessageBox.Show("Please load a video file first.", "No Video Loaded", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // Snapshot the original subtitle once so repeated runs across different engines always start clean.
        var currentEmbedded = GetSelectedEmbeddedTrack();
        bool origWasExternal = _hasSyncOrigin ? _syncOriginWasExternal : currentEmbedded == null;
        string origExternalPath = _hasSyncOrigin ? _syncOriginExternalPath : _externalSubPath;
        int origEmbeddedIdx = _hasSyncOrigin ? _syncOriginEmbeddedTrackIndex : (currentEmbedded?.TrackIndex ?? -1);
        int origOffsetMs = _hasSyncOrigin ? _syncOriginOffsetMs : GetSyncOffsetMs();

        SubtitleTrackInfo? origEmbeddedTrack = null;
        if (origWasExternal)
        {
            if (string.IsNullOrWhiteSpace(origExternalPath) || !File.Exists(origExternalPath))
            {
                MessageBox.Show("Please select a valid external subtitle file (.srt / .ass / .vtt) first.",
                    "No Subtitle Selected", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }
        else
        {
            origEmbeddedTrack = _currentMedia.SubtitleTracks.FirstOrDefault(t => t.TrackIndex == origEmbeddedIdx);
            if (origEmbeddedTrack == null)
            {
                MessageBox.Show("Could not find the selected embedded subtitle track.",
                    "Subtitle Track Missing", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (origEmbeddedTrack.IsBitmap)
            {
                MessageBox.Show("Bitmap subtitle tracks (PGS / DVD / DVB / XSUB) cannot be auto-synced. Select a text subtitle instead.",
                    "Unsupported Subtitle Format", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (!_hwInfo.HasFfmpeg)
            {
                MessageBox.Show("FFmpeg is required to extract embedded subtitles before syncing. Click '⬇ Install FFmpeg' first.",
                    "FFmpeg Missing", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        string engine = (SyncEngineCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "ffsubsync";
        bool preferEmbedded = origWasExternal && SyncPreferEmbeddedCheck.IsChecked == true;

        SetBusy(true);
        _activeCts = new CancellationTokenSource();
        AutoSyncProgressBar.Visibility = Visibility.Visible;
        AutoSyncBtn.Visibility = Visibility.Collapsed;
        CancelAutoSyncBtn.Visibility = Visibility.Visible;
        CancelAutoSyncBtn.IsEnabled = true;
        TaskbarProgress.ProgressState = TaskbarItemProgressState.Indeterminate;
        AutoSyncStatusText.Foreground = (Brush)FindResource("TextSecondary");
        AutoSyncStatusText.Text = $"Preparing {engine} sync...";
        DockSummarySub.Text = $"Auto-syncing subtitles with {engine}...";

        string? extractTempDir = null;
        var progress = new Progress<(string status, string? logLine)>(p =>
        {
            AutoSyncStatusText.Text = p.status;
            if (!string.IsNullOrWhiteSpace(p.logLine))
                AppendLog(p.logLine);
        });

        try
        {
            string sourceSubForCli = origExternalPath;
            bool isExtractedEmbedded = false;

            if (!origWasExternal && origEmbeddedTrack != null)
            {
                extractTempDir = Path.Combine(Path.GetTempPath(), "HyperBurnAMD", $"assy_ext_{Guid.NewGuid().ToString("N")[..8]}");
                AutoSyncStatusText.Text = $"Extracting embedded track #{origEmbeddedTrack.TrackIndex + 1}...";
                sourceSubForCli = await AutoSubSyncService.ExtractEmbeddedSubtitleForSyncAsync(
                    _hwInfo.FfmpegPath, _videoPath, origEmbeddedTrack, extractTempDir, _activeCts.Token);
                isExtractedEmbedded = true;
                AppendLog($"Extracted embedded track #{origEmbeddedTrack.TrackIndex + 1} ({origEmbeddedTrack.Language}) for audio sync.");
            }

            string outputSubPath = AutoSubSyncService.BuildSyncedOutputPath(
                _videoPath, sourceSubForCli, engine, isExtractedEmbedded, origEmbeddedTrack);

            var request = new AutoSubSyncRequest
            {
                VideoPath = _videoPath,
                SubtitlePath = sourceSubForCli,
                OutputPath = outputSubPath,
                Engine = engine,
                UseEmbeddedReference = preferEmbedded,
                IsExtractedEmbeddedTrack = isExtractedEmbedded,
                FfmpegPath = _hwInfo.FfmpegPath
            };

            var result = await _autoSync.SyncAsync(_autoSyncInfo, request, progress, _activeCts.Token);
            if (!result.Ok)
            {
                AutoSyncStatusText.Foreground = new SolidColorBrush(Color.FromRgb(245, 158, 11));
                AutoSyncStatusText.Text = $"Sync failed ({result.ToolUsed}): {result.Message.Split('\n')[0]}";
                AppendLog($"AutoSubSync failed ({result.ToolUsed}): {result.Message}");
                MessageBox.Show($"AutoSubSync ({result.ToolUsed}) could not synchronize this subtitle:\n\n{result.Message}",
                    "Auto-Sync Failed", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // Commit original snapshot only after a successful sync so Revert works cleanly.
            _hasSyncOrigin = true;
            _syncOriginWasExternal = origWasExternal;
            _syncOriginExternalPath = origExternalPath;
            _syncOriginEmbeddedTrackIndex = origEmbeddedIdx;
            _syncOriginOffsetMs = origOffsetMs;

            _suppressSyncSourceReset = true;
            _suppressSubReload = true;
            try
            {
                _externalSubPath = result.OutputPath;
                SubPathText.Text = result.OutputPath;
                if (SubSourceCombo.Items.Count > 0)
                    SubSourceCombo.SelectedIndex = 0;
                ExternalSubRow.Visibility = Visibility.Visible;
                SyncOffsetBox.Text = "0";
            }
            finally
            {
                _suppressSubReload = false;
                _suppressSyncSourceReset = false;
            }

            await ReloadPreviewSubtitleAsync(autoJumpToCue: false);

            string secs = (result.ElapsedMs / 1000.0).ToString("0.1", CultureInfo.InvariantCulture);
            if (result.NeedsReview)
            {
                AutoSyncStatusText.Foreground = new SolidColorBrush(Color.FromRgb(245, 158, 11));
                AutoSyncStatusText.Text = $"⚠ Synced ({result.ToolUsed}, {secs}s) — needs review! Check preview or try another engine.";
                AppendLog($"AutoSubSync WARNING (needs review): {result.OutputPath} ({result.ToolUsed}, {secs}s)");
            }
            else
            {
                AutoSyncStatusText.Foreground = new SolidColorBrush(Color.FromRgb(16, 185, 129));
                AutoSyncStatusText.Text = $"✓ Synced with {result.ToolUsed} in {secs}s → {Path.GetFileName(result.OutputPath)}";
                AppendLog($"AutoSubSync complete: {result.OutputPath} ({result.ToolUsed}, {secs}s)");
            }
        }
        catch (OperationCanceledException)
        {
            AutoSyncStatusText.Foreground = new SolidColorBrush(Color.FromRgb(245, 158, 11));
            AutoSyncStatusText.Text = "Auto-sync cancelled.";
            AppendLog("AutoSubSync cancelled by user.");
        }
        catch (Exception ex)
        {
            AutoSyncStatusText.Foreground = new SolidColorBrush(Color.FromRgb(245, 158, 11));
            AutoSyncStatusText.Text = $"Sync error: {ex.Message.Split('\n')[0]}";
            AppendLog($"AutoSubSync error: {ex.Message}");
            MessageBox.Show(ex.Message, "Auto-Sync Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (!string.IsNullOrEmpty(extractTempDir))
                try { if (Directory.Exists(extractTempDir)) Directory.Delete(extractTempDir, recursive: true); } catch { }

            TaskbarProgress.ProgressState = TaskbarItemProgressState.None;
            AutoSyncProgressBar.Visibility = Visibility.Collapsed;
            CancelAutoSyncBtn.Visibility = Visibility.Collapsed;
            AutoSyncBtn.Visibility = Visibility.Visible;
            SetBusy(false);
            UpdateDockSummary();
            UpdateAutoSyncUi();
        }
    }

    private void CancelAutoSyncBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_isBusy) return;
        AutoSyncStatusText.Text = "Cancelling AutoSubSync...";
        _activeCts?.Cancel();
        _autoSync.CancelAllProcesses();
    }

    private async void RevertSyncBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || !_hasSyncOrigin) return;

        bool wasExt = _syncOriginWasExternal;
        string origExtPath = _syncOriginExternalPath;
        int origEmbIdx = _syncOriginEmbeddedTrackIndex;
        int origOffset = _syncOriginOffsetMs;

        _suppressSyncSourceReset = true;
        _suppressSubReload = true;
        try
        {
            if (wasExt)
            {
                _externalSubPath = origExtPath;
                SubPathText.Text = origExtPath;
                if (SubSourceCombo.Items.Count > 0)
                    SubSourceCombo.SelectedIndex = 0;
                ExternalSubRow.Visibility = Visibility.Visible;
            }
            else if (SubSourceCombo.ItemsSource is IEnumerable<SubtitleSourceOption> opts)
            {
                var match = opts.FirstOrDefault(o => !o.IsExternal && o.EmbeddedTrack?.TrackIndex == origEmbIdx);
                if (match != null)
                {
                    SubSourceCombo.SelectedItem = match;
                    ExternalSubRow.Visibility = Visibility.Collapsed;
                }
            }
            SyncOffsetBox.Text = origOffset.ToString(CultureInfo.InvariantCulture);
        }
        finally
        {
            _suppressSubReload = false;
            _suppressSyncSourceReset = false;
        }

        ResetSyncOrigin();
        AutoSyncStatusText.Foreground = (Brush)FindResource("TextDim");
        AutoSyncStatusText.Text = "Reverted to original subtitle and timing offset.";
        AppendLog("Reverted AutoSubSync changes to original subtitle.");
        UpdateDockSummary();
        UpdateAutoSyncUi();
        await ReloadPreviewSubtitleAsync(autoJumpToCue: false);
    }

    // ==================== LIVE SUBTITLE STUDIO ====================

    private void OnStyleChanged(object sender, RoutedEventArgs e) => UpdateLivePreview();
    private void OnStyleSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => UpdateLivePreview();
    private void ColorCustomBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateLivePreview();

    private void ColorSwatch_Checked(object sender, RoutedEventArgs e)
    {
        if (_isReady && sender is RadioButton rb && rb.Tag is string hex)
            ColorCustomBox.Text = hex;
    }

    private void SyncNudge_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string deltaStr) return;
        int.TryParse(SyncOffsetBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int cur);
        int.TryParse(deltaStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int delta);
        SyncOffsetBox.Text = (cur + delta).ToString(CultureInfo.InvariantCulture);
    }

    private void SyncOffsetBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateLivePreview();

    private int GetSyncOffsetMs()
    {
        int.TryParse(SyncOffsetBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int syncMs);
        return syncMs;
    }

    private void UpdateLivePreview()
    {
        if (!_isReady) return;

        int fontPx = (int)FontSizeSlider.Value;
        int marginPx = (int)MarginSlider.Value;
        FontSizeValueText.Text = $"{fontPx} px";
        MarginValueText.Text = $"{marginPx} px";

        string fontName = (FontCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Arial";
        string outlineMode = (OutlineCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Outline";
        bool topPos = ((PosCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Bottom") == "Top";
        bool bold = BoldCheck.IsChecked == true;
        Color primaryColor = TryParseHexColor(ColorCustomBox.Text, Colors.White);

        double stageW = PreviewVideoStage.Width;
        double stageH = PreviewVideoStage.Height;
        if (double.IsNaN(stageW) || stageW < 40) stageW = Math.Max(320, PreviewViewport.ActualWidth);
        if (double.IsNaN(stageH) || stageH < 40) stageH = Math.Max(180, PreviewViewport.ActualHeight);
        if (stageW < 40) stageW = 640;
        if (stageH < 40) stageH = 360;

        double pxScale = stageH / 1080.0;
        double maxTextWidth = Math.Max(60, stageW - Math.Max(16, 96 * pxScale));
        double scaledMarginH = Math.Max(8, 48 * pxScale);

        var embedded = GetSelectedEmbeddedTrack();
        bool isBitmapSub = embedded is { IsBitmap: true };
        bool hasSubConfigured = HasSubtitleSourceConfigured();
        int syncMs = GetSyncOffsetMs();

        // Hide both overlays by default; populate only what applies right now
        PreviewSubBottom.Visibility = Visibility.Collapsed;
        PreviewSubTop.Visibility = Visibility.Collapsed;

        // Header status text
        string timeTag = _currentMedia != null ? $"Scene @ {FormatTimestamp(_previewTimestampSec)}" : "No video loaded";

        if (_currentMedia == null)
        {
            PreviewFrameTimeText.Text = hasSubConfigured
                ? $"Subtitle ready ({_previewSubDoc?.Cues.Count ?? 0:N0} lines) — load a video to preview"
                : "Drop a movie to preview & play with your subtitles";
            return;
        }

        if (_isLoadingPreviewSub)
        {
            PreviewFrameTimeText.Text = $"{timeTag}  ·  Extracting embedded subtitles...";
            return;
        }
        if (isBitmapSub)
        {
            PreviewFrameTimeText.Text = $"{timeTag}  ·  Bitmap subtitle (rendered by FFmpeg)";
            return;
        }
        if (!string.IsNullOrEmpty(_previewSubError))
        {
            PreviewFrameTimeText.Text = $"{timeTag}  ·  {_previewSubError}";
            return;
        }
        if (!hasSubConfigured || _previewSubDoc == null || _previewSubDoc.Cues.Count == 0)
        {
            // No subtitle loaded yet — show honest sample styling text so style sliders stay usable
            PreviewFrameTimeText.Text = hasSubConfigured
                ? $"{timeTag}  ·  Subtitle file has 0 cues"
                : $"{timeTag}  ·  No subtitle selected — showing sample text";
            ApplyStyledTextToOverlay(
                topPos ? PreviewSubTop : PreviewSubBottom,
                "Sample preview — load a subtitle file\nor select an embedded track (ă â î ș ț)",
                fontName, fontPx, bold, false, primaryColor, outlineMode, topPos, marginPx,
                pxScale, scaledMarginH, maxTextWidth);
            return;
        }

        var activeCues = _previewSubDoc!.GetActiveCues(_previewTimestampSec, syncMs);
        if (activeCues.Count == 0)
        {
            PreviewFrameTimeText.Text = $"{timeTag}  ·  No subtitle here ({_previewSubDoc.Cues.Count:N0} lines loaded)";
            return;
        }

        int cueNumber = _previewSubDoc.Cues.IndexOf(activeCues[0]) + 1;
        PreviewFrameTimeText.Text = $"{timeTag}  ·  Line {cueNumber:N0} / {_previewSubDoc.Cues.Count:N0}";

        bool useOrigAss = outlineMode == "OriginalAss" && _previewSubDoc.IsAssSource;
        var topCues = new List<SubtitleCue>();
        var bottomCues = new List<SubtitleCue>();

        foreach (var cue in activeCues)
        {
            bool cueTop = useOrigAss
                ? (cue.AlignmentOverride ?? cue.AssStyle?.Alignment ?? 2) >= 7
                : topPos;
            if (cueTop) topCues.Add(cue);
            else bottomCues.Add(cue);
        }

        if (topCues.Count > 0)
        {
            string combined = string.Join('\n', topCues.Select(c => c.Text));
            ApplyCueToOverlay(PreviewSubTop, combined, topCues[0],
                fontName, fontPx, bold, primaryColor, outlineMode, true, marginPx,
                stageH, pxScale, scaledMarginH, maxTextWidth);
        }
        if (bottomCues.Count > 0)
        {
            string combined = string.Join('\n', bottomCues.Select(c => c.Text));
            ApplyCueToOverlay(PreviewSubBottom, combined, bottomCues[0],
                fontName, fontPx, bold, primaryColor, outlineMode, false, marginPx,
                stageH, pxScale, scaledMarginH, maxTextWidth);
        }
    }

    private void ApplyCueToOverlay(
        OutlinedSubtitleBlock target, string text, SubtitleCue cue,
        string fallbackFont, int fallbackFontPx, bool fallbackBold, Color fallbackColor,
        string outlineMode, bool topPos, int fallbackMarginPx,
        double stageH, double pxScale, double marginH, double maxTextWidth)
    {
        if (outlineMode == "OriginalAss" && _previewSubDoc is { IsAssSource: true } doc && cue.AssStyle is { } st)
        {
            double assScale = stageH / Math.Max(1, doc.PlayResY);
            double wpfSize = Math.Max(8, st.FontSize * assScale / 1.15);
            double marginV = Math.Max(4, st.MarginV * assScale);
            Color prim = TryParseHexColor(st.PrimaryHexColor, Colors.White);
            prim.A = (byte)(255 - st.PrimaryAlpha);
            Color outCol = TryParseHexColor(st.OutlineHexColor, Colors.Black);
            outCol.A = (byte)(255 - st.OutlineAlpha);
            Color backCol = TryParseHexColor(st.BackHexColor, Colors.Black);
            backCol.A = (byte)(255 - st.BackAlpha);

            bool showBox = st.BorderStyle == 3;
            double outlinePx = showBox ? 0 : st.Outline * assScale;
            double shadowPx = showBox ? 0 : st.Shadow * assScale;

            target.Margin = topPos ? new Thickness(marginH, marginV, marginH, 0) : new Thickness(marginH, 0, marginH, marginV);
            target.Apply(
                text,
                new FontFamily(st.FontName),
                wpfSize,
                (cue.IsBold || st.Bold) ? FontWeights.Bold : FontWeights.Normal,
                cue.IsItalic ? FontStyles.Italic : FontStyles.Normal,
                prim,
                outCol,
                outlinePx,
                shadowPx,
                backCol,
                showBox,
                showBox ? outCol : backCol,
                Math.Max(3, st.Outline * assScale * 1.4),
                Math.Max(2, st.Outline * assScale * 0.8),
                maxTextWidth);
            target.Visibility = Visibility.Visible;
            return;
        }

        ApplyStyledTextToOverlay(target, text, fallbackFont, fallbackFontPx, fallbackBold, cue.IsItalic,
            fallbackColor, outlineMode, topPos, fallbackMarginPx, pxScale, marginH, maxTextWidth);
    }

    private static void ApplyStyledTextToOverlay(
        OutlinedSubtitleBlock target, string text,
        string fontName, int fontPx, bool bold, bool italic, Color primaryColor,
        string outlineMode, bool topPos, int marginPx,
        double pxScale, double marginH, double maxTextWidth)
    {
        // libass Fontsize is cell height (ascent+descent ≈ 1.15× WPF em-size for Arial/Sans)
        double wpfSize = Math.Max(8, fontPx * pxScale / 1.15);
        double marginV = Math.Max(4, marginPx * pxScale);

        bool showBox = outlineMode == "Box";
        double outlinePx = outlineMode switch
        {
            "Box" => 0,
            "Shadow" => 1.6 * pxScale,
            _ => 3.2 * pxScale
        };
        double shadowPx = outlineMode switch
        {
            "Box" => 0,
            "Shadow" => 3.5 * pxScale,
            _ => 1.5 * pxScale
        };

        target.Margin = topPos ? new Thickness(marginH, marginV, marginH, 0) : new Thickness(marginH, 0, marginH, marginV);
        target.Apply(
            text,
            new FontFamily(fontName),
            wpfSize,
            bold ? FontWeights.Bold : FontWeights.Normal,
            italic ? FontStyles.Italic : FontStyles.Normal,
            primaryColor,
            Colors.Black,
            outlinePx,
            shadowPx,
            Color.FromArgb(135, 0, 0, 0),
            showBox,
            Colors.Black,
            Math.Max(5, 8 * pxScale),
            Math.Max(2, 4 * pxScale),
            maxTextWidth);
        target.Visibility = Visibility.Visible;
    }

    private static Color TryParseHexColor(string? raw, Color fallback)
    {
        try
        {
            string hex = (raw ?? "").Trim();
            if (!hex.StartsWith('#')) hex = "#" + hex;
            if (hex.Length == 7)
                return (Color)ColorConverter.ConvertFromString(hex);
        }
        catch { }
        return fallback;
    }

    // ==================== SPEED PRESETS & ENGINE ====================

    private void PresetRadio_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;

        if (PresetLudicrousRadio.IsChecked == true)
        {
            EncoderCombo.SelectedIndex = _hwInfo.HasH264Amf ? 0 : 3;
            WorkersSlider.Value = Math.Clamp(Environment.ProcessorCount >= 12 ? 6 : 4, 2, 8);
            QpSlider.Value = 23;
            _qualityPreset = "speed";
            DisableBFramesCheck.IsChecked = true;
        }
        else if (PresetTvUsbRadio.IsChecked == true)
        {
            EncoderCombo.SelectedIndex = _hwInfo.HasH264Amf ? 0 : 3;
            WorkersSlider.Value = Math.Clamp(Environment.ProcessorCount >= 12 ? 6 : 4, 2, 8);
            QpSlider.Value = 27; // Crisp on TV (~1.1–1.5 GB per 2h movie = 2.5× faster USB copy!)
            _qualityPreset = "speed";
            DisableBFramesCheck.IsChecked = true;
            FormatMp4Radio.IsChecked = true;
            FastStartCheck.IsChecked = false;
        }
        else if (PresetBalancedRadio.IsChecked == true)
        {
            EncoderCombo.SelectedIndex = _hwInfo.HasHevcAmf ? 1 : (_hwInfo.HasH264Amf ? 0 : 3);
            WorkersSlider.Value = 4;
            QpSlider.Value = 22;
            _qualityPreset = "speed";
            DisableBFramesCheck.IsChecked = false;
        }
        else if (PresetCinemaRadio.IsChecked == true)
        {
            EncoderCombo.SelectedIndex = _hwInfo.HasHevcAmf ? 1 : (_hwInfo.HasH264Amf ? 0 : 3);
            WorkersSlider.Value = 3;
            QpSlider.Value = 19;
            _qualityPreset = "balanced";
            DisableBFramesCheck.IsChecked = false;
        }

        UpdateDockSummary();
    }

    private void EngineSetting_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_isReady) UpdateDockSummary();
    }

    private void DisableBFrames_Changed(object sender, RoutedEventArgs e)
    {
        if (_isReady) UpdateDockSummary();
    }

    private void WorkersSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isReady) return;
        int w = (int)WorkersSlider.Value;
        WorkersValueText.Text = w == 1 ? "1× Direct Stream" : $"{w}× Parallel Workers";
        if (!_isBusy) RebuildWorkerSlots(w);
        UpdateDockSummary();
    }

    private void QpSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isReady) return;
        int qp = (int)QpSlider.Value;
        string desc = qp <= 18 ? "Near-Lossless" : qp <= 22 ? "Crisp HD" : qp <= 25 ? "Fast & Clean" : "Compact";
        QpValueText.Text = $"{qp} ({desc})";
    }

    private void RebuildWorkerSlots(int count)
    {
        _workerRows.Clear();
        for (int i = 1; i <= count; i++)
            _workerRows.Add(new WorkerViewModel { SlotNumber = i, Label = "Standby", Percent = 0, FpsText = "0 fps" });
    }

    private void UpdateDockSummary()
    {
        if (!_isReady || _isBusy) return;

        string encTag = (EncoderCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "h264_amf";
        int workers = (int)WorkersSlider.Value;

        if (_currentMedia == null || string.IsNullOrEmpty(_videoPath))
        {
            DockSummaryTitle.Text = "Ready for media";
            DockSummarySub.Text = $"Engine: {encTag.ToUpperInvariant()} · {workers}× Parallel VCN · Drop any movie & subtitle to start";
            return;
        }

        string subStatus = SubSourceCombo.SelectedItem is SubtitleSourceOption { IsExternal: false, EmbeddedTrack: not null } emb
            ? $"Sub: {emb.EmbeddedTrack.Language.ToUpperInvariant()} Embedded"
            : (!string.IsNullOrEmpty(_externalSubPath) ? $"Sub: {Path.GetFileName(_externalSubPath)}" : "⚠ Select a subtitle");

        DockSummaryTitle.Text = Path.GetFileName(_videoPath);
        DockSummarySub.Text = $"{_currentMedia.Width}×{_currentMedia.Height} · {TimeSpan.FromSeconds(_currentMedia.DurationSec):hh\\:mm\\:ss} · {encTag.ToUpperInvariant()} ({workers}× VCN) · {subStatus}";
    }

    // ==================== BURN & PREVIEW EXECUTION ====================

    private BurnJobConfig? BuildAndValidateJobConfig()
    {
        if (!_hwInfo.HasFfmpeg)
        {
            MessageBox.Show("FFmpeg is required first. Click '⬇ Install FFmpeg' at the top-right.",
                "FFmpeg Missing", MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
        if (string.IsNullOrWhiteSpace(_videoPath) || !File.Exists(_videoPath) || _currentMedia == null)
        {
            MessageBox.Show("Please drag & drop or browse a valid movie file first.", "No Video Selected",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }

        var subOpt = SubSourceCombo.SelectedItem as SubtitleSourceOption;
        bool useEmbedded = subOpt is { IsExternal: false, EmbeddedTrack: not null };
        if (!useEmbedded && (string.IsNullOrWhiteSpace(_externalSubPath) || !File.Exists(_externalSubPath)))
        {
            MessageBox.Show("Please choose an external subtitle file (.srt / .ass / .vtt) or select an embedded track.",
                "No Subtitle Selected", MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }

        string outPath = OutputPathText.Text.Trim();
        if (string.IsNullOrWhiteSpace(outPath))
        {
            AutoSuggestOutputPath();
            outPath = OutputPathText.Text.Trim();
        }
        if (string.Equals(Path.GetFullPath(outPath), Path.GetFullPath(_videoPath), StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show("Output file path cannot overwrite the input video file.", "Invalid Output Path",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }

        int.TryParse(SyncOffsetBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int syncMs);

        return new BurnJobConfig
        {
            VideoPath = _videoPath,
            OutputPath = outPath,
            TempRootDir = TempDirText.Text.Trim(),
            UseEmbeddedSubtitle = useEmbedded,
            ExternalSubtitlePath = _externalSubPath,
            EmbeddedTrack = subOpt?.EmbeddedTrack,
            Encoder = (EncoderCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "h264_amf",
            QualityPreset = _qualityPreset,
            QpValue = (int)QpSlider.Value,
            WorkerCount = (int)WorkersSlider.Value,
            DecodeMode = (DecodeModeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "auto",
            DisableBFrames = DisableBFramesCheck.IsChecked == true,
            DirectAudioCopy = DirectAudioCheck.IsChecked == true,
            Mp4FastStart = FastStartCheck.IsChecked == true,
            Media = _currentMedia,
            Style = new SubtitleStyleOptions
            {
                FontName = (FontCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Arial",
                FontSize = (int)FontSizeSlider.Value,
                PrimaryHexColor = ColorCustomBox.Text.Trim(),
                OutlineStyle = (OutlineCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Outline",
                Bold = BoldCheck.IsChecked == true,
                TopPosition = ((PosCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Bottom") == "Top",
                MarginV = (int)MarginSlider.Value,
                SyncOffsetMs = syncMs
            }
        };
    }

    private async void TestClipBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var cfg = BuildAndValidateJobConfig();
        if (cfg == null) return;

        SetBusy(true);
        _activeCts = new CancellationTokenSource();
        DockSummarySub.Text = "Generating 15-second preview clip on AMD VCN...";
        StageText.Text = "Generating 15s Preview Clip...";
        TaskbarProgress.ProgressState = TaskbarItemProgressState.Indeterminate;

        try
        {
            var logProg = new Progress<string>(AppendLog);
            double? preferredStart = _hasUserSeeked && _previewTimestampSec > 0 ? _previewTimestampSec : null;
            string clipPath = await _engine.BurnPreviewClipAsync(cfg, logProg, _activeCts.Token, preferredStart);
            StageText.Text = "15s Preview Clip Ready!";
            Process.Start(new ProcessStartInfo(clipPath) { UseShellExecute = true });
        }
        catch (OperationCanceledException)
        {
            AppendLog("15s preview cancelled.");
        }
        catch (Exception ex)
        {
            AppendLog($"Preview error: {ex.Message}");
            MessageBox.Show(ex.Message, "15s Preview Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            TaskbarProgress.ProgressState = TaskbarItemProgressState.None;
            SetBusy(false);
            UpdateDockSummary();
        }
    }

    private async void BurnBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var cfg = BuildAndValidateJobConfig();
        if (cfg == null) return;

        SetBusy(true);
        NavMonitor.IsChecked = true; // Auto-jump to Burn Monitor!
        OpenFolderBtn.Visibility = Visibility.Collapsed;
        CancelBtn.Visibility = Visibility.Visible;
        BurnBtn.Visibility = Visibility.Collapsed;

        RebuildWorkerSlots(cfg.WorkerCount);
        MainProgressBar.Value = 0;
        PercentText.Text = "0.0%";
        MetricSpeedText.Text = "0.0x";
        MetricFpsText.Text = "0 FPS";
        MetricElapsedText.Text = "00:00";
        MetricEtaText.Text = "--:--";

        _activeCts = new CancellationTokenSource();
        TaskbarProgress.ProgressState = TaskbarItemProgressState.Normal;
        TaskbarProgress.ProgressValue = 0;

        var progress = new Progress<BurnProgressSnapshot>(snap =>
        {
            StageText.Text = snap.StageName;
            MainProgressBar.Value = snap.OverallPercent;
            PercentText.Text = $"{snap.OverallPercent:0.0}%";
            TaskbarProgress.ProgressValue = Math.Clamp(snap.OverallPercent / 100.0, 0, 1);

            MetricElapsedText.Text = snap.Elapsed.TotalHours >= 1
                ? snap.Elapsed.ToString(@"hh\:mm\:ss")
                : snap.Elapsed.ToString(@"mm\:ss");

            if (snap.SpeedMultiplier > 0)
                MetricSpeedText.Text = string.Create(CultureInfo.InvariantCulture, $"{snap.SpeedMultiplier:0.0}x");
            if (snap.AggregateFps > 0)
                MetricFpsText.Text = $"{snap.AggregateFps:0} FPS";
            if (snap.Eta.HasValue)
                MetricEtaText.Text = snap.Eta.Value.TotalHours >= 1
                    ? snap.Eta.Value.ToString(@"hh\:mm\:ss")
                    : snap.Eta.Value.ToString(@"mm\:ss");

            DockSummarySub.Text = $"{snap.StageName} · {snap.OverallPercent:0.0}% · {MetricSpeedText.Text} ({MetricFpsText.Text}) · ETA {MetricEtaText.Text}";

            if (snap.Workers.Count > 0)
            {
                if (_workerRows.Count != snap.Workers.Count)
                    RebuildWorkerSlots(snap.Workers.Count);

                for (int i = 0; i < snap.Workers.Count; i++)
                {
                    _workerRows[i].Label = snap.Workers[i].Label;
                    _workerRows[i].Percent = snap.Workers[i].ProgressPercent;
                    _workerRows[i].FpsText = $"{snap.Workers[i].CurrentFps:0} fps";
                }
            }

            if (!string.IsNullOrWhiteSpace(snap.LogLine))
                AppendLog(snap.LogLine);
        });

        try
        {
            await _engine.BurnFullMovieAsync(cfg, progress, _activeCts.Token);
            TaskbarProgress.ProgressState = TaskbarItemProgressState.None;
            CancelBtn.Visibility = Visibility.Collapsed;
            BurnBtn.Visibility = Visibility.Visible;
            OpenFolderBtn.Visibility = Visibility.Visible;
            DockSummarySub.Text = $"✓ Burn complete in {MetricElapsedText.Text} → {Path.GetFileName(cfg.OutputPath)}";
        }
        catch (OperationCanceledException)
        {
            StageText.Text = "Cancelled by user";
            AppendLog("Burn job cancelled and temp chunks cleaned.");
            TaskbarProgress.ProgressState = TaskbarItemProgressState.Error;
            CancelBtn.Visibility = Visibility.Collapsed;
            BurnBtn.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            StageText.Text = "Burn Failed — Check Console Below";
            AppendLog($"ERROR: {ex.Message}");
            TaskbarProgress.ProgressState = TaskbarItemProgressState.Error;
            CancelBtn.Visibility = Visibility.Collapsed;
            BurnBtn.Visibility = Visibility.Visible;
            MessageBox.Show(ex.Message, "HyperBurn Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void CancelBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_isBusy) return;
        StageText.Text = "Stopping AMD VCN workers...";
        _activeCts?.Cancel();
        _engine.CancelAllProcesses();
    }

    private void OpenFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        string path = OutputPathText.Text.Trim();
        if (File.Exists(path))
            Process.Start("explorer.exe", $"/select,\"{path}\"");
        else if (Directory.Exists(Path.GetDirectoryName(path)))
            Process.Start("explorer.exe", $"\"{Path.GetDirectoryName(path)}\"");
    }

    private void SetBusy(bool busy)
    {
        _isBusy = busy;
        if (busy)
            _previewPlayer.Pause();
        BurnBtn.IsEnabled = !busy;
        TestClipBtn.IsEnabled = !busy;
        EncoderCombo.IsEnabled = !busy;
        DecodeModeCombo.IsEnabled = !busy;
        WorkersSlider.IsEnabled = !busy;
        QpSlider.IsEnabled = !busy;
        PresetLudicrousRadio.IsEnabled = !busy;
        PresetTvUsbRadio.IsEnabled = !busy;
        PresetBalancedRadio.IsEnabled = !busy;
        PresetCinemaRadio.IsEnabled = !busy;
        BrowseSubBtn.IsEnabled = !busy;
        SubSourceCombo.IsEnabled = !busy;
        JumpToAutoSyncBtn.IsEnabled = !busy;
        SyncEngineCombo.IsEnabled = !busy;
        SyncPreferEmbeddedCheck.IsEnabled = !busy;
        InstallAutoSyncBtn.IsEnabled = !busy;
        AutoSyncBtn.IsEnabled = !busy;
        RevertSyncBtn.IsEnabled = !busy && _hasSyncOrigin;
        if (!busy)
            UpdateAutoSyncUi();
    }

    private void AppendLog(string message)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}";
        LogTextBox.AppendText(line);
        LogTextBox.ScrollToEnd();
    }

    private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_isBusy)
        {
            var res = MessageBox.Show("A job is currently running. Stop active processes and exit?",
                "Cancel Active Job?", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (res != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
            _activeCts?.Cancel();
            _engine.CancelAllProcesses();
            _autoSync.CancelAllProcesses();
        }
        _seekDebounceTimer.Stop();
        _subLoadCts?.Cancel();
        _previewPlayer.Dispose();
        try { if (Directory.Exists(PreviewSubCacheDir)) Directory.Delete(PreviewSubCacheDir, recursive: true); } catch { }
    }
}
