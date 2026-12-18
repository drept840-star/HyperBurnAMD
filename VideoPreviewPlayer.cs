using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace HyperBurnAMD;

/// <summary>
/// Lightweight, zero-dependency live video preview player backed by an FFmpeg rawvideo pipe
/// rendered into a triple-buffered WPF WriteableBitmap. Works on every container/codec FFmpeg supports
/// (MKV, HEVC 10-bit, AV1, MP4, AVI, TS, etc.) with fast seeking and real-time clock pacing.
/// </summary>
public sealed class VideoPreviewPlayer : IDisposable
{
    private const int MaxPreviewWidth = 960;
    private const int MaxPreviewHeight = 540;
    private const double MaxPlaybackFps = 30.0;

    private readonly Dispatcher _dispatcher;
    private readonly object _procLock = new();

    private string _ffmpegPath = "";
    private string _videoPath = "";
    private int _renderWidth = 960;
    private int _renderHeight = 540;
    private double _sourceFps = 24.0;
    private double _playbackFps = 24.0;
    private double _durationSec;
    private bool _hasAudio = true;
    private int? _bitmapSubtitleTrackIndex;
    private bool _isMuted;
    private float _volume = 1.0f;

    private CancellationTokenSource? _activeCts;
    private Process? _activeProc;
    private AudioPreviewPlayer? _activeAudio;
    private Task? _activeAudioTask;
    private long _sessionGen;

    private bool _needsFirstFrameNotify;
    private bool _disposed;

