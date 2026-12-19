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
    public double DisplayAspectRatio { get; init; } = 16.0 / 9.0;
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

public sealed class AutoSubSyncInfo
{
    public bool IsInstalled { get; init; }
    public string CliPath { get; init; } = "";
    public string Version { get; init; } = "";
    public string SourceLabel { get; init; } = "";
    public bool HasInstallerRuntime { get; init; }
    public string InstallerHint { get; init; } = "";
}

public sealed class AutoSubSyncRequest
{
    public string VideoPath { get; init; } = "";
    public string SubtitlePath { get; init; } = "";
    public string OutputPath { get; init; } = "";
    public string Engine { get; init; } = "ffsubsync"; // ffsubsync | alass | autosubsync | lapse
    public bool UseEmbeddedReference { get; init; }
    public bool IsExtractedEmbeddedTrack { get; init; }
    public string? FfmpegPath { get; init; }
}

public sealed class AutoSubSyncResult
{
    public bool Ok { get; init; }
    public string OutputPath { get; init; } = "";
    public string ToolUsed { get; init; } = "";
    public string Message { get; init; } = "";
    public int ElapsedMs { get; init; }
    public bool NeedsReview { get; init; }
    public bool Cancelled { get; init; }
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

public sealed class SubtitleAssStyle
{
    public string Name { get; init; } = "Default";
    public string FontName { get; init; } = "Arial";
    public double FontSize { get; init; } = 56;
    public string PrimaryHexColor { get; init; } = "#FFFFFF";
    public byte PrimaryAlpha { get; init; } = 0x00;
    public string OutlineHexColor { get; init; } = "#000000";
    public byte OutlineAlpha { get; init; } = 0x00;
    public string BackHexColor { get; init; } = "#000000";
    public byte BackAlpha { get; init; } = 0x80;
    public bool Bold { get; init; } = true;
    public bool Italic { get; init; }
    public int BorderStyle { get; init; } = 1; // 1=Outline+Shadow, 3=Opaque box
    public double Outline { get; init; } = 2.0;
    public double Shadow { get; init; } = 1.0;
    public int Alignment { get; init; } = 2;   // Numpad 1-9
    public double MarginV { get; init; } = 20;
}

public sealed class SubtitleCue
{
    public double StartSec { get; init; }
    public double EndSec { get; init; }
    public string Text { get; init; } = "";
    public bool IsItalic { get; init; }
    public bool IsBold { get; init; }
    public int? AlignmentOverride { get; init; }
    public SubtitleAssStyle? AssStyle { get; init; }
}

public sealed class SubtitleDocument
{
    public List<SubtitleCue> Cues { get; init; } = new();
    public int PlayResX { get; init; } = 1920;
    public int PlayResY { get; init; } = 1080;
    public bool IsAssSource { get; init; }
    public string SourceLabel { get; init; } = "";

    public List<SubtitleCue> GetActiveCues(double videoTimeSec, int syncOffsetMs)
    {
        if (Cues.Count == 0) return new List<SubtitleCue>();
        double offsetSec = syncOffsetMs / 1000.0;
        double effectiveTime = videoTimeSec - offsetSec;

        // Cues are sorted by StartSec; scan active range cleanly
        var active = new List<SubtitleCue>();
        for (int i = 0; i < Cues.Count; i++)
        {
            var cue = Cues[i];
            if (cue.StartSec > effectiveTime)
                break;
            if (cue.EndSec >= effectiveTime)
                active.Add(cue);
        }
        return active;
    }

    public double? FindFirstCueAtOrAfter(double minVideoTimeSec, int syncOffsetMs)
    {
        double offsetSec = syncOffsetMs / 1000.0;
        foreach (var cue in Cues)
        {
            double start = cue.StartSec + offsetSec;
            double end = cue.EndSec + offsetSec;
            if (end >= minVideoTimeSec && start >= 0)
                return Math.Max(0, start + Math.Min(0.4, (end - start) * 0.25));
        }
        return null;
    }

    public double? FindPrevCueTime(double videoTimeSec, int syncOffsetMs)
    {
        double offsetSec = syncOffsetMs / 1000.0;
        double effectiveTime = videoTimeSec - offsetSec;

        // If currently inside a subtitle cue, step before it so Prev Line never loops on the same line
        double cutoff = effectiveTime - 0.1;
        for (int i = 0; i < Cues.Count; i++)
        {
            var c = Cues[i];
            if (c.StartSec > effectiveTime) break;
            if (c.EndSec >= effectiveTime && c.StartSec - 0.05 < cutoff)
                cutoff = c.StartSec - 0.05;
        }

        for (int i = Cues.Count - 1; i >= 0; i--)
        {
            var c = Cues[i];
            if (c.StartSec < cutoff)
            {
                double start = c.StartSec + offsetSec;
                if (start >= 0)
                {
                    double mid = Math.Min(0.35, Math.Max(0, (c.EndSec - c.StartSec) * 0.25));
                    return start + mid;
                }
            }
        }
        return null;
    }

    public double? FindNextCueTime(double videoTimeSec, int syncOffsetMs)
    {
        double offsetSec = syncOffsetMs / 1000.0;
        double effectiveTime = videoTimeSec - offsetSec;
        for (int i = 0; i < Cues.Count; i++)
        {
            var c = Cues[i];
            if (c.StartSec > effectiveTime + 0.05)
            {
                double start = c.StartSec + offsetSec;
                if (start >= 0)
                {
                    double mid = Math.Min(0.35, Math.Max(0, (c.EndSec - c.StartSec) * 0.25));
                    return start + mid;
                }
            }
        }
        return null;
    }

    public double? FindRandomCueTime(double minSec, double maxSec, int syncOffsetMs, Random rng)
    {
        double offsetSec = syncOffsetMs / 1000.0;
        var candidates = new List<SubtitleCue>();
        foreach (var cue in Cues)
        {
            double start = cue.StartSec + offsetSec;
            if (start >= minSec && start <= maxSec)
                candidates.Add(cue);
        }
        if (candidates.Count == 0)
        {
            if (Cues.Count == 0) return null;
            candidates = Cues;
        }
        var chosen = candidates[rng.Next(candidates.Count)];
        double mid = Math.Min(0.4, Math.Max(0, (chosen.EndSec - chosen.StartSec) * 0.3));
        return Math.Max(0, chosen.StartSec + offsetSec + mid);
    }
}
