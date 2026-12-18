using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace HyperBurnAMD;

public sealed class SubtitleTrackInfo
{
    public int TrackIndex { get; init; }
    public int StreamIndex { get; init; }
    public string Codec { get; init; } = "";
    public string Language { get; init; } = "und";
    public string Title { get; init; } = "";
    public bool IsBitmap { get; init; }

    public string DisplayName =>
        $"Embedded #{TrackIndex + 1} [{Language.ToUpperInvariant()}] {(string.IsNullOrWhiteSpace(Title) ? Codec : $"{Title} ({Codec})")}" +
        (IsBitmap ? " • Bitmap" : "");
}

public sealed class SubtitleSourceOption
{
    public bool IsExternal { get; init; }
    public SubtitleTrackInfo? EmbeddedTrack { get; init; }
    public string DisplayName { get; init; } = "";

    // Ensures WPF ComboBox always renders the friendly label instead of class name
    public override string ToString() => DisplayName;
}

public sealed class MediaInfo
{
    public string FilePath { get; init; } = "";
    public int Width { get; init; } = 1920;
    public int Height { get; init; } = 1080;
    public double Fps { get; init; } = 24.0;
    public double DurationSec { get; init; }
    public string VideoCodec { get; init; } = "unknown";
    public string PixelFormat { get; init; } = "yuv420p";
    public string? ColorPrimaries { get; init; }
    public string? ColorTrc { get; init; }
    public string? ColorSpace { get; init; }
    public List<string> AudioCodecs { get; init; } = new();
    public bool IsAudioMp4Compatible { get; init; } = true;
    public List<SubtitleTrackInfo> SubtitleTracks { get; init; } = new();
}

public sealed class SubtitleStyleOptions
{
    public string FontName { get; init; } = "Arial";
    public int FontSize { get; init; } = 56;
    public string PrimaryHexColor { get; init; } = "#FFFFFF";
    public string OutlineStyle { get; init; } = "Outline"; // Outline | Box | Shadow | OriginalAss
    public bool Bold { get; init; } = true;
    public bool TopPosition { get; init; }
    public int MarginV { get; init; } = 56;
    public int SyncOffsetMs { get; init; }
}

public sealed class BurnJobConfig
{
    public string VideoPath { get; init; } = "";
    public string OutputPath { get; init; } = "";
    public string TempRootDir { get; init; } = "";
    public bool UseEmbeddedSubtitle { get; init; }
    public string? ExternalSubtitlePath { get; init; }
    public SubtitleTrackInfo? EmbeddedTrack { get; init; }
    public string Encoder { get; init; } = "h264_amf";       // h264_amf | hevc_amf | av1_amf | libx264
    public string QualityPreset { get; init; } = "speed";    // speed | balanced | quality
    public int QpValue { get; init; } = 22;
    public int WorkerCount { get; init; } = 4;
    public string DecodeMode { get; init; } = "auto";        // auto | d3d11va | cpu
    public bool DisableBFrames { get; init; } = true;
    public bool DirectAudioCopy { get; init; } = true;
    public bool Mp4FastStart { get; init; }
    public SubtitleStyleOptions Style { get; init; } = new();
    public MediaInfo Media { get; init; } = new();
}

public sealed class GpuHardwareInfo
{
    public string GpuName { get; init; } = "Unknown GPU";
    public bool IsAmdDetected { get; init; }
    public bool HasFfmpeg { get; init; }
    public bool HasH264Amf { get; init; }
    public bool HasHevcAmf { get; init; }
    public bool HasAv1Amf { get; init; }
    public string FfmpegPath { get; init; } = "";
    public string FfprobePath { get; init; } = "";
}

public sealed class WorkerTelemetry
{
    public int WorkerSlot { get; init; }
    public string Label { get; init; } = "";
    public double ProgressPercent { get; init; }
    public double CurrentFps { get; init; }
}

public sealed class BurnProgressSnapshot
{
    public string StageName { get; init; } = "";
    public double OverallPercent { get; init; }
    public double AggregateFps { get; init; }
    public double SpeedMultiplier { get; init; }
    public TimeSpan Elapsed { get; init; }
    public TimeSpan? Eta { get; init; }
    public List<WorkerTelemetry> Workers { get; init; } = new();
    public string? LogLine { get; init; }
}

public sealed class WorkerViewModel : INotifyPropertyChanged
{
    private string _label = "Standby";
    private double _percent;
    private string _fpsText = "0 fps";

    public int SlotNumber { get; init; }
    public string Header => $"VCN #{SlotNumber}";

    public string Label
    {
        get => _label;
        set { if (_label != value) { _label = value; OnPropertyChanged(); } }
    }

    public double Percent
    {
        get => _percent;
        set { if (Math.Abs(_percent - value) > 0.05) { _percent = value; OnPropertyChanged(); } }
    }

    public string FpsText
    {
        get => _fpsText;
        set { if (_fpsText != value) { _fpsText = value; OnPropertyChanged(); } }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