    public WriteableBitmap? Bitmap { get; private set; }
    public int RenderWidth => _renderWidth;
    public int RenderHeight => _renderHeight;
    public bool IsPlaying { get; private set; }
    public double CurrentTimeSec { get; private set; }
    public bool HasMedia => !string.IsNullOrEmpty(_ffmpegPath) && !string.IsNullOrEmpty(_videoPath) && File.Exists(_videoPath);

    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            _isMuted = value;
            AudioPreviewPlayer? audio;
            lock (_procLock) audio = _activeAudio;
            if (audio != null) audio.IsMuted = value;
        }
    }

    public float Volume
    {
        get => _volume;
        set
        {
            _volume = Math.Clamp(value, 0f, 1f);
            AudioPreviewPlayer? audio;
            lock (_procLock) audio = _activeAudio;
            if (audio != null) audio.Volume = _volume;
        }
    }

    public event Action<WriteableBitmap>? FirstFrameReady;
    public event Action<double>? PositionChanged;
    public event Action<bool>? PlayStateChanged;
    public event Action<string>? ErrorOccurred;

    public VideoPreviewPlayer(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
    }

    public void Configure(
        string ffmpegPath, string videoPath,
        int srcWidth, int srcHeight, double fps, double durationSec,
        double displayAspectRatio = 0, int? bitmapSubtitleTrackIndex = null, bool hasAudio = true)
    {
        StopInternal(notifyPaused: true);

        _ffmpegPath = ffmpegPath;
        _videoPath = videoPath;
        _sourceFps = fps > 1.0 && fps < 240.0 ? fps : 24.0;
        _playbackFps = Math.Min(_sourceFps, MaxPlaybackFps);
        _durationSec = Math.Max(0, durationSec);
        _hasAudio = hasAudio;
        _bitmapSubtitleTrackIndex = bitmapSubtitleTrackIndex;
        CurrentTimeSec = 0;

        double dar = displayAspectRatio > 0.1
            ? displayAspectRatio
            : (srcWidth > 0 && srcHeight > 0 ? (double)srcWidth / srcHeight : 16.0 / 9.0);

        (_renderWidth, _renderHeight) = ComputePreviewSize(dar);
        _needsFirstFrameNotify = true;
    }

    public void Clear()
    {
        StopInternal(notifyPaused: true);
        _videoPath = "";
        _bitmapSubtitleTrackIndex = null;
        _needsFirstFrameNotify = false;
        CurrentTimeSec = 0;
        Bitmap = null;
    }

    public void SetBitmapSubtitleTrack(int? bitmapSubtitleTrackIndex)
    {
        _bitmapSubtitleTrackIndex = bitmapSubtitleTrackIndex;
    }

    public void Pause()
    {
        StopInternal(notifyPaused: true);
    }

    public async Task SeekFrameAsync(double timestampSec)
    {
        if (_disposed || !HasMedia) return;

        double clamped = Math.Clamp(timestampSec, 0, Math.Max(0, _durationSec - 0.1));
        var (gen, ct) = BeginSession(isPlaying: false);

        CurrentTimeSec = clamped;
        RaisePositionChanged(clamped);

        int w = _renderWidth;
        int h = _renderHeight;
        int frameBytes = w * h * 4;
        string ffmpeg = _ffmpegPath;
        string video = _videoPath;
        int? bitmapSubIdx = _bitmapSubtitleTrackIndex;

        try
        {
            await Task.Run(async () =>
            {
                var args = BuildFfmpegArgs(video, clamped, w, h, bitmapSubIdx, singleFrame: true, capFps: false);
                using var proc = StartFfmpeg(ffmpeg, args);
                if (proc == null) return;
                RegisterProcess(proc, gen);

                var errSb = new StringBuilder();
                var errTask = DrainStderrAsync(proc, errSb);

                try
                {
                    byte[] target = new byte[frameBytes];
                    bool got = await ReadExactAsync(proc.StandardOutput.BaseStream, target, frameBytes, ct).ConfigureAwait(false);
                    if (got && !ct.IsCancellationRequested)
                    {
                        QueueSingleFrameToUi(gen, w, h, clamped, target);
                    }

                    // Let FFmpeg exit cleanly after 1 frame
                    if (!proc.HasExited)
                    {
                        try { await proc.WaitForExitAsync(ct).ConfigureAwait(false); }
                        catch (OperationCanceledException) { KillProcessSafe(proc); }
                    }
                    await errTask.ConfigureAwait(false);

                    if (!got && !ct.IsCancellationRequested && proc.ExitCode != 0)
                        RaiseError(SummarizeError(errSb));
                }
                finally
                {
                    UnregisterProcess(proc);
                    KillProcessSafe(proc);
                }
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (IsCurrentGen(gen))
                RaiseError(ex.Message);
        }
    }

    public async Task PlayAsync(double startSec)
    {
        if (_disposed || !HasMedia) return;

        double clamped = Math.Clamp(startSec, 0, Math.Max(0, _durationSec - 0.1));
        var (gen, ct) = BeginSession(isPlaying: true);

        CurrentTimeSec = clamped;
        RaisePositionChanged(clamped);

        int w = _renderWidth;
        int h = _renderHeight;
        int frameBytes = w * h * 4;
        string ffmpeg = _ffmpegPath;
        string video = _videoPath;
        int? bitmapSubIdx = _bitmapSubtitleTrackIndex;
        bool needFpsCap = _sourceFps > MaxPlaybackFps + 0.5;
        double frameInterval = 1.0 / _playbackFps;
        double maxDur = _durationSec;
        bool useAudio = _hasAudio;

        AudioPreviewPlayer? sessionAudio = null;
        Task? audioTask = null;
        if (useAudio)
        {
            sessionAudio = new AudioPreviewPlayer { IsMuted = _isMuted, Volume = _volume };
            lock (_procLock)
            {
                if (IsCurrentGen(gen))
                {
                    _activeAudio = sessionAudio;
                    audioTask = sessionAudio.RunAsync(ffmpeg, video, clamped, ct);
                    _activeAudioTask = audioTask;
                }
            }
        }

        try
        {
            await Task.Run(async () =>
            {
                var args = BuildFfmpegArgs(video, clamped, w, h, bitmapSubIdx, singleFrame: false, capFps: needFpsCap);
                using var proc = StartFfmpeg(ffmpeg, args);
                if (proc == null) return;
                RegisterProcess(proc, gen);

                var errSb = new StringBuilder();
                var errTask = DrainStderrAsync(proc, errSb);

                try
                {
                    var stdout = proc.StandardOutput.BaseStream;
                    byte[] localRead = new byte[frameBytes];
                    byte[] localReady = new byte[frameBytes];
                    byte[] localUi = new byte[frameBytes];
                    object localSwapLock = new();
                    bool localUiQueued = false;
                    double localReadyTime = 0;

                    Stopwatch? fallbackClock = null;
                    double fallbackAnchorSec = 0;
                    double lastClockSec = 0;
                    bool syncedToAudio = false;
                    long frameIndex = 0;
                    bool gotAnyFrame = false;

                    while (!ct.IsCancellationRequested)
                    {
                        bool got = await ReadExactAsync(stdout, localRead, frameBytes, ct).ConfigureAwait(false);
                        if (!got) break;

                        // Wait briefly on frame 0 so audio playback and frame 0 start tightly in sync
                        if (!gotAnyFrame && sessionAudio != null && audioTask != null)
                        {
                            var syncWaitSw = Stopwatch.StartNew();
                            while (!ct.IsCancellationRequested && !sessionAudio.HasStarted &&
                                   !audioTask.IsCompleted && syncWaitSw.ElapsedMilliseconds < 500)
                            {
                                await Task.Delay(10, ct).ConfigureAwait(false);
                            }
                        }

                        double GetClockSeconds()
                        {
                            if (sessionAudio != null && sessionAudio.HasStarted && sessionAudio.IsActive)
                            {
                                syncedToAudio = true;
                                fallbackClock = null;
                                lastClockSec = sessionAudio.PlayedSeconds;
                                return lastClockSec;
                            }
                            if (fallbackClock == null)
                            {
                                fallbackAnchorSec = syncedToAudio ? lastClockSec : 0;
                                fallbackClock = Stopwatch.StartNew();
                            }
                            lastClockSec = fallbackAnchorSec + fallbackClock.Elapsed.TotalSeconds;
                            return lastClockSec;
                        }

                        double framePtsOffset = frameIndex * frameInterval;
                        double frameTimeSec = maxDur > 0
                            ? Math.Min(maxDur, clamped + framePtsOffset)
                            : clamped + framePtsOffset;

                        double waitSec = framePtsOffset - GetClockSeconds();
                        while (waitSec > 0.004 && !ct.IsCancellationRequested)
                        {
                            await Task.Delay(TimeSpan.FromSeconds(Math.Min(waitSec, 0.04)), ct).ConfigureAwait(false);
                            waitSec = framePtsOffset - GetClockSeconds();
                        }

                        // Skip UI blit only when significantly behind clock to catch up smoothly
                        bool dropVisual = waitSec < -0.18 && (frameIndex % 2 == 1);
                        if (!dropVisual && !ct.IsCancellationRequested)
                        {
                            bool dispatch;
                            lock (localSwapLock)
                            {
                                (localRead, localReady) = (localReady, localRead);
                                localReadyTime = frameTimeSec;
                                dispatch = !localUiQueued;
                                localUiQueued = true;
                            }

                            if (dispatch)
                            {
                                _ = _dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
                                {
                                    byte[] buf;
                                    double t;
                                    lock (localSwapLock)
                                    {
                                        localUiQueued = false;
                                        if (!IsCurrentGen(gen)) return;
                                        (localReady, localUi) = (localUi, localReady);
                                        buf = localUi;
                                        t = localReadyTime;
                                    }
                                    BlitFrameToBitmap(w, h, t, buf);
                                });
                            }
                        }

                        gotAnyFrame = true;
                        frameIndex++;
                    }

                    if (!ct.IsCancellationRequested)
                    {
                        try { await proc.WaitForExitAsync(ct).ConfigureAwait(false); } catch { }
                        await errTask.ConfigureAwait(false);

                        if (!gotAnyFrame && proc.ExitCode != 0)
                            RaiseError(SummarizeError(errSb));
                    }
                }
                finally
                {
                    UnregisterProcess(proc);
                    KillProcessSafe(proc);
                }
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (IsCurrentGen(gen))
                RaiseError(ex.Message);
        }
        finally
        {
            sessionAudio?.KillActiveProcess();
            if (IsCurrentGen(gen))
                StopInternal(notifyPaused: true);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Task? audioTask;
        lock (_procLock) audioTask = _activeAudioTask;
        StopInternal(notifyPaused: false);
        try { audioTask?.Wait(500); } catch { }
    }

    private (long gen, CancellationToken ct) BeginSession(bool isPlaying)
    {
        long gen;
        CancellationTokenSource cts;
        Process? oldProc;
        AudioPreviewPlayer? oldAudio;
        CancellationTokenSource? oldCts;

        lock (_procLock)
        {
            oldCts = _activeCts;
            oldProc = _activeProc;
            oldAudio = _activeAudio;
            _activeProc = null;
            _activeAudio = null;

            cts = new CancellationTokenSource();
            _activeCts = cts;
            gen = Interlocked.Increment(ref _sessionGen);
        }

        try { oldCts?.Cancel(); } catch { }
        oldAudio?.KillActiveProcess();
        KillProcessSafe(oldProc);

        bool stateChanged = IsPlaying != isPlaying;
        IsPlaying = isPlaying;
        if (stateChanged)
        {
            _ = _dispatcher.BeginInvoke(() =>
            {
                if (IsCurrentGen(gen))
                    PlayStateChanged?.Invoke(isPlaying);
            });
        }

        return (gen, cts.Token);
    }

    private void StopInternal(bool notifyPaused)
    {
        Process? oldProc;
        AudioPreviewPlayer? oldAudio;
        CancellationTokenSource? oldCts;

        lock (_procLock)
        {
            Interlocked.Increment(ref _sessionGen);
            oldCts = _activeCts;
            _activeCts = null;
            oldProc = _activeProc;
            _activeProc = null;
            oldAudio = _activeAudio;
            _activeAudio = null;
        }

        try { oldCts?.Cancel(); } catch { }
        oldAudio?.KillActiveProcess();
        KillProcessSafe(oldProc);

        bool wasPlaying = IsPlaying;
        IsPlaying = false;
        if (notifyPaused && wasPlaying)
        {
            if (_dispatcher.CheckAccess())
                PlayStateChanged?.Invoke(false);
            else
                _ = _dispatcher.BeginInvoke(() => PlayStateChanged?.Invoke(false));
        }
    }

    private bool IsCurrentGen(long gen) => Interlocked.Read(ref _sessionGen) == gen;

    private void RegisterProcess(Process proc, long gen)
    {
        bool killNow = false;
        lock (_procLock)
        {
            if (IsCurrentGen(gen))
                _activeProc = proc;
            else
                killNow = true;
        }
        if (killNow)
            KillProcessSafe(proc);
    }

    private void UnregisterProcess(Process proc)
    {
        lock (_procLock)
        {
            if (ReferenceEquals(_activeProc, proc))
                _activeProc = null;
        }
    }

    private void QueueSingleFrameToUi(long gen, int w, int h, double timeSec, byte[] pixels)
    {
        _ = _dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            if (!IsCurrentGen(gen)) return;
            BlitFrameToBitmap(w, h, timeSec, pixels);
        });
    }

    private void BlitFrameToBitmap(int w, int h, double timeSec, byte[] pixels)
    {
        if (pixels.Length < w * h * 4) return;

        bool createdNew = false;
        if (Bitmap == null || Bitmap.PixelWidth != w || Bitmap.PixelHeight != h)
        {
            Bitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
            createdNew = true;
        }

        Bitmap.WritePixels(new Int32Rect(0, 0, w, h), pixels, w * 4, 0);
        CurrentTimeSec = timeSec;

        if (createdNew || _needsFirstFrameNotify)
        {
            _needsFirstFrameNotify = false;
            FirstFrameReady?.Invoke(Bitmap);
        }

        PositionChanged?.Invoke(timeSec);
    }

    private void RaisePositionChanged(double timeSec)
    {
        if (_dispatcher.CheckAccess())
            PositionChanged?.Invoke(timeSec);
        else
            _dispatcher.BeginInvoke(() => PositionChanged?.Invoke(timeSec));
    }

    private void RaiseError(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        _dispatcher.BeginInvoke(() => ErrorOccurred?.Invoke(message));
    }

    private List<string> BuildFfmpegArgs(
        string videoPath, double startSec, int w, int h,
        int? bitmapSubIdx, bool singleFrame, bool capFps)
    {
        var args = new List<string>
        {
            "-nostdin", "-hide_banner", "-loglevel", "error",
            "-ss", Math.Max(0, startSec).ToString("0.###", CultureInfo.InvariantCulture),
            "-i", videoPath
        };

        if (singleFrame)
        {
            args.Add("-frames:v");
            args.Add("1");
        }

        string fpsFilter = capFps ? $",fps={MaxPlaybackFps.ToString("0", CultureInfo.InvariantCulture)}" : "";

        if (bitmapSubIdx.HasValue)
        {
            args.Add("-filter_complex");
            args.Add($"[0:v][0:s:{bitmapSubIdx.Value}]overlay=eof_action=pass,scale={w}:{h},setsar=1{fpsFilter},format=bgra[vout]");
            args.Add("-map");
            args.Add("[vout]");
        }
        else
        {
            args.Add("-an");
            args.Add("-sn");
            args.Add("-vf");
            args.Add($"scale={w}:{h},setsar=1{fpsFilter},format=bgra");
        }

        args.Add("-f");
        args.Add("rawvideo");
        args.Add("-pix_fmt");
        args.Add("bgra");
        args.Add("pipe:1");
        return args;
    }

    private static (int w, int h) ComputePreviewSize(double dar)
    {
        if (dar <= 0.1 || double.IsNaN(dar) || double.IsInfinity(dar))
            dar = 16.0 / 9.0;

        double maxRatio = (double)MaxPreviewWidth / MaxPreviewHeight;
        int w, h;
        if (dar >= maxRatio)
        {
            w = MaxPreviewWidth;
            h = (int)Math.Round(MaxPreviewWidth / dar);
        }
        else
        {
            h = MaxPreviewHeight;
            w = (int)Math.Round(MaxPreviewHeight * dar);
        }

        w = Math.Max(2, (w / 2) * 2);
        h = Math.Max(2, (h / 2) * 2);
        return (w, h);
    }

    private static Process? StartFfmpeg(string ffmpegPath, List<string> args)
    {
        var psi = new ProcessStartInfo(ffmpegPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string a in args)
            psi.ArgumentList.Add(a);

        return Process.Start(psi);
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
    {
        int offset = 0;
        while (offset < count)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), ct).ConfigureAwait(false);
            if (read == 0)
                return false;
            offset += read;
        }
        return true;
    }

    private static async Task DrainStderrAsync(Process proc, StringBuilder sb)
    {
        try
        {
            char[] buf = new char[512];
            int n;
            while ((n = await proc.StandardError.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false)) > 0)
            {
                if (sb.Length < 1024)
                    sb.Append(buf, 0, Math.Min(n, 1024 - sb.Length));
            }
        }
        catch { }
    }

    private static void KillProcessSafe(Process? proc)
    {
        if (proc == null) return;
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch { }
    }

    private static string SummarizeError(StringBuilder sb)
    {
        string text = sb.ToString().Trim();
        if (string.IsNullOrEmpty(text)) return "FFmpeg could not decode a preview frame.";
        string firstLine = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? text;
        return firstLine.Length > 180 ? firstLine[..180] + "..." : firstLine;
    }
}
