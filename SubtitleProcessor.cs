using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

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

    public static SubtitleDocument LoadExternalSubtitleDocument(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return new SubtitleDocument();

        string ext = Path.GetExtension(path).ToLowerInvariant();
        string content = ReadTextSmart(path);
        string label = Path.GetFileName(path);

        return ext switch
        {
            ".ass" or ".ssa" => ParseAssContent(content, label, isAssSource: true),
            ".vtt" => ParseSrtOrVttContent(content, label, isVtt: true),
            _ => ParseSrtOrVttContent(content, label, isVtt: false)
        };
    }

    public static async Task<SubtitleDocument> ExtractEmbeddedSubtitleDocumentAsync(
        string ffmpegPath, string videoPath, SubtitleTrackInfo track, string cacheDir, CancellationToken ct)
    {
        Directory.CreateDirectory(cacheDir);
        string safeKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes($"{videoPath}|{File.GetLastWriteTimeUtc(videoPath).Ticks}|{track.TrackIndex}")))[..16];
        string cachedAssPath = Path.Combine(cacheDir, $"sub_{safeKey}.ass");

        if (!File.Exists(cachedAssPath) || new FileInfo(cachedAssPath).Length == 0)
        {
            string tmpPath = cachedAssPath + "." + Guid.NewGuid().ToString("N")[..6] + ".tmp";
            try
            {
                await RunSimpleFfmpegAsync(ffmpegPath, new[]
                {
                    "-y", "-nostdin", "-hide_banner", "-loglevel", "error",
                    "-i", videoPath,
                    "-map", $"0:s:{track.TrackIndex}",
                    "-c:s", "ass",
                    "-f", "ass",
                    tmpPath
                }, cacheDir, ct);
                File.Move(tmpPath, cachedAssPath, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                throw;
            }
        }

        bool isAss = track.Codec.Equals("ass", StringComparison.OrdinalIgnoreCase) ||
                     track.Codec.Equals("ssa", StringComparison.OrdinalIgnoreCase);
        string content = await File.ReadAllTextAsync(cachedAssPath, Encoding.UTF8, ct);
        return ParseAssContent(content, track.DisplayName, isAssSource: isAss);
    }

    public static SubtitleDocument ParseAssContent(string content, string sourceLabel, bool isAssSource)
    {
        int playResX = 1920;
        int playResY = 1080;
        bool hasPlayResX = false, hasPlayResY = false;

        var styles = new Dictionary<string, SubtitleAssStyle>(StringComparer.OrdinalIgnoreCase);
        var cues = new List<SubtitleCue>();

        string section = "";
        string[]? styleCols = null;
        string[]? eventCols = null;

        string normalized = content.Replace("\r\n", "\n").Replace('\r', '\n');
        if (normalized.Length > 0 && normalized[0] == '\uFEFF')
            normalized = normalized[1..];

        foreach (string rawLine in normalized.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith(';'))
                continue;

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line.ToLowerInvariant();
                continue;
            }

            if (section == "[script info]")
            {
                if (line.StartsWith("PlayResX:", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(line["PlayResX:".Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int rx) && rx > 0)
                {
                    playResX = rx;
                    hasPlayResX = true;
                }
                else if (line.StartsWith("PlayResY:", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(line["PlayResY:".Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int ry) && ry > 0)
                {
                    playResY = ry;
                    hasPlayResY = true;
                }
            }
            else if (section == "[v4+ styles]" || section == "[v4 styles]")
            {
                if (line.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
                {
                    styleCols = line["Format:".Length..].Split(',').Select(c => c.Trim().ToLowerInvariant()).ToArray();
                }
                else if (line.StartsWith("Style:", StringComparison.OrdinalIgnoreCase) && styleCols != null)
                {
                    string[] parts = line["Style:".Length..].TrimStart().Split(',', styleCols.Length);
                    if (parts.Length < styleCols.Length) continue;
                    var parsed = ParseAssStyle(styleCols, parts, section == "[v4 styles]");
                    styles[parsed.Name] = parsed;
                }
            }
            else if (section == "[events]")
            {
                if (line.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
                {
                    eventCols = line["Format:".Length..].Split(',').Select(c => c.Trim().ToLowerInvariant()).ToArray();
                }
                else if (line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase))
                {
                    string[] cols = eventCols ?? new[] { "layer", "start", "end", "style", "name", "marginl", "marginr", "marginv", "effect", "text" };
                    int textIdx = Array.IndexOf(cols, "text");
                    if (textIdx < 0) textIdx = cols.Length - 1;

                    string[] parts = line["Dialogue:".Length..].TrimStart().Split(',', cols.Length);
                    if (parts.Length <= textIdx) continue;

                    int startIdx = Array.IndexOf(cols, "start");
                    int endIdx = Array.IndexOf(cols, "end");
                    int styleIdx = Array.IndexOf(cols, "style");
                    if (startIdx < 0) startIdx = 1;
                    if (endIdx < 0) endIdx = 2;
                    if (styleIdx < 0) styleIdx = 3;

                    if (startIdx >= parts.Length || endIdx >= parts.Length) continue;
                    if (!TryParseAssTime(parts[startIdx], out double startSec) ||
                        !TryParseAssTime(parts[endIdx], out double endSec) ||
                        endSec <= startSec)
                        continue;

                    string styleName = styleIdx < parts.Length ? parts[styleIdx].Trim() : "Default";
                    styles.TryGetValue(styleName, out var style);
                    string rawText = parts[textIdx];

                    var cleaned = CleanAssDialogueText(rawText, style?.Italic ?? false, style?.Bold ?? false);
                    if (string.IsNullOrWhiteSpace(cleaned.Text))
                        continue;

                    cues.Add(new SubtitleCue
                    {
                        StartSec = startSec,
                        EndSec = endSec,
                        Text = cleaned.Text,
                        IsItalic = cleaned.IsItalic,
                        IsBold = cleaned.IsBold,
                        AlignmentOverride = cleaned.AlignmentOverride,
                        AssStyle = style
                    });
                }
            }
        }

        if (!hasPlayResY)
            playResY = hasPlayResX ? (int)Math.Round(playResX * 9.0 / 16.0) : 288;

        cues.Sort((a, b) => a.StartSec.CompareTo(b.StartSec));
        return new SubtitleDocument
        {
            Cues = cues,
            PlayResX = playResX,
            PlayResY = Math.Max(1, playResY),
            IsAssSource = isAssSource,
            SourceLabel = sourceLabel
        };
    }

    public static SubtitleDocument ParseSrtOrVttContent(string content, string sourceLabel, bool isVtt)
    {
        var cues = new List<SubtitleCue>();
        string normalized = content.Replace("\r\n", "\n").Replace('\r', '\n');
        if (normalized.Length > 0 && normalized[0] == '\uFEFF')
            normalized = normalized[1..];

        string[] lines = normalized.Split('\n');
        int i = 0;

        if (isVtt && lines.Length > 0 && lines[0].TrimStart().StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase))
            i = 1;

        while (i < lines.Length)
        {
            while (i < lines.Length && string.IsNullOrWhiteSpace(lines[i]))
                i++;
            if (i >= lines.Length) break;

            string cur = lines[i].Trim();

            if (isVtt && (cur.StartsWith("NOTE", StringComparison.OrdinalIgnoreCase) ||
                          cur.StartsWith("STYLE", StringComparison.OrdinalIgnoreCase) ||
                          cur.StartsWith("REGION", StringComparison.OrdinalIgnoreCase)))
            {
                while (i < lines.Length && !string.IsNullOrWhiteSpace(lines[i]))
                    i++;
                continue;
            }

            // Skip optional numeric index or VTT cue identifier before timestamp line
            int arrowIdx = cur.IndexOf("-->", StringComparison.Ordinal);
            if (arrowIdx < 0 && i + 1 < lines.Length && lines[i + 1].Contains("-->", StringComparison.Ordinal))
            {
                i++;
                cur = lines[i].Trim();
                arrowIdx = cur.IndexOf("-->", StringComparison.Ordinal);
            }

            if (arrowIdx < 0)
            {
                i++;
                continue;
            }

            string startRaw = cur[..arrowIdx].Trim();
            string endAndSettings = cur[(arrowIdx + 3)..].Trim();
            string endRaw = endAndSettings.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";

            if (!TryParseFlexibleTime(startRaw, out double startSec) ||
                !TryParseFlexibleTime(endRaw, out double endSec) ||
                endSec <= startSec)
            {
                i++;
                continue;
            }

            i++;
            var textLines = new List<string>();
            while (i < lines.Length && !string.IsNullOrWhiteSpace(lines[i]))
            {
                textLines.Add(lines[i]);
                i++;
            }

            string rawText = string.Join('\n', textLines);
            var cleaned = CleanSrtVttText(rawText);
            if (string.IsNullOrWhiteSpace(cleaned.Text))
                continue;

            cues.Add(new SubtitleCue
            {
                StartSec = startSec,
                EndSec = endSec,
                Text = cleaned.Text,
                IsItalic = cleaned.IsItalic,
                IsBold = cleaned.IsBold,
                AlignmentOverride = cleaned.AlignmentOverride
            });
        }

        cues.Sort((a, b) => a.StartSec.CompareTo(b.StartSec));
        return new SubtitleDocument
        {
            Cues = cues,
            PlayResX = 1920,
            PlayResY = 1080,
            IsAssSource = false,
            SourceLabel = sourceLabel
        };
    }

    private static SubtitleAssStyle ParseAssStyle(string[] cols, string[] parts, bool isLegacySsa)
    {
        string Get(string name, string fallback = "")
        {
            int idx = Array.IndexOf(cols, name);
            return idx >= 0 && idx < parts.Length ? parts[idx].Trim() : fallback;
        }

        static double ParseD(string s, double fallback) =>
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : fallback;
        static int ParseI(string s, int fallback) =>
            int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;

        var (primHex, primAlpha) = ParseAssColor(Get("primarycolour", "&H00FFFFFF"), "#FFFFFF", 0x00);
        var (outHex, outAlpha) = ParseAssColor(Get("outlinecolour", "&H00000000"), "#000000", 0x00);
        var (backHex, backAlpha) = ParseAssColor(Get("backcolour", "&H80000000"), "#000000", 0x80);

        int alignment = ParseI(Get("alignment", "2"), 2);
        if (isLegacySsa)
        {
            // SSA v4 alignments: 1-3 bottom, 5-7 top, 9-11 mid -> ASS numpad
            alignment = alignment switch
            {
                1 => 1, 2 => 2, 3 => 3,
                5 => 7, 6 => 8, 7 => 9,
                9 => 4, 10 => 5, 11 => 6,
                _ => 2
            };
        }

        return new SubtitleAssStyle
        {
            Name = Get("name", "Default"),
            FontName = string.IsNullOrWhiteSpace(Get("fontname")) ? "Arial" : Get("fontname"),
            FontSize = Math.Max(8, ParseD(Get("fontsize"), 56)),
            PrimaryHexColor = primHex,
            PrimaryAlpha = primAlpha,
            OutlineHexColor = outHex,
            OutlineAlpha = outAlpha,
            BackHexColor = backHex,
            BackAlpha = backAlpha,
            Bold = ParseI(Get("bold"), 0) != 0,
            Italic = ParseI(Get("italic"), 0) != 0,
            BorderStyle = ParseI(Get("borderstyle"), 1),
            Outline = Math.Max(0, ParseD(Get("outline"), 2.0)),
            Shadow = Math.Max(0, ParseD(Get("shadow"), 1.0)),
            Alignment = alignment,
            MarginV = Math.Max(0, ParseD(Get("marginv"), 20))
        };
    }

    private static (string hex, byte alpha) ParseAssColor(string raw, string fallbackHex, byte fallbackAlpha)
    {
        if (string.IsNullOrWhiteSpace(raw)) return (fallbackHex, fallbackAlpha);
        string s = raw.Trim();
        if (s.StartsWith("&H", StringComparison.OrdinalIgnoreCase))
        {
            string h = s[2..].TrimEnd('&').PadLeft(8, '0');
            if (h.Length > 8) h = h[^8..];
            if (uint.TryParse(h, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint val))
            {
                byte a = (byte)((val >> 24) & 0xFF);
                byte b = (byte)((val >> 16) & 0xFF);
                byte g = (byte)((val >> 8) & 0xFF);
                byte r = (byte)(val & 0xFF);
                return ($"#{r:X2}{g:X2}{b:X2}", a);
            }
        }
        else if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long dec) && dec >= 0)
        {
            uint val = (uint)dec;
            byte a = (byte)((val >> 24) & 0xFF);
            byte b = (byte)((val >> 16) & 0xFF);
            byte g = (byte)((val >> 8) & 0xFF);
            byte r = (byte)(val & 0xFF);
            return ($"#{r:X2}{g:X2}{b:X2}", a);
        }
        return (fallbackHex, fallbackAlpha);
    }

    private static (string Text, bool IsItalic, bool IsBold, int? AlignmentOverride) CleanAssDialogueText(
        string raw, bool defaultItalic, bool defaultBold)
    {
        bool italic = defaultItalic;
        bool bold = defaultBold;
        int? align = null;
        bool inDrawing = false;

        var sb = new StringBuilder(raw.Length);
        int i = 0;
        while (i < raw.Length)
        {
            if (raw[i] == '{')
            {
                int close = raw.IndexOf('}', i + 1);
                if (close < 0) break;

                string block = raw[(i + 1)..close];
                // Parse useful override tags before discarding the block
                var anMatch = Regex.Match(block, @"\\an([1-9])");
                if (anMatch.Success)
                    align = anMatch.Groups[1].Value[0] - '0';
                if (Regex.IsMatch(block, @"\\i1(?![0-9])")) italic = true;
                else if (Regex.IsMatch(block, @"\\i0(?![0-9])")) italic = false;
                if (Regex.IsMatch(block, @"\\b1(?![0-9])|\\b[6-9][0-9]{2}")) bold = true;
                else if (Regex.IsMatch(block, @"\\b0(?![0-9])|\\b[1-5][0-9]{2}")) bold = false;

                var pMatch = Regex.Match(block, @"\\p([0-9]+)");
                if (pMatch.Success && int.TryParse(pMatch.Groups[1].Value, out int pVal))
                    inDrawing = pVal > 0;

                i = close + 1;
                continue;
            }

            if (inDrawing)
            {
                i++;
                continue;
            }

            if (raw[i] == '\\' && i + 1 < raw.Length)
            {
                char next = raw[i + 1];
                if (next == 'N' || next == 'n')
                {
                    sb.Append('\n');
                    i += 2;
                    continue;
                }
                if (next == 'h')
                {
                    sb.Append('\u00A0');
                    i += 2;
                    continue;
                }
            }

            sb.Append(raw[i]);
            i++;
        }

        string text = Regex.Replace(sb.ToString(), "<[^>]+>", string.Empty);
        text = WebUtility.HtmlDecode(text);
        string[] cleanedLines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
        return (string.Join('\n', cleanedLines), italic, bold, align);
    }

    private static (string Text, bool IsItalic, bool IsBold, int? AlignmentOverride) CleanSrtVttText(string raw)
    {
        bool italic = Regex.IsMatch(raw, @"<i\b[^>]*>", RegexOptions.IgnoreCase);
        bool bold = Regex.IsMatch(raw, @"<b\b[^>]*>", RegexOptions.IgnoreCase);
        int? align = null;

        var anMatch = Regex.Match(raw, @"\{\\an([1-9])\}");
        if (anMatch.Success)
            align = anMatch.Groups[1].Value[0] - '0';

        // Strip ASS override blocks and HTML/VTT tags
        string text = Regex.Replace(raw, @"\{[^}]*\}", string.Empty);
        text = Regex.Replace(text, @"<[^>]+>", string.Empty);
        text = WebUtility.HtmlDecode(text);

        string[] cleanedLines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
        return (string.Join('\n', cleanedLines), italic, bold, align);
    }

    private static bool TryParseFlexibleTime(string raw, out double seconds)
    {
        seconds = 0;
        string s = raw.Trim().Replace(',', '.');
        string[] parts = s.Split(':');

        if (parts.Length == 3)
        {
            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int h)) return false;
            if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m)) return false;
            if (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double sec)) return false;
            seconds = h * 3600.0 + m * 60.0 + sec;
            return true;
        }
        if (parts.Length == 2)
        {
            if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m)) return false;
            if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double sec)) return false;
            seconds = m * 60.0 + sec;
            return true;
        }
        return false;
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
        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });
        string err = await proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        if (proc.ExitCode != 0)
        {
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException($"Subtitle conversion failed:\n{err}");
        }
    }
}
