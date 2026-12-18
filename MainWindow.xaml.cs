using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using Microsoft.Win32;

namespace HyperBurnAMD;

public partial class MainWindow : Window
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private readonly BurnEngine _engine = new();
    private readonly ObservableCollection<WorkerViewModel> _workerRows = new();
    private readonly Random _rng = new();

    private GpuHardwareInfo _hwInfo = new();
    private MediaInfo? _currentMedia;
    private string _videoPath = "";
    private string _externalSubPath = "";
    private string _qualityPreset = "speed";
    private double _previewTimestampSec;
    private CancellationTokenSource? _activeCts;
    private CancellationTokenSource? _frameCts;
    private bool _isBusy;
    private bool _isReady;

    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ApplyDarkTitleBar();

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
        UpdateLivePreview();
        UpdateDockSummary();
        _ = InitializeHardwareAsync();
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
        ViewMedia.Visibility = NavMedia.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ViewSubtitles.Visibility = NavSubtitles.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ViewEngine.Visibility = NavEngine.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ViewMonitor.Visibility = NavMonitor.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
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

        foreach (string file in files)
        {
            string ext = Path.GetExtension(file).ToLowerInvariant();
            if (videoExts.Contains(ext))
                await LoadVideoFileAsync(file);
            else if (subExts.Contains(ext))
                LoadExternalSubtitle(file);
        }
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
        _videoPath = path;
        HeroMovieTitle.Text = Path.GetFileName(path);
        MediaInfoText.Text = "Probing video streams & extracting preview frame...";
        OpenFolderBtn.Visibility = Visibility.Collapsed;

        AutoSuggestOutputPath();

        // Auto-match subtitle in same folder
        string baseNoExt = Path.Combine(Path.GetDirectoryName(path) ?? "", Path.GetFileNameWithoutExtension(path));
        foreach (string ext in new[] { ".srt", ".ass", ".vtt", ".ssa" })
        {
            if (File.Exists(baseNoExt + ext))
            {
                LoadExternalSubtitle(baseNoExt + ext);
                AppendLog($"Auto-matched subtitle: {Path.GetFileName(baseNoExt + ext)}");
                break;
            }
        }

        if (!_hwInfo.HasFfmpeg)
        {
            MediaInfoText.Text = "Video loaded — Click '⬇ Install FFmpeg' in the top bar first.";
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

            SubSourceCombo.ItemsSource = options;
            SubSourceCombo.SelectedIndex = string.IsNullOrEmpty(_externalSubPath) && _currentMedia.SubtitleTracks.Count > 0 ? 1 : 0;

            AppendLog($"Loaded: {Path.GetFileName(path)} ({MediaInfoText.Text})");
            UpdateDockSummary();

            // Extract real movie frame (~18% in so it skips opening studios/black screens)
            _previewTimestampSec = Math.Max(5, _currentMedia.DurationSec * 0.18);
            await RefreshPreviewFrameAsync(_previewTimestampSec);
        }
        catch (Exception ex)
        {
            MediaInfoText.Text = "Failed to probe video file.";
            AppendLog($"Probe error: {ex.Message}");
        }
    }

    private async Task RefreshPreviewFrameAsync(double sec)
    {
        if (_currentMedia == null || string.IsNullOrEmpty(_videoPath)) return;

        _frameCts?.Cancel();
        _frameCts = new CancellationTokenSource();
        var token = _frameCts.Token;

        double clamped = Math.Clamp(sec, 0, Math.Max(0, _currentMedia.DurationSec - 2));
        _previewTimestampSec = clamped;
        PreviewFrameTimeText.Text = $"Scene @ {TimeSpan.FromSeconds(clamped):hh\\:mm\\:ss}";

        byte[]? jpg = await _engine.ExtractPreviewFrameAsync(_videoPath, clamped, token);
        if (token.IsCancellationRequested || jpg == null) return;

        var bmp = BytesToBitmap(jpg);
        if (bmp != null)
        {
            PreviewFrameImage.Source = bmp;
            HeroThumbImage.Source = bmp;
            HeroThumbPlaceholder.Visibility = Visibility.Collapsed;
        }
    }

    private static BitmapImage? BytesToBitmap(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    private async void PrevScene_Click(object sender, RoutedEventArgs e) => await RefreshPreviewFrameAsync(_previewTimestampSec - 300);
    private async void NextScene_Click(object sender, RoutedEventArgs e) => await RefreshPreviewFrameAsync(_previewTimestampSec + 300);

    private async void RandomScene_Click(object sender, RoutedEventArgs e)
    {
        if (_currentMedia == null || _currentMedia.DurationSec < 10) return;
        double min = _currentMedia.DurationSec * 0.08;
        double max = _currentMedia.DurationSec * 0.88;
        double target = min + _rng.NextDouble() * (max - min);
        await RefreshPreviewFrameAsync(target);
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
        _externalSubPath = path;
        SubPathText.Text = path;
        if (SubSourceCombo.Items.Count > 0)
            SubSourceCombo.SelectedIndex = 0;
        UpdateDockSummary();
    }

    private void SubSourceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isReady) return;
        bool isExt = SubSourceCombo.SelectedItem is not SubtitleSourceOption opt || opt.IsExternal;
        ExternalSubRow.Visibility = isExt ? Visibility.Visible : Visibility.Collapsed;
        UpdateDockSummary();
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

        PreviewSubText.FontFamily = new FontFamily(fontName);
        PreviewSubText.FontSize = Math.Max(12, fontPx * (360.0 / 1080.0) * 1.15);
        PreviewSubText.FontWeight = BoldCheck.IsChecked == true ? FontWeights.Bold : FontWeights.Normal;

        try
        {
            string hex = ColorCustomBox.Text.Trim();
            if (!hex.StartsWith('#')) hex = "#" + hex;
            if (hex.Length == 7)
                PreviewSubText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        }
        catch { }

        double scaledMargin = Math.Max(12, marginPx * (360.0 / 1080.0));
        PreviewBoxBorder.VerticalAlignment = topPos ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        PreviewBoxBorder.Margin = topPos ? new Thickness(28, scaledMargin, 28, 0) : new Thickness(28, 0, 28, scaledMargin);
        PreviewBoxBorder.Background = outlineMode == "Box"
            ? new SolidColorBrush(Color.FromArgb(190, 0, 0, 0))
            : Brushes.Transparent;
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
            string clipPath = await _engine.BurnPreviewClipAsync(cfg, logProg, _activeCts.Token);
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
            var res = MessageBox.Show("A burn job is currently running. Stop all AMD workers and exit?",
                "Cancel Active Burn?", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (res != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
            _activeCts?.Cancel();
            _engine.CancelAllProcesses();
        }
    }
}
