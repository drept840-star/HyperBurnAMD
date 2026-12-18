using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace HyperBurnAMD;

public static class SubtitleProcessor
{
    private const uint CP_ACP = 0;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int MultiByteToWideChar(
        uint codePage, uint dwFlags, byte[] lpMultiByteStr, int cbMultiByte,
        [Out] char[]? lpWideCharStr, int cchWideChar);

    /// <summary>
    /// Reads subtitle text cleanly: handles UTF-8/UTF-16 BOM, strict UTF-8,
    /// and falls back to the system's native Windows ANSI codepage (e.g. CP1250/CP1252).
    /// </summary>
    public static string ReadTextSmart(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        if (bytes.Length == 0) return string.Empty;

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            int len = MultiByteToWideChar(CP_ACP, 0, bytes, bytes.Length, null, 0);
            if (len <= 0) return Encoding.Latin1.GetString(bytes);
            var chars = new char[len];
            MultiByteToWideChar(CP_ACP, 0, bytes, bytes.Length, chars, len);
            return new string(chars);
        }
    }

    public static string RgbHexToAssBgr(string hex, byte alpha = 0x00)
    {
        string clean = hex.Trim().TrimStart('#');
        if (clean.Length != 6 || !int.TryParse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _))
            clean = "FFFFFF";

        string r = clean[..2].ToUpperInvariant();
        string g = clean[2..4].ToUpperInvariant();
        string b = clean[4..6].ToUpperInvariant();
        return $"&H{alpha:X2}{b}{g}{r}";
    }

    public static async Task<string> PrepareMasterAssAsync(
        string ffmpegPath, BurnJobConfig cfg, string workDir, CancellationToken ct)
    {
        string rawAssPath = Path.Combine(workDir, "raw_master.ass");
        string masterAssPath = Path.Combine(workDir, "master.ass");
        bool keepOriginalAss = false;

        if (cfg.UseEmbeddedSubtitle && cfg.EmbeddedTrack != null)
        {
            keepOriginalAss = cfg.Style.OutlineStyle == "OriginalAss" &&
                              (cfg.EmbeddedTrack.Codec.Equals("ass", StringComparison.OrdinalIgnoreCase) ||
                               cfg.EmbeddedTrack.Codec.Equals("ssa", StringComparison.OrdinalIgnoreCase));

            await RunSimpleFfmpegAsync(ffmpegPath, new[]
            {
                "-y", "-hide_banner", "-loglevel", "error",
                "-i", cfg.VideoPath,
                "-map", $"0:s:{cfg.EmbeddedTrack.TrackIndex}",
                "-c:s", "ass",
                rawAssPath
            }, workDir, ct);
        }
        else if (!string.IsNullOrWhiteSpace(cfg.ExternalSubtitlePath) && File.Exists(cfg.ExternalSubtitlePath))
        {
            string ext = Path.GetExtension(cfg.ExternalSubtitlePath).ToLowerInvariant();
            string utf8Content = ReadTextSmart(cfg.ExternalSubtitlePath);

            if (ext == ".ass" || ext == ".ssa")
            {
                await File.WriteAllTextAsync(rawAssPath, utf8Content, new UTF8Encoding(false), ct);
                keepOriginalAss = cfg.Style.OutlineStyle == "OriginalAss";
            }
            else
            {
                string tempUtf8Sub = Path.Combine(workDir, "input_utf8" + ext);
                await File.WriteAllTextAsync(tempUtf8Sub, utf8Content, new UTF8Encoding(false), ct);

                await RunSimpleFfmpegAsync(ffmpegPath, new[]
                {
                    "-y", "-hide_banner", "-loglevel", "error",
                    "-sub_charenc", "UTF-8",
                    "-i", tempUtf8Sub,
                    "-c:s", "ass",
                    rawAssPath
                }, workDir, ct);
            }
        }
        else
        {
            throw new InvalidOperationException("No valid subtitle source selected.");
        }

        if (keepOriginalAss)
        {
            File.Copy(rawAssPath, masterAssPath, true);
            return masterAssPath;
        }

        // Rebuild clean, resolution-matched ASS script with custom styling
        string[] lines = await File.ReadAllLinesAsync(rawAssPath, Encoding.UTF8, ct);
        int playResX = cfg.Media.Width > 0 ? cfg.Media.Width : 1920;
        int playResY = cfg.Media.Height > 0 ? cfg.Media.Height : 1080;

        // Scale font size & margin proportionally from 1080p reference height
        double scale = playResY / 1080.0;
        int scaledFont = Math.Max(14, (int)Math.Round(cfg.Style.FontSize * scale));
        int scaledMarginV = Math.Max(10, (int)Math.Round(cfg.Style.MarginV * scale));
        int scaledMarginH = Math.Max(20, (int)Math.Round(48 * scale));

        string primaryColor = RgbHexToAssBgr(cfg.Style.PrimaryHexColor, 0x00);
        string outlineColor = "&H00000000";
        string backColor = cfg.Style.OutlineStyle == "Box" ? "&H90000000" : "&H78000000";
        int borderStyle = cfg.Style.OutlineStyle == "Box" ? 3 : 1;
        string outlineWidth = cfg.Style.OutlineStyle switch
        {
            "Box" => (4.0 * scale).ToString("0.0", CultureInfo.InvariantCulture),
            "Shadow" => (1.6 * scale).ToString("0.0", CultureInfo.InvariantCulture),
            _ => (3.2 * scale).ToString("0.0", CultureInfo.InvariantCulture)
        };
        string shadowDepth = cfg.Style.OutlineStyle switch
        {
            "Box" => "0.0",
            "Shadow" => (3.5 * scale).ToString("0.0", CultureInfo.InvariantCulture),
            _ => (1.5 * scale).ToString("0.0", CultureInfo.InvariantCulture)
        };
        int boldFlag = cfg.Style.Bold ? -1 : 0;
        int alignment = cfg.Style.TopPosition ? 8 : 2; // ASS Numpad: 2=Bottom-Center, 8=Top-Center

        var sb = new StringBuilder(lines.Length * 64);
        sb.AppendLine("[Script Info]");
        sb.AppendLine("ScriptType: v4.00+");
        sb.AppendLine($"PlayResX: {playResX}");
        sb.AppendLine($"PlayResY: {playResY}");
        sb.AppendLine("ScaledBorderAndShadow: yes");
        sb.AppendLine("WrapStyle: 0");
        sb.AppendLine();
        sb.AppendLine("[V4+ Styles]");
        sb.AppendLine("Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding");
        sb.AppendLine($"Style: Default,{cfg.Style.FontName},{scaledFont},{primaryColor},&H000000FF,{outlineColor},{backColor},{boldFlag},0,0,0,100,100,0,0,{borderStyle},{outlineWidth},{shadowDepth},{alignment},{scaledMarginH},{scaledMarginH},{scaledMarginV},1");
        sb.AppendLine();
        sb.AppendLine("[Events]");
        sb.AppendLine("Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text");

        foreach (string line in lines)
        {
            if (!line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase))
                continue;

            string payload = line["Dialogue:".Length..].TrimStart();
            string[] parts = payload.Split(',', 10);
            if (parts.Length < 10) continue;

            // Force Style field to Default so custom style applies consistently
            parts[3] = "Default";
            sb.Append("Dialogue: ");
            sb.AppendLine(string.Join(',', parts));
        }

        await File.WriteAllTextAsync(masterAssPath, sb.ToString(), new UTF8Encoding(false), ct);
        return masterAssPath;
    }

    /// <summary>
    /// Extracts only the Dialogue events overlapping [chunkStartSec, chunkEndSec],
    /// shifting timestamps relative to chunk start (0.00) and applying user sync offset.
    /// Returns the number of subtitle events active in this chunk.
    /// </summary>
    public static int WriteChunkAss(
        string masterAssPath, string outputAssPath,
        double chunkStartSec, double chunkEndSec, bool isLastChunk, int syncOffsetMs)
    {
        string[] lines = File.ReadAllLines(masterAssPath, Encoding.UTF8);
        double offsetSec = syncOffsetMs / 1000.0;

        var sb = new StringBuilder(4096);
        bool inEvents = false;
        int dialogueCount = 0;

        foreach (string line in lines)
        {
            if (line.Trim().Equals("[Events]", StringComparison.OrdinalIgnoreCase))
            {
                inEvents = true;
                sb.AppendLine(line);
                continue;
            }

            if (!inEvents)
            {
                sb.AppendLine(line);
                continue;
            }

            if (!line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase))
            {
                if (line.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
                    sb.AppendLine(line);
                continue;
            }

            string payload = line["Dialogue:".Length..].TrimStart();
            string[] parts = payload.Split(',', 10);
            if (parts.Length < 10) continue;

            if (!TryParseAssTime(parts[1], out double start) || !TryParseAssTime(parts[2], out double end))
                continue;

            start += offsetSec;
            end += offsetSec;

            if (end <= 0.0 || end <= chunkStartSec)
                continue;

            if (!isLastChunk && start >= chunkEndSec)
                continue;

            double shiftedStart = Math.Max(0.0, start - chunkStartSec);
            double shiftedEnd = Math.Max(shiftedStart + 0.02, end - chunkStartSec);

            parts[1] = FormatAssTime(shiftedStart);
            parts[2] = FormatAssTime(shiftedEnd);

            sb.Append("Dialogue: ");
            sb.AppendLine(string.Join(',', parts));
            dialogueCount++;
        }

        File.WriteAllText(outputAssPath, sb.ToString(), new UTF8Encoding(false));
        return dialogueCount;
    }

    public static double? FindFirstDialogueTimestamp(string masterAssPath, int syncOffsetMs)
    {
        double offsetSec = syncOffsetMs / 1000.0;
        foreach (string line in File.ReadLines(masterAssPath, Encoding.UTF8))
        {
            if (!line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase))
                continue;
            string payload = line["Dialogue:".Length..].TrimStart();
            string[] parts = payload.Split(',', 10);
            if (parts.Length >= 3 && TryParseAssTime(parts[1], out double start))
            {
                double t = start + offsetSec;
                if (t >= 0) return t;
            }
        }
        return null;
    }

    private static bool TryParseAssTime(string raw, out double seconds)
    {
        seconds = 0;
        string s = raw.Trim();
        string[] hms = s.Split(':');
        if (hms.Length != 3) return false;

        if (!int.TryParse(hms[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int h)) return false;
        if (!int.TryParse(hms[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m)) return false;
        if (!double.TryParse(hms[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double sec)) return false;

        seconds = h * 3600.0 + m * 60.0 + sec;
        return true;
    }

    private static string FormatAssTime(double seconds)
    {
        if (seconds < 0) seconds = 0;
        long totalCs = (long)Math.Round(seconds * 100.0, MidpointRounding.AwayFromZero);
        long cs = totalCs % 100;
        long totalSec = totalCs / 100;
        long s = totalSec % 60;
        long m = (totalSec / 60) % 60;
        long h = totalSec / 3600;
        return string.Create(CultureInfo.InvariantCulture, $"{h}:{m:00}:{s:00}.{cs:00}");
    }

    private static async Task RunSimpleFfmpegAsync(string ffmpegPath, string[] args, string workDir, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(ffmpegPath)
        {
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            StandardErrorEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8
        };
        foreach (string a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start FFmpeg.");
        string err = await proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"Subtitle conversion failed:\n{err}");
    }
}
