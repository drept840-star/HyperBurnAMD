using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace HyperBurnAMD;

/// <summary>
/// Zero-dependency real-time PCM audio preview player backed by FFmpeg s16le output and
/// Win32 winmm waveOut (CALLBACK_NULL polling). All waveOut handle access is confined to
/// the single background pump thread for race-free, deadlock-free playback and cleanup.
/// </summary>
public sealed class AudioPreviewPlayer
{
    private const int SampleRate = 48000;
    private const int Channels = 2;
    private const int BitsPerSample = 16;
    private const int BlockAlign = Channels * (BitsPerSample / 8); // 4 bytes
    private const int BytesPerSec = SampleRate * BlockAlign;       // 192000 bytes/sec
    private const int ChunkBytes = 19200;                          // 100ms per buffer (block-aligned)
    private const int BufferCount = 6;                             // 600ms ring headroom

    private const uint WAVE_MAPPER = unchecked((uint)-1);
    private const uint CALLBACK_NULL = 0;
    private const ushort WAVE_FORMAT_PCM = 1;
    private const uint WHDR_DONE = 0x00000001;
    private const uint TIME_BYTES = 0x0004;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEHDR
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [StructLayout(LayoutKind.Explicit, Size = 12)]
    private struct MMTIME
    {
        [FieldOffset(0)] public uint wType;
        [FieldOffset(4)] public uint cb;
    }

    [DllImport("winmm.dll")]
    private static extern int waveOutOpen(
        out IntPtr phwo, uint uDeviceID, ref WAVEFORMATEX pwfx,
        IntPtr dwCallback, IntPtr dwInstance, uint fdwOpen);

    [DllImport("winmm.dll")]
    private static extern int waveOutPrepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveOutWrite(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll")]
    private static extern int waveOutGetPosition(IntPtr hwo, ref MMTIME pmmt, uint cbmmt);

    [DllImport("winmm.dll")]
    private static extern int waveOutReset(IntPtr hwo);

    [DllImport("winmm.dll")]
    private static extern int waveOutClose(IntPtr hwo);

    private sealed class PcmSlot : IDisposable
    {
        public readonly byte[] Data;
        public readonly GCHandle DataHandle;
        public readonly IntPtr HeaderPtr;
        public bool IsPrepared;
        public bool InFlight;

        public PcmSlot(int size)
        {
            Data = new byte[size];
            DataHandle = GCHandle.Alloc(Data, GCHandleType.Pinned);
            HeaderPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WAVEHDR>());
            WriteHeader(0, 0);
        }

        public void WriteHeader(uint length, uint flags)
        {
            var hdr = new WAVEHDR
            {
                lpData = DataHandle.AddrOfPinnedObject(),
                dwBufferLength = length,
                dwFlags = flags
            };
            Marshal.StructureToPtr(hdr, HeaderPtr, false);
        }

        public uint ReadFlags() =>
            (uint)Marshal.ReadInt32(HeaderPtr, Marshal.OffsetOf<WAVEHDR>(nameof(WAVEHDR.dwFlags)).ToInt32());

        public void Dispose()
        {
            if (DataHandle.IsAllocated)
                DataHandle.Free();
            if (HeaderPtr != IntPtr.Zero)
                Marshal.FreeHGlobal(HeaderPtr);
        }
    }

    private readonly object _stateLock = new();
    private Process? _activeProc;
    private long _playedSecBits;
    private int _isActive;     // 1 while waveOut is open and feeding/playing
    private int _hasStarted;   // 1 once first PCM chunk has been written to waveOut
    private int _muted;        // 1 if muted
    private float _volume = 1.0f;

    public bool IsActive => Volatile.Read(ref _isActive) == 1;
    public bool HasStarted => Volatile.Read(ref _hasStarted) == 1;
    public double PlayedSeconds => BitConverter.Int64BitsToDouble(Volatile.Read(ref _playedSecBits));

    public bool IsMuted
    {
        get => Volatile.Read(ref _muted) == 1;
        set => Volatile.Write(ref _muted, value ? 1 : 0);
    }

