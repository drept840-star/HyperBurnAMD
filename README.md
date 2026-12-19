# HyperBurn AMD

Ultra-fast parallel AMD VCN hardsub (subtitle burner) desktop studio for Windows, built with WPF (.NET 8) and FFmpeg AMF hardware acceleration.

HyperBurn AMD splits long videos on keyframes, burns styled subtitles across multiple concurrent AMD Radeon VCN hardware encoding sessions, remuxes locally with lossless audio copy, and streams finished files directly to your destination drive or USB stick.

---

## Features

- **Parallel AMD VCN Encoding**: Runs up to **8 concurrent AMF hardware sessions** (`h264_amf`, `hevc_amf`, `av1_amf`, plus `libx264` CPU fallback) by splitting on keyframes and burning chunks in parallel.
- **4 Speed & Quality Profiles**:
  - **Ludicrous Speed** — `h264_amf`, zero B-frames, max parallel VCN throughput for 2–3h movies.
  - **TV / USB Fast** — Universal `.mp4`, compact file size (~1.1–1.5 GB), FAT32-friendly, fast USB transfer.
  - **Balanced HEVC** — `hevc_amf`, 4× parallel VCN, ~35% smaller output with sharp HD quality.
  - **Cinema HQ** — `hevc_amf`, QP 19 balanced mode for cleaner dark scenes.
- **Hybrid Hardware Decode**: Auto-hybrid (CPU for 1080p, D3D11VA for 4K / 10-bit / AV1), forced AMD D3D11VA hardware decode, or multi-threaded CPU decode.
- **Live Subtitle Studio**:
  - Preview subtitles directly over extracted movie frames with `-5 min`, `+5 min`, and random scene scrubbing.
  - Supports external subtitles (`.srt`, `.ass`, `.ssa`, `.vtt`) with automatic same-folder matching, plus embedded text and bitmap (PGS/DVD/DVB/XSUB) subtitle tracks.
  - Automatic encoding detection (UTF-8/UTF-16 BOM, strict UTF-8, and native Windows ANSI fallback for accented/diacritic characters).
  - Customize font family, size, bold, color swatches or hex, outline/box/shadow/original `.ASS`, placement, vertical margin, and millisecond sync offset.
  - **AutoSubSync Integration**: One-click install & run [AutoSubSync](https://github.com/denizsafak/AutoSubSync) (`assy-cli`, GPL-3.0 external tool) directly in Subtitle Studio with `ffsubsync`, `alass`, `autosubsync`, and `lapse` engines, optional embedded-subtitle reference matching, embedded text track audio sync, non-destructive `.synced` output, and one-click Revert.
  - Generate a **15-second real test clip** before committing to a full movie encode.
- **Smart Local Remux & Direct DMA USB Transfer**:
  - Remuxes locally on fast SSD first with direct lossless audio copy (preserving chapters, metadata, and fixing AMF VUI color metadata).
  - Streams to removable USB drives via Win32 `CopyFileEx` (`COPY_FILE_NO_BUFFERING`) to avoid OS write-cache stalls.
  - **FAT32 / Free-Space Rescue Guard**: Automatically rescues finished files to your Windows `Videos` folder if the target USB drive is FAT32 (>4 GB) or runs low on free space.
- **One-Click FFmpeg Setup**: Detects FFmpeg in `.\bin`, `C:\ffmpeg\bin`, or `PATH`, or downloads `ffmpeg.exe` & `ffprobe.exe` automatically from `gyan.dev`.
- **Live Burn Monitor**: Displays real-time speed multiplier, aggregate FPS, elapsed time, ETA, per-worker VCN progress bars, taskbar progress, and live logs.

---

## Download & Run

1. Go to the [Releases](https://github.com/drept840-star/HyperBurnAMD/releases) page and download **`HyperBurnAMD.exe`** (self-contained Windows x64 executable — no .NET runtime install required).
2. Run `HyperBurnAMD.exe`.
3. If FFmpeg is not already installed on your PC, click **`⬇ Install FFmpeg`** in the top-right bar.
4. Drag & drop your video (`.mkv`, `.mp4`, etc.) and subtitle file (`.srt`, `.ass`, `.vtt`) onto the window, adjust styling/profile if desired, and click **Burn**.

---

## Requirements

- **OS**: Windows 10 / Windows 11 (x64)
- **GPU**: AMD Radeon GPU with AMF / VCN support recommended (RX 5000 / 6000 / 7000 / 9000 series; software `libx264` fallback is also included)
- **FFmpeg**: Automatically downloadable in-app, or pre-installed in `PATH` / `C:\ffmpeg\bin`

---

## Build from Source

Requires the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (or newer compatible .NET SDK) on Windows:

```bat
git clone https://github.com/drept840-star/HyperBurnAMD.git
cd HyperBurnAMD
Build-EXE.bat
```

Or publish manually via CLI:

```powershell
dotnet publish HyperBurnAMD.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true `
  -o ".\dist"
```

The standalone executable will be output to `dist\HyperBurnAMD.exe`.

---

## Credits

- Huge thanks to [Deniz Şafak (@denizsafak)](https://github.com/denizsafak) for creating [AutoSubSync](https://github.com/denizsafak/AutoSubSync) (`assy-cli`, GPL-3.0), which powers the automatic subtitle synchronization integration as an optional external tool (along with the underlying sync engines `ffsubsync`, `alass`, `autosubsync`, and `lapse`).

---

## License

Licensed under the [MIT License](LICENSE).
