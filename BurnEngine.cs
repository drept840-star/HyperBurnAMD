using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace HyperBurnAMD;

public sealed class BurnEngine
{
    private const string FfmpegEssentialsUrl = "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip";
    private const uint COPY_FILE_NO_BUFFERING = 0x00001000;
    private const uint PROGRESS_CONTINUE = 0;
    private const uint PROGRESS_CANCEL = 1;

    private delegate uint CopyProgressRoutine(
        long totalFileSize, long totalBytesTransferred,
        long streamSize, long streamBytesTransferred,
        uint dwStreamNumber, uint dwCallbackReason,
        IntPtr hSourceFile, IntPtr hDestinationFile, IntPtr lpData);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CopyFileEx(
        string lpExistingFileName,
        string lpNewFileName,
        CopyProgressRoutine? lpProgressRoutine,
        IntPtr lpData,
        ref int pbCancel,
        uint dwCopyFlags);

    private readonly ConcurrentDictionary<int, Process> _activeProcesses = new();

    public string FfmpegPath { get; private set; } = "";
    public string FfprobePath { get; private set; } = "";

    private sealed record ChunkDescriptor(int Index, string RawFileName, string BurnedFileName, double StartSec, double EndSec)
    {
        public double DurationSec => Math.Max(0.1, EndSec - StartSec);
    }

    private sealed record FfmpegProgressInfo(double Fps, double OutTimeSec, long TotalSizeBytes, double SpeedX);

    private sealed class WorkerState
    {
        public string Label = "Queued";
        public double Percent;
        public double CurrentFps;
    }

    public void CancelAllProcesses()
    {
        foreach (var kv in _activeProcesses)
        {
            try
            {
                if (!kv.Value.HasExited)
                    kv.Value.Kill(entireProcessTree: true);
            }
            catch { }
        }
        _activeProcesses.Clear();
    }