    public float Volume
    {
        get => Volatile.Read(ref _volume);
        set => Volatile.Write(ref _volume, Math.Clamp(value, 0f, 1f));
    }

    public void KillActiveProcess()
    {
        Process? proc;
        lock (_stateLock)
        {
            proc = _activeProc;
            _activeProc = null;
        }
        KillProcessSafe(proc);
    }

    /// <summary>
    /// Runs audio decoding and waveOut playback until EOF or cancellation.
    /// Safe to run concurrently alongside VideoPreviewPlayer's video loop using the same CancellationToken.
    /// </summary>
    public async Task RunAsync(string ffmpegPath, string videoPath, double startSec, CancellationToken ct)
    {
        Volatile.Write(ref _playedSecBits, BitConverter.DoubleToInt64Bits(0.0));
        Volatile.Write(ref _hasStarted, 0);
        Volatile.Write(ref _isActive, 0);

        IntPtr hWaveOut = IntPtr.Zero;
        PcmSlot[]? slots = null;
        Process? proc = null;

        try
        {
            var fmt = new WAVEFORMATEX
            {
                wFormatTag = WAVE_FORMAT_PCM,
                nChannels = Channels,
                nSamplesPerSec = SampleRate,
                nAvgBytesPerSec = BytesPerSec,
                nBlockAlign = BlockAlign,
                wBitsPerSample = BitsPerSample,
                cbSize = 0
            };

            if (waveOutOpen(out hWaveOut, WAVE_MAPPER, ref fmt, IntPtr.Zero, IntPtr.Zero, CALLBACK_NULL) != 0 ||
                hWaveOut == IntPtr.Zero)
            {
                return; // Gracefully fall back to silent video clock if no audio device available
            }

            var psi = new ProcessStartInfo(ffmpegPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-nostdin");
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-loglevel"); psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-ss"); psi.ArgumentList.Add(Math.Max(0, startSec).ToString("0.###", CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("-i"); psi.ArgumentList.Add(videoPath);
            psi.ArgumentList.Add("-vn");
            psi.ArgumentList.Add("-sn");
            psi.ArgumentList.Add("-map"); psi.ArgumentList.Add("0:a:0");
            psi.ArgumentList.Add("-ac"); psi.ArgumentList.Add(Channels.ToString(CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("-ar"); psi.ArgumentList.Add(SampleRate.ToString(CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("-f"); psi.ArgumentList.Add("s16le");
            psi.ArgumentList.Add("pipe:1");

            proc = Process.Start(psi);
            if (proc == null) return;

            lock (_stateLock)
            {
                if (ct.IsCancellationRequested)
                {
                    KillProcessSafe(proc);
                    return;
                }
                _activeProc = proc;
            }

            // Drain stderr asynchronously so pipe never fills
            _ = proc.StandardError.ReadToEndAsync();

            slots = new PcmSlot[BufferCount];
            for (int i = 0; i < BufferCount; i++)
                slots[i] = new PcmSlot(ChunkBytes);

            uint hdrSize = (uint)Marshal.SizeOf<WAVEHDR>();
            var stdout = proc.StandardOutput.BaseStream;
            bool eof = false;
            int nextSlot = 0;
            uint lastRawBytes = 0;
            ulong totalPlayedBytes = 0;
            bool markedActive = false;

            while (!ct.IsCancellationRequested)
            {
                UpdatePlayedClock(hWaveOut, ref lastRawBytes, ref totalPlayedBytes);

                // Reclaim completed buffers
                for (int i = 0; i < BufferCount; i++)
                {
                    var s = slots[i];
                    if (s.InFlight && (s.ReadFlags() & WHDR_DONE) != 0)
                        s.InFlight = false;
                }

                // Fill next free buffer if not at EOF
                if (!eof && !slots[nextSlot].InFlight)
                {
                    var slot = slots[nextSlot];
                    int read = await ReadUpToAsync(stdout, slot.Data, ChunkBytes, ct).ConfigureAwait(false);
                    read -= read % BlockAlign;

                    if (read <= 0)
                    {
                        eof = true;
                    }
                    else
                    {
                        if (!markedActive)
                        {
                            markedActive = true;
                            Volatile.Write(ref _isActive, 1);
                        }

                        ApplyGain(slot.Data, read, IsMuted ? 0f : Volume);

                        if (slot.IsPrepared)
                        {
                            waveOutUnprepareHeader(hWaveOut, slot.HeaderPtr, hdrSize);
                            slot.IsPrepared = false;
                        }

                        slot.WriteHeader((uint)read, 0);
                        if (waveOutPrepareHeader(hWaveOut, slot.HeaderPtr, hdrSize) == 0)
                        {
                            slot.IsPrepared = true;
                            if (waveOutWrite(hWaveOut, slot.HeaderPtr, hdrSize) == 0)
                            {
                                slot.InFlight = true;
                                Volatile.Write(ref _hasStarted, 1);
                            }
                            else
                            {
                                waveOutUnprepareHeader(hWaveOut, slot.HeaderPtr, hdrSize);
                                slot.IsPrepared = false;
                            }
                        }

                        nextSlot = (nextSlot + 1) % BufferCount;
                        continue; // Keep ring filled right away before sleeping
                    }
                }

                if (eof)
                {
                    bool anyInFlight = false;
                    for (int i = 0; i < BufferCount; i++)
                    {
                        if (slots[i].InFlight) { anyInFlight = true; break; }
                    }
                    if (!anyInFlight) break;
                }

                await Task.Delay(12, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch
        {
            // Silently fall back to video clock if audio stream/device fails
        }
        finally
        {
            Volatile.Write(ref _isActive, 0);

            if (proc != null)
            {
                lock (_stateLock)
                {
                    if (ReferenceEquals(_activeProc, proc))
                        _activeProc = null;
                }
                KillProcessSafe(proc);
                try { proc.Dispose(); } catch { }
            }

            if (hWaveOut != IntPtr.Zero)
            {
                try { waveOutReset(hWaveOut); } catch { }
                if (slots != null)
                {
                    uint hdrSize = (uint)Marshal.SizeOf<WAVEHDR>();
                    foreach (var slot in slots)
                    {
                        if (slot == null) continue;
                        if (slot.IsPrepared)
                        {
                            try { waveOutUnprepareHeader(hWaveOut, slot.HeaderPtr, hdrSize); } catch { }
                            slot.IsPrepared = false;
                        }
                        slot.Dispose();
                    }
                }
                try { waveOutClose(hWaveOut); } catch { }
            }
            else if (slots != null)
            {
                foreach (var slot in slots)
                    slot?.Dispose();
            }
        }
    }

    private void UpdatePlayedClock(IntPtr hWaveOut, ref uint lastRawBytes, ref ulong totalBytes)
    {
        var mm = new MMTIME { wType = TIME_BYTES };
        if (waveOutGetPosition(hWaveOut, ref mm, (uint)Marshal.SizeOf<MMTIME>()) == 0 && mm.wType == TIME_BYTES)
        {
            uint delta = unchecked(mm.cb - lastRawBytes);
            lastRawBytes = mm.cb;
            totalBytes += delta;
            double secs = totalBytes / (double)BytesPerSec;
            Volatile.Write(ref _playedSecBits, BitConverter.DoubleToInt64Bits(secs));
        }
    }

    private static void ApplyGain(byte[] buffer, int byteCount, float gain)
    {
        if (gain >= 0.999f) return;
        if (gain <= 0.001f)
        {
            Array.Clear(buffer, 0, byteCount);
            return;
        }

        var samples = MemoryMarshal.Cast<byte, short>(buffer.AsSpan(0, byteCount));
        for (int i = 0; i < samples.Length; i++)
        {
            int scaled = (int)MathF.Round(samples[i] * gain);
            samples[i] = (short)Math.Clamp(scaled, short.MinValue, short.MaxValue);
        }
    }

    private static async Task<int> ReadUpToAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
    {
        int total = 0;
        while (total < count)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total, count - total), ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
        }
        return total;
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
}