    public static DriveInfo? TryGetDriveInfo(string path)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrWhiteSpace(root)) return null;
            var di = new DriveInfo(root);
            return di.IsReady ? di : null;
        }
        catch { return null; }
    }

    public async Task<GpuHardwareInfo> DetectHardwareAsync()
    {
        string gpuName = await QueryWindowsGpuNameAsync();
        bool isAmd = gpuName.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
                     gpuName.Contains("Radeon", StringComparison.OrdinalIgnoreCase);

        (FfmpegPath, FfprobePath) = LocateFfmpegBinaries();
        bool hasFfmpeg = !string.IsNullOrEmpty(FfmpegPath) && !string.IsNullOrEmpty(FfprobePath);

        bool hasH264Amf = false, hasHevcAmf = false, hasAv1Amf = false;
        if (hasFfmpeg)
        {
            string encoders = await RunCaptureStdoutAsync(FfmpegPath, new[] { "-hide_banner", "-encoders" }, CancellationToken.None);
            hasH264Amf = encoders.Contains("h264_amf", StringComparison.OrdinalIgnoreCase);
            hasHevcAmf = encoders.Contains("hevc_amf", StringComparison.OrdinalIgnoreCase);
            hasAv1Amf = encoders.Contains("av1_amf", StringComparison.OrdinalIgnoreCase);
        }

        return new GpuHardwareInfo
        {
            GpuName = gpuName,
            IsAmdDetected = isAmd,
            HasFfmpeg = hasFfmpeg,
            HasH264Amf = hasH264Amf,
            HasHevcAmf = hasHevcAmf,
            HasAv1Amf = hasAv1Amf,
            FfmpegPath = FfmpegPath,
            FfprobePath = FfprobePath
        };
    }

    public async Task<byte[]?> ExtractPreviewFrameAsync(string videoPath, double timestampSec, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(FfmpegPath) || !File.Exists(videoPath))
            return null;

        try
        {
            var psi = new ProcessStartInfo(FfmpegPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-nostdin");
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-loglevel"); psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-ss"); psi.ArgumentList.Add(Math.Max(0, timestampSec).ToString("0.###", CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("-i"); psi.ArgumentList.Add(videoPath);
            psi.ArgumentList.Add("-frames:v"); psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("-vf"); psi.ArgumentList.Add("scale=960:-2");
            psi.ArgumentList.Add("-q:v"); psi.ArgumentList.Add("3");
            psi.ArgumentList.Add("-f"); psi.ArgumentList.Add("image2pipe");
            psi.ArgumentList.Add("-vcodec"); psi.ArgumentList.Add("mjpeg");
            psi.ArgumentList.Add("pipe:1");

            using var proc = Process.Start(psi);
            if (proc == null) return null;

            using var ms = new MemoryStream();
            var copyTask = proc.StandardOutput.BaseStream.CopyToAsync(ms, ct);
            var errTask = proc.StandardError.ReadToEndAsync(ct);
            await Task.WhenAll(copyTask, errTask, proc.WaitForExitAsync(ct));

            return proc.ExitCode == 0 && ms.Length > 256 ? ms.ToArray() : null;
        }
        catch { return null; }
    }

    public async Task DownloadFfmpegAsync(IProgress<(double percent, string status)> progress, CancellationToken ct)
    {
        string binDir = Path.Combine(AppContext.BaseDirectory, "bin");
        Directory.CreateDirectory(binDir);
        string zipPath = Path.Combine(binDir, "ffmpeg_download.zip");

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("HyperBurnAMD/2.2");

        progress.Report((0, "Connecting to gyan.dev FFmpeg mirror..."));
        using var resp = await http.GetAsync(FfmpegEssentialsUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        long? totalBytes = resp.Content.Headers.ContentLength;
        await using (var remote = await resp.Content.ReadAsStreamAsync(ct))
        await using (var local = File.Create(zipPath))
        {
            byte[] buffer = new byte[81920];
            long readTotal = 0;
            int read;
            while ((read = await remote.ReadAsync(buffer, ct)) > 0)
            {
                await local.WriteAsync(buffer.AsMemory(0, read), ct);
                readTotal += read;
                if (totalBytes is > 0)
                {
                    double pct = (double)readTotal / totalBytes.Value * 85.0;
                    progress.Report((pct, string.Create(CultureInfo.InvariantCulture,
                        $"Downloading FFmpeg... {readTotal / 1048576.0:0.0} / {totalBytes.Value / 1048576.0:0.0} MB")));
                }
            }
        }

        progress.Report((90, "Extracting ffmpeg.exe & ffprobe.exe..."));
        await Task.Run(() =>
        {
            using var archive = ZipFile.OpenRead(zipPath);
            foreach (var entry in archive.Entries)
            {
                if (entry.Name.Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase) ||
                    entry.Name.Equals("ffprobe.exe", StringComparison.OrdinalIgnoreCase))
                {
                    entry.ExtractToFile(Path.Combine(binDir, entry.Name), overwrite: true);
                }
            }
        }, ct);

        try { File.Delete(zipPath); } catch { }
        (FfmpegPath, FfprobePath) = LocateFfmpegBinaries();
        progress.Report((100, "FFmpeg ready!"));
    }

    public async Task<MediaInfo> ProbeMediaAsync(string videoPath, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(FfprobePath))
            throw new InvalidOperationException("ffprobe.exe not found. Click 'Install FFmpeg' in the top bar.");

        string json = await RunCaptureStdoutAsync(FfprobePath, new[]
        {
            "-v", "error", "-print_format", "json", "-show_format", "-show_streams", videoPath
        }, ct);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        double duration = 0;
        if (root.TryGetProperty("format", out var fmt) && fmt.TryGetProperty("duration", out var durEl))
            double.TryParse(durEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out duration);

        int width = 1920, height = 1080;
        double fps = 24.0;
        double dar = 0;
        string vCodec = "unknown", pixFmt = "yuv420p";
        string? cPrim = null, cTrc = null, cSpace = null;
        var audioCodecs = new List<string>();
        var subTracks = new List<SubtitleTrackInfo>();
        int subCounter = 0;

        if (root.TryGetProperty("streams", out var streams))
        {
            foreach (var s in streams.EnumerateArray())
            {
                string type = s.TryGetProperty("codec_type", out var ctEl) ? ctEl.GetString() ?? "" : "";
                string codec = s.TryGetProperty("codec_name", out var cnEl) ? cnEl.GetString() ?? "" : "";

                if (type == "video" && vCodec == "unknown")
                {
                    vCodec = codec;
                    if (s.TryGetProperty("width", out var wEl)) width = wEl.GetInt32();
                    if (s.TryGetProperty("height", out var hEl)) height = hEl.GetInt32();
                    if (s.TryGetProperty("display_aspect_ratio", out var darEl))
                        dar = ParseAspectRatio(darEl.GetString());
                    if (s.TryGetProperty("pix_fmt", out var pfEl)) pixFmt = pfEl.GetString() ?? "yuv420p";
                    if (s.TryGetProperty("color_primaries", out var cpEl)) cPrim = CleanColorTag(cpEl.GetString());
                    if (s.TryGetProperty("color_transfer", out var trEl)) cTrc = CleanColorTag(trEl.GetString());
                    if (s.TryGetProperty("color_space", out var csEl)) cSpace = CleanColorTag(csEl.GetString());

                    string? rateStr = s.TryGetProperty("avg_frame_rate", out var afr) ? afr.GetString() : null;
                    if (string.IsNullOrWhiteSpace(rateStr) || rateStr == "0/0")
                        rateStr = s.TryGetProperty("r_frame_rate", out var rfr) ? rfr.GetString() : null;
                    fps = ParseFraction(rateStr, 24.0);

                    if (duration <= 0 && s.TryGetProperty("duration", out var sdEl))
                        double.TryParse(sdEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out duration);
                }
                else if (type == "audio")
                {
                    audioCodecs.Add(codec);
                }
                else if (type == "subtitle")
                {
                    int streamIndex = s.TryGetProperty("index", out var idxEl) ? idxEl.GetInt32() : subCounter;
                    string lang = "und", title = "";
                    if (s.TryGetProperty("tags", out var tags))
                    {
                        if (tags.TryGetProperty("language", out var lEl)) lang = lEl.GetString() ?? "und";
                        if (tags.TryGetProperty("title", out var tEl)) title = tEl.GetString() ?? "";
                    }

                    bool isBitmap = codec.Contains("pgs", StringComparison.OrdinalIgnoreCase) ||
                                    codec.Contains("dvd", StringComparison.OrdinalIgnoreCase) ||
                                    codec.Contains("dvb", StringComparison.OrdinalIgnoreCase) ||
                                    codec.Contains("xsub", StringComparison.OrdinalIgnoreCase);

                    subTracks.Add(new SubtitleTrackInfo
                    {
                        TrackIndex = subCounter++,
                        StreamIndex = streamIndex,
                        Codec = codec,
                        Language = lang,
                        Title = title,
                        IsBitmap = isBitmap
                    });
                }
            }
        }

        string[] mp4Safe = { "aac", "mp3", "ac3", "eac3", "alac", "opus" };
        bool mp4Ok = audioCodecs.Count == 0 || audioCodecs.All(c => mp4Safe.Contains(c, StringComparer.OrdinalIgnoreCase));

        return new MediaInfo
        {
            FilePath = videoPath,
            Width = width,
            Height = height,
            DisplayAspectRatio = dar > 0.1 ? dar : (height > 0 ? (double)width / height : 16.0 / 9.0),
            Fps = fps,
            DurationSec = duration,
            VideoCodec = vCodec,
            PixelFormat = pixFmt,
            ColorPrimaries = cPrim,
            ColorTrc = cTrc,
            ColorSpace = cSpace,
            AudioCodecs = audioCodecs,
            IsAudioMp4Compatible = mp4Ok,
            SubtitleTracks = subTracks
        };
    }

    public async Task<string> BurnPreviewClipAsync(
        BurnJobConfig cfg, IProgress<string> log, CancellationToken ct, double? preferredStartSec = null)
    {
        string workDir = CreateSessionDir(cfg.TempRootDir, "preview");
        string previewOut = Path.Combine(workDir, "HyperBurn_15s_Preview.mkv");

        bool isBitmap = cfg.UseEmbeddedSubtitle && cfg.EmbeddedTrack?.IsBitmap == true;
        double maxStart = Math.Max(0, cfg.Media.DurationSec - 16);
        double seekSec = preferredStartSec.HasValue
            ? Math.Clamp(preferredStartSec.Value, 0, maxStart)
            : Math.Min(Math.Max(0, cfg.Media.DurationSec * 0.12), maxStart);

        string? subFileName = null;
        if (!isBitmap)
        {
            log.Report("Preparing styled subtitle sample...");
            string masterAss = await SubtitleProcessor.PrepareMasterAssAsync(FfmpegPath, cfg, workDir, ct);
            if (!preferredStartSec.HasValue)
            {
                double? firstCue = SubtitleProcessor.FindFirstDialogueTimestamp(masterAss, cfg.Style.SyncOffsetMs);
                if (firstCue.HasValue && firstCue.Value + 15 < cfg.Media.DurationSec)
                    seekSec = Math.Max(0, firstCue.Value - 1.0);
            }

            subFileName = "preview_sub.ass";
            SubtitleProcessor.WriteChunkAss(masterAss, Path.Combine(workDir, subFileName), seekSec, seekSec + 16.0, false, cfg.Style.SyncOffsetMs);
        }

        log.Report($"Encoding 15s test clip at {TimeSpan.FromSeconds(seekSec):hh\\:mm\\:ss} using {cfg.Encoder}...");
        var args = new List<string> { "-y", "-nostdin", "-hide_banner", "-loglevel", "error", "-nostats", "-progress", "pipe:1" };
        AppendDecodeArgs(args, cfg, threadsPerWorker: Math.Max(2, Environment.ProcessorCount / 2));

        args.Add("-ss"); args.Add(seekSec.ToString("0.###", CultureInfo.InvariantCulture));
        args.Add("-t"); args.Add("15");
        args.Add("-i"); args.Add(cfg.VideoPath);

        if (isBitmap && cfg.EmbeddedTrack != null)
        {
            args.Add("-filter_complex");
            args.Add($"[0:v][0:s:{cfg.EmbeddedTrack.TrackIndex}]overlay=eof_action=pass,format={GetTargetPixFmt(cfg)}[vout]");
            args.Add("-map"); args.Add("[vout]");
            args.Add("-map"); args.Add("0:a:0?");
        }
        else
        {
            args.Add("-map"); args.Add("0:v:0");
            args.Add("-map"); args.Add("0:a:0?");
            args.Add("-vf"); args.Add($"ass={subFileName},format={GetTargetPixFmt(cfg)}");
        }

        AppendEncoderArgs(args, cfg);
        args.Add("-c:a"); args.Add("copy");
        args.Add(previewOut);

        var sw = Stopwatch.StartNew();
        double lastFps = 0;
        await RunFfmpegWithProgressAsync(args, workDir, p => { if (p.Fps > 0) lastFps = p.Fps; }, null, ct);
        sw.Stop();

        log.Report(string.Create(CultureInfo.InvariantCulture,
            $"15s Preview complete in {sw.Elapsed.TotalSeconds:0.0}s (Single-worker speed: ~{lastFps:0} FPS)."));
        return previewOut;
    }

    public async Task BurnFullMovieAsync(BurnJobConfig cfg, IProgress<BurnProgressSnapshot> progress, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(FfmpegPath))
            throw new InvalidOperationException("ffmpeg.exe not found.");

        string workDir = CreateSessionDir(cfg.TempRootDir, "job");
        var totalSw = Stopwatch.StartNew();

        try
        {
            bool isBitmap = cfg.UseEmbeddedSubtitle && cfg.EmbeddedTrack?.IsBitmap == true;
            bool useSinglePass = isBitmap || cfg.WorkerCount <= 1 || cfg.Media.DurationSec < 90.0;

            if (useSinglePass)
            {
                await RunSinglePassBurnAsync(cfg, workDir, isBitmap, totalSw, progress, ct);
                return;
            }

            // =========================================================================
            // PHASE 0: Prepare Styled Master ASS Subtitle File
            // =========================================================================
            progress.Report(new BurnProgressSnapshot
            {
                StageName = "Preparing Subtitles...",
                OverallPercent = 1,
                Elapsed = totalSw.Elapsed,
                LogLine = "Normalizing subtitle encoding & applying styles..."
            });

            string masterAssPath = await SubtitleProcessor.PrepareMasterAssAsync(FfmpegPath, cfg, workDir, ct);

            // =========================================================================
            // PHASE 1: Single-Pass Keyframe Split + Sequential Audio Pre-Extraction
            // =========================================================================
            int targetChunkCount = Math.Clamp(cfg.WorkerCount * 3, cfg.WorkerCount, 24);
            double chunkDurationSec = Math.Max(45.0, cfg.Media.DurationSec / targetChunkCount);
            bool hasAudio = cfg.Media.AudioCodecs.Count > 0;
            string audioMkaPath = Path.Combine(workDir, "audio.mka");

            progress.Report(new BurnProgressSnapshot
            {
                StageName = "Phase 1/3 • Keyframe Split & Audio Pre-Extract",
                OverallPercent = 2,
                Elapsed = totalSw.Elapsed,
                LogLine = string.Create(CultureInfo.InvariantCulture,
                    $"Splitting video on keyframes (~{chunkDurationSec / 60.0:0.0} min/chunk) + extracting audio in 1 pass...")
            });

            string csvPath = Path.Combine(workDir, "chunks.csv");
            var splitArgs = new List<string>
            {
                "-y", "-nostdin", "-hide_banner", "-loglevel", "error", "-nostats", "-progress", "pipe:1",
                "-i", cfg.VideoPath,
                "-map", "0:v:0",
                "-c:v", "copy",
                "-an", "-sn",
                "-f", "segment",
                "-segment_time", chunkDurationSec.ToString("0.###", CultureInfo.InvariantCulture),
                "-reset_timestamps", "1",
                "-segment_list", "chunks.csv",
                "-segment_list_type", "csv",
                "raw_%03d.mkv"
            };

            if (hasAudio)
            {
                splitArgs.Add("-map"); splitArgs.Add("0:a");
                splitArgs.Add("-map_chapters"); splitArgs.Add("0");
                splitArgs.Add("-map_metadata"); splitArgs.Add("0");
                splitArgs.Add("-c:a"); splitArgs.Add("copy");
                splitArgs.Add("-avoid_negative_ts"); splitArgs.Add("make_zero");
                splitArgs.Add("-vn"); splitArgs.Add("-sn");
                splitArgs.Add("audio.mka");
            }

            await RunFfmpegWithProgressAsync(splitArgs, workDir, p =>
            {
                double splitPct = cfg.Media.DurationSec > 0 ? Math.Clamp(p.OutTimeSec / cfg.Media.DurationSec, 0, 1) : 0;
                progress.Report(new BurnProgressSnapshot
                {
                    StageName = "Phase 1/3 • Keyframe Split & Audio Pre-Extract",
                    OverallPercent = 2.0 + splitPct * 4.0,
                    Elapsed = totalSw.Elapsed
                });
            }, null, ct);

            List<ChunkDescriptor> chunks = ParseChunksCsv(csvPath, workDir);
            if (chunks.Count <= 1)
            {
                await RunSinglePassBurnAsync(cfg, workDir, false, totalSw, progress, ct);
                return;
            }

            // =========================================================================
            // PHASE 2: Parallel Multi-Worker AMD VCN Burn Pool
            // =========================================================================
            int activeWorkers = Math.Min(cfg.WorkerCount, chunks.Count);
            int threadsPerWorker = Math.Max(2, Environment.ProcessorCount / activeWorkers);
            double totalChunkDuration = chunks.Sum(c => c.DurationSec);

            var workerStates = Enumerable.Range(0, activeWorkers).Select(_ => new WorkerState()).ToArray();
            var freeSlots = new ConcurrentQueue<int>(Enumerable.Range(0, activeWorkers));
            var chunkProcessedSec = new double[chunks.Count];
            var phase2Sw = Stopwatch.StartNew();

            progress.Report(new BurnProgressSnapshot
            {
                StageName = $"Phase 2/3 • Parallel AMD Burn ({activeWorkers}× VCN Workers)",
                OverallPercent = 6,
                Elapsed = totalSw.Elapsed,
                LogLine = string.Create(CultureInfo.InvariantCulture,
                    $"Split into {chunks.Count} chunks in {totalSw.Elapsed.TotalSeconds:0.0}s. Launching {activeWorkers}× {cfg.Encoder} workers...")
            });

            using var tickerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var tickerTask = Task.Run(async () =>
            {
                while (!tickerCts.Token.IsCancellationRequested)
                {
                    await Task.Delay(250, tickerCts.Token).ConfigureAwait(false);
                    double doneSec = chunkProcessedSec.Sum();
                    double burnFrac = totalChunkDuration > 0 ? Math.Clamp(doneSec / totalChunkDuration, 0, 1) : 0;
                    double aggFps = workerStates.Sum(w => w.CurrentFps);
                    double speedX = phase2Sw.Elapsed.TotalSeconds > 1.2 ? doneSec / phase2Sw.Elapsed.TotalSeconds : 0;
                    TimeSpan? eta = speedX > 0.1
                        ? TimeSpan.FromSeconds(Math.Max(0, (totalChunkDuration - doneSec) / speedX) + 5.0)
                        : null;

                    var telemetry = workerStates.Select((w, i) => new WorkerTelemetry
                    {
                        WorkerSlot = i + 1,
                        Label = w.Label,
                        ProgressPercent = w.Percent,
                        CurrentFps = w.CurrentFps
                    }).ToList();

                    progress.Report(new BurnProgressSnapshot
                    {
                        StageName = $"Phase 2/3 • Parallel AMD Burn ({activeWorkers}× VCN Workers)",
                        OverallPercent = 6.0 + burnFrac * 86.0,
                        AggregateFps = aggFps,
                        SpeedMultiplier = speedX,
                        Elapsed = totalSw.Elapsed,
                        Eta = eta,
                        Workers = telemetry
                    });
                }
            }, tickerCts.Token);

            using var sem = new SemaphoreSlim(activeWorkers, activeWorkers);
            var tasks = chunks.Select(async chunk =>
            {
                await sem.WaitAsync(ct);
                if (!freeSlots.TryDequeue(out int slot)) slot = 0;

                try
                {
                    bool isLast = chunk.Index == chunks.Count - 1;
                    string subName = $"sub_{chunk.Index:000}.ass";
                    int cueCount = SubtitleProcessor.WriteChunkAss(
                        masterAssPath, Path.Combine(workDir, subName),
                        chunk.StartSec, chunk.EndSec, isLast, cfg.Style.SyncOffsetMs);

                    string modeTag = cueCount == 0 ? "FastPath" : $"{cueCount} lines";
                    workerStates[slot].Label = $"Chunk {chunk.Index + 1}/{chunks.Count} · {modeTag}";
                    workerStates[slot].Percent = 0;
                    workerStates[slot].CurrentFps = 0;

                    var args = new List<string>
                    {
                        "-y", "-nostdin", "-hide_banner", "-loglevel", "error", "-nostats", "-progress", "pipe:1"
                    };
                    AppendDecodeArgs(args, cfg, threadsPerWorker);
                    args.Add("-i"); args.Add(chunk.RawFileName);
                    args.Add("-an"); args.Add("-sn");

                    if (cueCount > 0)
                    {
                        args.Add("-vf"); args.Add($"ass={subName},format={GetTargetPixFmt(cfg)}");
                    }
                    else
                    {
                        args.Add("-vf"); args.Add($"format={GetTargetPixFmt(cfg)}");
                    }

                    AppendEncoderArgs(args, cfg);
                    args.Add("-fps_mode"); args.Add("passthrough");
                    args.Add(chunk.BurnedFileName);

                    await RunFfmpegWithProgressAsync(args, workDir, p =>
                    {
                        double clamped = Math.Min(p.OutTimeSec, chunk.DurationSec);
                        chunkProcessedSec[chunk.Index] = clamped;
                        workerStates[slot].CurrentFps = p.Fps;
                        workerStates[slot].Percent = Math.Clamp(clamped / chunk.DurationSec * 100.0, 0, 100);
                    }, null, ct);

                    chunkProcessedSec[chunk.Index] = chunk.DurationSec;
                    workerStates[slot].Percent = 100;
                    workerStates[slot].CurrentFps = 0;
                    workerStates[slot].Label = $"Chunk {chunk.Index + 1}/{chunks.Count} Done ✓";

                    try { File.Delete(Path.Combine(workDir, chunk.RawFileName)); } catch { }
                }
                finally
                {
                    freeSlots.Enqueue(slot);
                    sem.Release();
                }
            }).ToArray();

            await Task.WhenAll(tasks);
            tickerCts.Cancel();
            try { await tickerTask; } catch (OperationCanceledException) { }

            double burnAvgSpeed = phase2Sw.Elapsed.TotalSeconds > 0 ? totalChunkDuration / phase2Sw.Elapsed.TotalSeconds : 0;

            // =========================================================================
            // PHASE 3A: Fast Local NVMe Remux (NEVER write tiny packets straight to USB!)
            // =========================================================================
            long burnedVideoBytes = chunks.Sum(c =>
            {
                string p = Path.Combine(workDir, c.BurnedFileName);
                return File.Exists(p) ? new FileInfo(p).Length : 0L;
            });
            bool useExtractedAudio = File.Exists(audioMkaPath) && new FileInfo(audioMkaPath).Length > 0;
            long audioBytes = useExtractedAudio ? new FileInfo(audioMkaPath).Length : 0L;
            double expectedTotalGb = (burnedVideoBytes + audioBytes) / 1073741824.0;

            var doneWorkers = Enumerable.Range(1, activeWorkers)
                .Select(slot => new WorkerTelemetry { WorkerSlot = slot, Label = "Completed ✓", ProgressPercent = 100, CurrentFps = 0 })
                .ToList();

            string outExt = Path.GetExtension(cfg.OutputPath);
            if (string.IsNullOrWhiteSpace(outExt)) outExt = ".mp4";
            string localMergedPath = Path.Combine(workDir, "final_local" + outExt);

            progress.Report(new BurnProgressSnapshot
            {
                StageName = string.Create(CultureInfo.InvariantCulture, $"Phase 3A • Local SSD Remux (0.00 / {expectedTotalGb:0.00} GB)"),
                OverallPercent = 92.5,
                SpeedMultiplier = burnAvgSpeed,
                Elapsed = totalSw.Elapsed,
                Workers = doneWorkers,
                LogLine = string.Create(CultureInfo.InvariantCulture,
                    $"Burn finished at {burnAvgSpeed:0.0}x ({burnedVideoBytes / 1073741824.0:0.00} GB video). Remuxing locally on fast SSD...")
            });

            string concatListPath = Path.Combine(workDir, "concat_list.txt");
            var concatSb = new StringBuilder();
            foreach (var c in chunks)
                concatSb.AppendLine($"file '{c.BurnedFileName}'");
            await File.WriteAllTextAsync(concatListPath, concatSb.ToString(), new UTF8Encoding(false), ct);

            var remuxArgs = new List<string>
            {
                "-y", "-nostdin", "-hide_banner", "-loglevel", "warning", "-nostats", "-progress", "pipe:1"
            };

            // Preserve small real video-start offsets (<10s) so A/V stays in sync
            double initialOffset = chunks[0].StartSec;
            if (Math.Abs(initialOffset) > 0.01 && Math.Abs(initialOffset) < 10.0)
            {
                remuxArgs.Add("-itsoffset");
                remuxArgs.Add(initialOffset.ToString("0.######", CultureInfo.InvariantCulture));
            }

            remuxArgs.Add("-f"); remuxArgs.Add("concat");
            remuxArgs.Add("-safe"); remuxArgs.Add("0");
            remuxArgs.Add("-i"); remuxArgs.Add("concat_list.txt");

            if (useExtractedAudio)
            {
                remuxArgs.Add("-i"); remuxArgs.Add("audio.mka");
                remuxArgs.Add("-map"); remuxArgs.Add("0:v:0");
                remuxArgs.Add("-map"); remuxArgs.Add("1:a?");
                remuxArgs.Add("-map_chapters"); remuxArgs.Add("1");
                remuxArgs.Add("-map_metadata"); remuxArgs.Add("1");
            }
            else if (hasAudio)
            {
                remuxArgs.Add("-vn"); remuxArgs.Add("-sn");
                remuxArgs.Add("-i"); remuxArgs.Add(cfg.VideoPath);
                remuxArgs.Add("-map"); remuxArgs.Add("0:v:0");
                remuxArgs.Add("-map"); remuxArgs.Add("1:a?");
                remuxArgs.Add("-map_chapters"); remuxArgs.Add("1");
                remuxArgs.Add("-map_metadata"); remuxArgs.Add("1");
            }
            else
            {
                // Silent source: still preserve chapters/metadata (header-only read of the original)
                remuxArgs.Add("-vn"); remuxArgs.Add("-sn");
                remuxArgs.Add("-i"); remuxArgs.Add(cfg.VideoPath);
                remuxArgs.Add("-map"); remuxArgs.Add("0:v:0");
                remuxArgs.Add("-map_chapters"); remuxArgs.Add("1");
                remuxArgs.Add("-map_metadata"); remuxArgs.Add("1");
            }

            remuxArgs.Add("-c:v"); remuxArgs.Add("copy");
            if (useExtractedAudio || hasAudio)
                AppendAudioExportArgs(remuxArgs, cfg);
            remuxArgs.Add(localMergedPath);

            int loggedWarnings = 0;
            var remuxSw = Stopwatch.StartNew();
            await RunFfmpegWithProgressAsync(remuxArgs, workDir, p =>
            {
                double frac = cfg.Media.DurationSec > 0 ? Math.Clamp(p.OutTimeSec / cfg.Media.DurationSec, 0, 1) : 0;
                double writtenGb = p.TotalSizeBytes / 1073741824.0;
                double mbPerSec = remuxSw.Elapsed.TotalSeconds > 0.2
                    ? (p.TotalSizeBytes / 1048576.0) / remuxSw.Elapsed.TotalSeconds
                    : 0;
                double remuxSpeed = p.SpeedX > 0 ? p.SpeedX : (remuxSw.Elapsed.TotalSeconds > 0.3 ? p.OutTimeSec / remuxSw.Elapsed.TotalSeconds : 0);
                double copyFps = remuxSw.Elapsed.TotalSeconds > 0.2 ? (p.OutTimeSec * cfg.Media.Fps) / remuxSw.Elapsed.TotalSeconds : 0;

                progress.Report(new BurnProgressSnapshot
                {
                    StageName = string.Create(CultureInfo.InvariantCulture,
                        $"Phase 3A • Local SSD Remux ({writtenGb:0.00} / {expectedTotalGb:0.00} GB · {mbPerSec:0} MB/s)"),
                    OverallPercent = 92.5 + frac * 3.5,
                    AggregateFps = copyFps,
                    SpeedMultiplier = remuxSpeed,
                    Elapsed = totalSw.Elapsed
                });
            },
            warnLine =>
            {
                if (loggedWarnings < 4 && !string.IsNullOrWhiteSpace(warnLine))
                {
                    loggedWarnings++;
                    progress.Report(new BurnProgressSnapshot
                    {
                        StageName = "Phase 3A • Local SSD Remux",
                        OverallPercent = 93,
                        Elapsed = totalSw.Elapsed,
                        LogLine = $"[FFmpeg] {warnLine}"
                    });
                }
            }, ct);
            remuxSw.Stop();

            // Free burned chunk temp files right away before copying
            foreach (var c in chunks)
                try { File.Delete(Path.Combine(workDir, c.BurnedFileName)); } catch { }

            // =========================================================================
            // PHASE 3B: Direct Unbuffered DMA Transfer to USB / Destination Drive
            // =========================================================================
            await FinalizeOutputFileAsync(localMergedPath, cfg.OutputPath, remuxSw.Elapsed, totalSw, cfg.Media.DurationSec, progress, ct);
        }
        finally
        {
            try { if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    private async Task FinalizeOutputFileAsync(
        string localMergedPath, string finalOutputPath, TimeSpan remuxElapsed,
        Stopwatch totalSw, double movieDurationSec, IProgress<BurnProgressSnapshot> progress, CancellationToken ct)
    {
        long finalBytes = new FileInfo(localMergedPath).Length;
        double finalGb = finalBytes / 1073741824.0;
        double remuxMbSec = remuxElapsed.TotalSeconds > 0.05 ? (finalGb * 1024.0) / remuxElapsed.TotalSeconds : 0;

        string destDir = Path.GetDirectoryName(Path.GetFullPath(finalOutputPath))!;
        Directory.CreateDirectory(destDir);

        var destDrive = TryGetDriveInfo(finalOutputPath);
        bool isUsb = destDrive?.DriveType == DriveType.Removable;
        string driveTag = destDrive != null ? $"{destDrive.Name} ({destDrive.DriveFormat})" : Path.GetPathRoot(finalOutputPath) ?? "Target";

        // FAT32 4 GB limit & Free Space Rescue Guard (NEVER lose a finished movie!)
        if (destDrive != null)
        {
            bool exceedsFat32 = destDrive.DriveFormat.Equals("FAT32", StringComparison.OrdinalIgnoreCase) && finalBytes >= 4_294_967_295L;
            bool lowSpace = destDrive.AvailableFreeSpace < finalBytes + 16 * 1048576L;

            if (exceedsFat32 || lowSpace)
            {
                string rescueDir = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
                Directory.CreateDirectory(rescueDir);
                string rescuePath = Path.Combine(rescueDir, Path.GetFileName(finalOutputPath));
                File.Move(localMergedPath, rescuePath, overwrite: true);

                string reason = exceedsFat32
                    ? $"Drive {driveTag} is FAT32 (4.0 GB max file size), and your movie is {finalGb:0.00} GB."
                    : $"Drive {driveTag} only has {destDrive.AvailableFreeSpace / 1073741824.0:0.00} GB free, but movie is {finalGb:0.00} GB.";

                throw new InvalidOperationException(
                    $"{reason}\n\nGood news — your finished movie was NOT lost! It was rescued to:\n{rescuePath}\n\n" +
                    "Tip: Use the 'TV / USB Fast' preset (~1.2 GB files) or format your USB stick as exFAT.");
            }
        }

        bool sameDrive = string.Equals(
            Path.GetPathRoot(Path.GetFullPath(localMergedPath)),
            Path.GetPathRoot(Path.GetFullPath(finalOutputPath)),
            StringComparison.OrdinalIgnoreCase);

        var transferSw = Stopwatch.StartNew();
        double finalCopyMbps = 0;

        if (sameDrive)
        {
            File.Move(localMergedPath, finalOutputPath, overwrite: true);
        }
        else
        {
            string label = isUsb ? $"USB Stick {driveTag}" : driveTag;
            progress.Report(new BurnProgressSnapshot
            {
                StageName = string.Create(CultureInfo.InvariantCulture, $"Phase 3B • Direct DMA Write to {label} (0.00 / {finalGb:0.00} GB)"),
                OverallPercent = 96.0,
                Elapsed = totalSw.Elapsed,
                LogLine = string.Create(CultureInfo.InvariantCulture,
                    $"Local SSD remux done in {remuxElapsed.TotalSeconds:0.0}s ({remuxMbSec:0} MB/s)! Streaming {finalGb:0.00} GB directly to {label}...")
            });

            await CopyFileDirectDmaAsync(localMergedPath, finalOutputPath, (copied, total, mbps) =>
            {
                finalCopyMbps = mbps;
                double frac = total > 0 ? (double)copied / total : 1.0;
                TimeSpan? copyEta = mbps > 0.2 ? TimeSpan.FromSeconds(((total - copied) / 1048576.0) / mbps) : null;
                progress.Report(new BurnProgressSnapshot
                {
                    StageName = string.Create(CultureInfo.InvariantCulture,
                        $"Phase 3B • Writing to {label} ({copied / 1073741824.0:0.00} / {total / 1073741824.0:0.00} GB · {mbps:0.0} MB/s)"),
                    OverallPercent = 96.0 + frac * 4.0,
                    Elapsed = totalSw.Elapsed,
                    Eta = copyEta
                });
            }, ct);
        }
        transferSw.Stop();

        totalSw.Stop();
        double overallX = totalSw.Elapsed.TotalSeconds > 0 ? movieDurationSec / totalSw.Elapsed.TotalSeconds : 0;
        double avgCopyMbps = transferSw.Elapsed.TotalSeconds > 0.05 ? (finalBytes / 1048576.0) / transferSw.Elapsed.TotalSeconds : finalCopyMbps;

        string exportSummary = sameDrive
            ? string.Create(CultureInfo.InvariantCulture, $"Remux {remuxElapsed.TotalSeconds:0.0}s + Instant Move")
            : string.Create(CultureInfo.InvariantCulture, $"Remux {remuxElapsed.TotalSeconds:0.0}s + Write {transferSw.Elapsed.TotalSeconds:0.0}s @ {avgCopyMbps:0.0} MB/s");

        string usbHint = isUsb && avgCopyMbps > 0 && avgCopyMbps < 15.0
            ? " [USB hardware write speed capped under 15 MB/s — try a blue/red USB 3.0 port or 'TV / USB Fast' preset!]"
            : "";

        progress.Report(new BurnProgressSnapshot
        {
            StageName = string.Create(CultureInfo.InvariantCulture, $"COMPLETE! ({finalGb:0.00} GB · {exportSummary})"),
            OverallPercent = 100,
            SpeedMultiplier = overallX,
            Elapsed = totalSw.Elapsed,
            Eta = TimeSpan.Zero,
            LogLine = string.Create(CultureInfo.InvariantCulture,
                $"DONE in {totalSw.Elapsed:hh\\:mm\\:ss} ({overallX:0.0}x realtime | {exportSummary} | {finalGb:0.00} GB) → {finalOutputPath}{usbHint}")
        });
    }

    /// <summary>
    /// Uses Win32 CopyFileEx with COPY_FILE_NO_BUFFERING for direct aligned sequential DMA writes
    /// to USB sticks (zero FAT32 zero-filling, zero fake 99% RAM-cache hangs, max physical USB speed).
    /// </summary>
    private static Task CopyFileDirectDmaAsync(
        string sourcePath, string destPath, Action<long, long, double> onProgress, CancellationToken ct)
    {
        return Task.Run(() =>
        {
            int cancelFlag = 0;
            using var reg = ct.Register(() => Interlocked.Exchange(ref cancelFlag, 1));
            var sw = Stopwatch.StartNew();
            long lastReportMs = -500;

            CopyProgressRoutine callback = (totalSize, transferred, _, _, _, _, _, _, _) =>
            {
                if (ct.IsCancellationRequested) return PROGRESS_CANCEL;

                long nowMs = sw.ElapsedMilliseconds;
                if (nowMs - lastReportMs >= 200 || transferred >= totalSize)
                {
                    lastReportMs = nowMs;
                    double mbps = sw.Elapsed.TotalSeconds > 0.1 ? (transferred / 1048576.0) / sw.Elapsed.TotalSeconds : 0;
                    onProgress(transferred, totalSize, mbps);
                }
                return PROGRESS_CONTINUE;
            };

            bool ok = CopyFileEx(sourcePath, destPath, callback, IntPtr.Zero, ref cancelFlag, COPY_FILE_NO_BUFFERING);
            GC.KeepAlive(callback);

            if (!ok && !ct.IsCancellationRequested)
            {
                // Fallback to standard kernel CopyFileEx if target doesn't allow NO_BUFFERING
                sw.Restart();
                lastReportMs = -500;
                ok = CopyFileEx(sourcePath, destPath, callback, IntPtr.Zero, ref cancelFlag, 0);
                GC.KeepAlive(callback);
            }

            if (ct.IsCancellationRequested)
                throw new OperationCanceledException(ct);

            if (!ok)
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }, ct);
    }

    private async Task RunSinglePassBurnAsync(
        BurnJobConfig cfg, string workDir, bool isBitmap, Stopwatch totalSw,
        IProgress<BurnProgressSnapshot> progress, CancellationToken ct)
    {
        string? subFileName = null;
        if (!isBitmap)
        {
            string master = await SubtitleProcessor.PrepareMasterAssAsync(FfmpegPath, cfg, workDir, ct);
            subFileName = "single_sub.ass";
            SubtitleProcessor.WriteChunkAss(master, Path.Combine(workDir, subFileName), 0, double.MaxValue, true, cfg.Style.SyncOffsetMs);
        }

        string outExt = Path.GetExtension(cfg.OutputPath);
        if (string.IsNullOrWhiteSpace(outExt)) outExt = ".mp4";
        string localOut = Path.Combine(workDir, "single_local" + outExt);

        var args = new List<string>
        {
            "-y", "-nostdin", "-hide_banner", "-loglevel", "error", "-nostats", "-progress", "pipe:1"
        };
        AppendDecodeArgs(args, cfg, threadsPerWorker: Environment.ProcessorCount);
        args.Add("-i"); args.Add(cfg.VideoPath);

        if (isBitmap && cfg.EmbeddedTrack != null)
        {
            args.Add("-filter_complex");
            args.Add($"[0:v][0:s:{cfg.EmbeddedTrack.TrackIndex}]overlay=eof_action=pass,format={GetTargetPixFmt(cfg)}[vout]");
            args.Add("-map"); args.Add("[vout]");
            args.Add("-map"); args.Add("0:a?");
        }
        else
        {
            args.Add("-map"); args.Add("0:v:0");
            args.Add("-map"); args.Add("0:a?");
            args.Add("-vf"); args.Add($"ass={subFileName},format={GetTargetPixFmt(cfg)}");
        }

        args.Add("-map_chapters"); args.Add("0");
        args.Add("-map_metadata"); args.Add("0");
        AppendEncoderArgs(args, cfg);
        AppendAudioExportArgs(args, cfg);
        args.Add(localOut);

        progress.Report(new BurnProgressSnapshot
        {
            StageName = isBitmap ? "Burning Bitmap Subtitles (AMD VCN)" : "Direct Single-Pass AMD Burn",
            OverallPercent = 1,
            Elapsed = totalSw.Elapsed,
            LogLine = $"Starting direct encode using {cfg.Encoder}..."
        });

        await RunFfmpegWithProgressAsync(args, workDir, p =>
        {
            double pct = cfg.Media.DurationSec > 0 ? Math.Clamp(p.OutTimeSec / cfg.Media.DurationSec * 95.0, 0, 95.0) : 0;
            double speedX = totalSw.Elapsed.TotalSeconds > 1.0 ? p.OutTimeSec / totalSw.Elapsed.TotalSeconds : 0;
            TimeSpan? eta = speedX > 0.1 ? TimeSpan.FromSeconds(Math.Max(0, (cfg.Media.DurationSec - p.OutTimeSec) / speedX)) : null;

            progress.Report(new BurnProgressSnapshot
            {
                StageName = isBitmap ? "Burning Bitmap Subtitles (AMD VCN)" : "Direct Single-Pass AMD Burn",
                OverallPercent = pct,
                AggregateFps = p.Fps,
                SpeedMultiplier = speedX,
                Elapsed = totalSw.Elapsed,
                Eta = eta,
                Workers = new List<WorkerTelemetry>
                {
                    new() { WorkerSlot = 1, Label = "Direct Stream", ProgressPercent = pct, CurrentFps = p.Fps }
                }
            });
        }, null, ct);

        await FinalizeOutputFileAsync(localOut, cfg.OutputPath, TimeSpan.Zero, totalSw, cfg.Media.DurationSec, progress, ct);
    }

    private static void AppendDecodeArgs(List<string> args, BurnJobConfig cfg, int threadsPerWorker)
    {
        bool autoUseHw = cfg.Media.Width >= 2560 ||
                         cfg.Media.PixelFormat.Contains("10", StringComparison.OrdinalIgnoreCase) ||
                         cfg.Media.VideoCodec.Equals("av1", StringComparison.OrdinalIgnoreCase);

        bool useD3d11 = cfg.DecodeMode == "d3d11va" || (cfg.DecodeMode == "auto" && autoUseHw);
        if (useD3d11)
        {
            args.Add("-hwaccel"); args.Add("d3d11va");
        }
        else
        {
            args.Add("-threads"); args.Add(threadsPerWorker.ToString(CultureInfo.InvariantCulture));
        }
    }

    private static string GetTargetPixFmt(BurnJobConfig cfg) =>
        cfg.Encoder == "libx264" ? "yuv420p" : "nv12";

    private static void AppendEncoderArgs(List<string> args, BurnJobConfig cfg)
    {
        int gop = Math.Clamp((int)Math.Round(cfg.Media.Fps * 2.0), 24, 120);
        int qpI = cfg.QpValue;
        int qpP = Math.Min(51, cfg.QpValue + 2);
        int qpB = Math.Min(51, cfg.QpValue + 4);

        args.Add("-c:v"); args.Add(cfg.Encoder);
        args.Add("-pix_fmt"); args.Add(GetTargetPixFmt(cfg));
        args.Add("-g"); args.Add(gop.ToString(CultureInfo.InvariantCulture));

        if (cfg.Encoder == "h264_amf")
        {
            args.Add("-usage"); args.Add("transcoding");
            args.Add("-quality"); args.Add(cfg.QualityPreset);
            args.Add("-rc"); args.Add("cqp");
            args.Add("-qp_i"); args.Add(qpI.ToString(CultureInfo.InvariantCulture));
            args.Add("-qp_p"); args.Add(qpP.ToString(CultureInfo.InvariantCulture));
            if (cfg.DisableBFrames)
            {
                args.Add("-bf"); args.Add("0");
            }
            else
            {
                args.Add("-qp_b"); args.Add(qpB.ToString(CultureInfo.InvariantCulture));
            }
        }
        else if (cfg.Encoder == "hevc_amf")
        {
            args.Add("-usage"); args.Add("transcoding");
            args.Add("-quality"); args.Add(cfg.QualityPreset);
            args.Add("-rc"); args.Add("cqp");
            args.Add("-qp_i"); args.Add(qpI.ToString(CultureInfo.InvariantCulture));
            args.Add("-qp_p"); args.Add(qpP.ToString(CultureInfo.InvariantCulture));
        }
        else if (cfg.Encoder == "av1_amf")
        {
            int av1QpI = Math.Clamp(cfg.QpValue * 4, 48, 200);
            int av1QpP = Math.Clamp(av1QpI + 8, 48, 220);
            args.Add("-usage"); args.Add("transcoding");
            args.Add("-quality"); args.Add(cfg.QualityPreset);
            args.Add("-header_insertion_mode"); args.Add("gop");
            args.Add("-rc"); args.Add("cqp");
            args.Add("-qp_i"); args.Add(av1QpI.ToString(CultureInfo.InvariantCulture));
            args.Add("-qp_p"); args.Add(av1QpP.ToString(CultureInfo.InvariantCulture));
        }
        else
        {
            string x264Preset = cfg.QualityPreset switch
            {
                "speed" => "ultrafast",
                "balanced" => "veryfast",
                _ => "fast"
            };
            args.Add("-preset"); args.Add(x264Preset);
            args.Add("-crf"); args.Add(cfg.QpValue.ToString(CultureInfo.InvariantCulture));
        }

        if (!string.IsNullOrEmpty(cfg.Media.ColorPrimaries))
        {
            args.Add("-color_primaries"); args.Add(cfg.Media.ColorPrimaries);
        }
        if (!string.IsNullOrEmpty(cfg.Media.ColorTrc))
        {
            args.Add("-color_trc"); args.Add(cfg.Media.ColorTrc);
        }
        if (!string.IsNullOrEmpty(cfg.Media.ColorSpace))
        {
            args.Add("-colorspace"); args.Add(cfg.Media.ColorSpace);
        }

        // AMF encoders write garbage VUI colour metadata ("reserved" primaries)
        // when the source tags are unspecified. Rewrite the SPS/sequence-header
        // colour description with the *_metadata bitstream filter, falling back
        // to bt709 (value 1) for any tag the source does not declare.
        string bsfName = cfg.Encoder switch
        {
            "hevc_amf" => "hevc_metadata",
            "av1_amf" => "av1_metadata",
            _ => "h264_metadata"
        };
        string primariesOpt = cfg.Encoder == "av1_amf" ? "color_primaries" : "colour_primaries";
        args.Add("-bsf:v");
        args.Add($"{bsfName}={primariesOpt}={MapColourPrimaries(cfg.Media.ColorPrimaries)}" +
                 $":transfer_characteristics={MapTransferCharacteristics(cfg.Media.ColorTrc)}" +
                 $":matrix_coefficients={MapMatrixCoefficients(cfg.Media.ColorSpace)}");
    }

    private static int MapColourPrimaries(string? tag) => tag?.ToLowerInvariant() switch
    {
        "bt470m" => 4,
        "bt470bg" => 5,
        "smpte170m" => 6,
        "smpte240m" => 7,
        "film" => 8,
        "bt2020" => 9,
        "smpte428" => 10,
        "smpte431" => 11,
        "smpte432" => 12,
        "ebu3213" => 22,
        _ => 1 // bt709 / unspecified
    };

    private static int MapTransferCharacteristics(string? tag) => tag?.ToLowerInvariant() switch
    {
        "bt470m" => 4,
        "bt470bg" => 5,
        "smpte170m" => 6,
        "smpte240m" => 7,
        "linear" => 8,
        "log100" => 9,
        "log316" => 10,
        "iec61966-2-4" => 11,
        "bt1361e" => 12,
        "iec61966-2-1" => 13,
        "bt2020-10" => 14,
        "bt2020-12" => 15,
        "smpte2084" => 16,
        "smpte428" => 17,
        "arib-std-b67" => 18,
        _ => 1 // bt709 / unspecified
    };

    private static int MapMatrixCoefficients(string? tag) => tag?.ToLowerInvariant() switch
    {
        "rgb" => 0,
        "fcc" => 4,
        "bt470bg" => 5,
        "smpte170m" => 6,
        "smpte240m" => 7,
        "ycgco" => 8,
        "bt2020nc" => 9,
        "bt2020c" => 10,
        "smpte2085" => 11,
        "chroma-derived-nc" => 12,
        "chroma-derived-c" => 13,
        "ictcp" => 14,
        _ => 1 // bt709 / unspecified
    };

    private static void AppendAudioExportArgs(List<string> args, BurnJobConfig cfg)
    {
        bool isMp4 = Path.GetExtension(cfg.OutputPath).Equals(".mp4", StringComparison.OrdinalIgnoreCase);

        if (cfg.DirectAudioCopy && (!isMp4 || cfg.Media.IsAudioMp4Compatible))
        {
            args.Add("-c:a"); args.Add("copy");
        }
        else
        {
            args.Add("-c:a"); args.Add("aac");
            args.Add("-b:a"); args.Add("256k");
        }

        if (isMp4 && cfg.Mp4FastStart)
        {
            args.Add("-movflags"); args.Add("+faststart");
        }
    }

    private async Task RunFfmpegWithProgressAsync(
        List<string> args, string workDir, Action<FfmpegProgressInfo> onProgress,
        Action<string>? onStderrLine, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(FfmpegPath)
        {
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch ffmpeg.exe.");
        _activeProcesses[proc.Id] = proc;

        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });

        var errSb = new StringBuilder();
        var errTask = Task.Run(async () =>
        {
            while (await proc.StandardError.ReadLineAsync() is { } line)
            {
                if (errSb.Length < 4000) errSb.AppendLine(line);
                onStderrLine?.Invoke(line);
            }
        });

        try
        {
            double curFps = 0, curTimeSec = 0, curSpeed = 0;
            long curSizeBytes = 0;

            while (await proc.StandardOutput.ReadLineAsync() is { } line)
            {
                if (line.StartsWith("fps=", StringComparison.Ordinal))
                    double.TryParse(line[4..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out curFps);
                else if (line.StartsWith("out_time_us=", StringComparison.Ordinal))
                {
                    if (long.TryParse(line[12..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long us) && us >= 0)
                        curTimeSec = us / 1_000_000.0;
                }
                else if (line.StartsWith("total_size=", StringComparison.Ordinal))
                    long.TryParse(line[11..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out curSizeBytes);
                else if (line.StartsWith("speed=", StringComparison.Ordinal))
                {
                    string sp = line[6..].Trim().TrimEnd('x', 'X');
                    double.TryParse(sp, NumberStyles.Float, CultureInfo.InvariantCulture, out curSpeed);
                }
                else if (line.StartsWith("progress=", StringComparison.Ordinal))
                    onProgress(new FfmpegProgressInfo(curFps, curTimeSec, curSizeBytes, curSpeed));
            }

            await proc.WaitForExitAsync(ct);
            await errTask;

            if (proc.ExitCode != 0)
            {
                ct.ThrowIfCancellationRequested();
                throw new InvalidOperationException($"FFmpeg exited with code {proc.ExitCode}:\n{errSb}");
            }
        }
        finally
        {
            _activeProcesses.TryRemove(proc.Id, out _);
        }
    }

    private static List<ChunkDescriptor> ParseChunksCsv(string csvPath, string workDir)
    {
        var list = new List<ChunkDescriptor>();
        if (!File.Exists(csvPath)) return list;

        int idx = 0;
        foreach (string rawLine in File.ReadLines(csvPath))
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line)) continue;

            string[] parts = line.Split(',');
            if (parts.Length < 3) continue;

            string fileName = parts[0].Trim();
            string fullPath = Path.Combine(workDir, fileName);
            if (!File.Exists(fullPath) || new FileInfo(fullPath).Length == 0) continue;

            if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double start)) continue;
            if (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double end)) continue;

            list.Add(new ChunkDescriptor(idx, fileName, $"burned_{idx:000}.mkv", start, end));
            idx++;
        }
        return list;
    }

    private static string CreateSessionDir(string tempRoot, string prefix)
    {
        string baseDir = string.IsNullOrWhiteSpace(tempRoot)
            ? Path.Combine(Path.GetTempPath(), "HyperBurnAMD")
            : tempRoot;
        string session = Path.Combine(baseDir, $"{prefix}_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}");
        Directory.CreateDirectory(session);
        return session;
    }

    private static (string ffmpeg, string ffprobe) LocateFfmpegBinaries()
    {
        string[] searchDirs =
        {
            Path.Combine(AppContext.BaseDirectory, "bin"),
            AppContext.BaseDirectory,
            @"C:\ffmpeg\bin"
        };

        foreach (string dir in searchDirs)
        {
            string ff = Path.Combine(dir, "ffmpeg.exe");
            string fp = Path.Combine(dir, "ffprobe.exe");
            if (File.Exists(ff) && File.Exists(fp)) return (ff, fp);
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string ff = Path.Combine(dir.Trim(), "ffmpeg.exe");
                    string fp = Path.Combine(dir.Trim(), "ffprobe.exe");
                    if (File.Exists(ff) && File.Exists(fp)) return (ff, fp);
                }
                catch { }
            }
        }
        return ("", "");
    }

    private static async Task<string> QueryWindowsGpuNameAsync()
    {
        try
        {
            string output = await RunCaptureStdoutAsync("powershell.exe", new[]
            {
                "-NoProfile", "-Command",
                "(Get-CimInstance Win32_VideoController | Select-Object -ExpandProperty Name) -join ' | '"
            }, CancellationToken.None);

            var gpus = output.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            string? amd = gpus.FirstOrDefault(g => g.Contains("Radeon", StringComparison.OrdinalIgnoreCase) || g.Contains("AMD", StringComparison.OrdinalIgnoreCase));
            return amd ?? gpus.FirstOrDefault() ?? "Graphics Adapter Detected";
        }
        catch { return "Windows GPU"; }
    }

    private static async Task<string> RunCaptureStdoutAsync(string exe, string[] args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        foreach (string a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi);
        if (proc == null) return "";
        string stdout = await proc.StandardOutput.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        return stdout.Trim();
    }

    private static double ParseFraction(string? raw, double fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        string[] p = raw.Split('/');
        if (p.Length == 2 &&
            double.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double num) &&
            double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double den) &&
            den > 0)
        {
            double val = num / den;
            return val is > 5 and < 240 ? val : fallback;
        }
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && d > 5 ? d : fallback;
    }

    private static double ParseAspectRatio(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        string[] p = raw.Split(':');
        if (p.Length == 2 &&
            double.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double w) &&
            double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double h) &&
            w > 0 && h > 0)
        {
            double ratio = w / h;
            return ratio is > 0.2 and < 5.0 ? ratio : 0;
        }
        return 0;
    }

    private static string? CleanColorTag(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (raw.Equals("unknown", StringComparison.OrdinalIgnoreCase) || raw.Equals("reserved", StringComparison.OrdinalIgnoreCase))
            return null;
        return raw;
    }
}
