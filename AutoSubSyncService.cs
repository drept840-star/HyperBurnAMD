using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HyperBurnAMD;

/// <summary>
/// Manages detection, isolated installation, and headless CLI execution of
/// AutoSubSync (https://github.com/denizsafak/AutoSubSync, PyPI: assy, GPL-3.0).
/// Kept as an external process so HyperBurnAMD stays lightweight and MIT-clean.
/// </summary>
public sealed class AutoSubSyncService
{
    private static readonly string[] ValidEngines = { "ffsubsync", "alass", "autosubsync", "lapse" };

    private static readonly string ManagedConfigJson = JsonSerializer.Serialize(new
    {
        keep_log_records = false,
        auto_rename_bracket_paths = false,
        backup_subtitles_before_overwriting = false,
        sync_extracted_tracks_against_audio = true,
        skip_previously_processed_videos = false,
        add_tool_prefix = false,
        custom_suffix = ""
    });

    private readonly ConcurrentDictionary<int, Process> _activeProcesses = new();

    public static string ManagedInstallDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HyperBurnAMD", "autosubsync");

    public static string FallbackSyncedSubsDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HyperBurnAMD", "synced_subs");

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

    public async Task<AutoSubSyncInfo> DetectAsync(CancellationToken ct = default)
    {
        foreach (var (cliPath, sourceLabel) in EnumerateCliCandidates())
        {
            if (!File.Exists(cliPath)) continue;
            string? version = await TryReadCliVersionAsync(cliPath, ct);
            if (version != null)
            {
                return new AutoSubSyncInfo
                {
                    IsInstalled = true,
                    CliPath = cliPath,
                    Version = version,
                    SourceLabel = sourceLabel,
                    HasInstallerRuntime = true,
                    InstallerHint = $"{sourceLabel} ({cliPath})"
                };
            }
        }

        var runtime = await DetectInstallerRuntimeAsync(ct);
        return new AutoSubSyncInfo
        {
            IsInstalled = false,
            CliPath = "",
            Version = "",
            SourceLabel = "",
            HasInstallerRuntime = runtime.Kind != InstallerKind.None,
            InstallerHint = runtime.Hint
        };
    }

    public async Task<AutoSubSyncInfo> InstallAsync(
        IProgress<(string status, string? logLine)> progress, CancellationToken ct)
    {
        var runtime = await DetectInstallerRuntimeAsync(ct);
        if (runtime.Kind == InstallerKind.None)
        {
            throw new InvalidOperationException(
                "Neither uv nor Python (3.10–3.14) was found.\n\n" +
                "Install one in PowerShell and click Install again:\n" +
                "  • winget install astral-sh.uv  (recommended)\n" +
                "  • or winget install Python.Python.3.13\n\n" +
                "Or install AutoSubSync manually:\n" +
                "  uv tool install assy   (or: pip install assy)");
        }

        Directory.CreateDirectory(ManagedInstallDir);
        string venvDir = Path.Combine(ManagedInstallDir, "venv");
        string venvPython = Path.Combine(venvDir, "Scripts", "python.exe");
        string excludesFile = Path.Combine(ManagedInstallDir, "uv_excludes.txt");

        try
        {
            if (runtime.Kind == InstallerKind.Uv)
            {
                progress.Report(("Creating isolated Python environment via uv...", $"Using uv: {runtime.Executable}"));
                await RunToolStreamingAsync(
                    runtime.Executable,
                    new[] { "venv", "--clear", "--python", ">=3.10,<3.15", venvDir },
                    ManagedInstallDir,
                    progress,
                    "Setting up venv...",
                    ct);

                // AutoSubSync's pyproject excludes abandoned PySoundFile so it does not shadow soundfile's libsndfile.
                await File.WriteAllTextAsync(excludesFile, "pysoundfile\n", new UTF8Encoding(false), ct);

                progress.Report(("Installing AutoSubSync (assy) — may take a minute...", "Running uv pip install assy (excluding pysoundfile)..."));
                int installExit = await RunToolStreamingAsync(
                    runtime.Executable,
                    new[] { "pip", "install", "--python", venvPython, "--excludes", excludesFile, "assy" },
                    ManagedInstallDir,
                    progress,
                    "Installing packages...",
                    ct,
                    throwOnError: false);

                if (installExit != 0)
                {
                    ct.ThrowIfCancellationRequested();
                    // Fallback for older uv versions that do not support --excludes.
                    progress.Report(("Retrying install with compatibility mode...", "uv --excludes failed; retrying standard install + soundfile fix..."));
                    await RunToolStreamingAsync(
                        runtime.Executable,
                        new[] { "pip", "install", "--python", venvPython, "assy" },
                        ManagedInstallDir,
                        progress,
                        "Installing assy...",
                        ct);
                    await RunToolStreamingAsync(
                        runtime.Executable,
                        new[] { "pip", "uninstall", "--python", venvPython, "pysoundfile" },
                        ManagedInstallDir,
                        progress,
                        "Removing legacy pysoundfile...",
                        ct,
                        throwOnError: false);
                    await RunToolStreamingAsync(
                        runtime.Executable,
                        new[] { "pip", "install", "--python", venvPython, "--reinstall", "--no-deps", "soundfile>=0.13.1" },
                        ManagedInstallDir,
                        progress,
                        "Repairing soundfile...",
                        ct);
                }
            }
            else
            {
                progress.Report(("Creating isolated Python environment...", $"Using Python: {runtime.Executable} {string.Join(' ', runtime.PrefixArgs)}"));
                var venvArgs = runtime.PrefixArgs.Concat(new[] { "-m", "venv", "--clear", venvDir }).ToArray();
                await RunToolStreamingAsync(runtime.Executable, venvArgs, ManagedInstallDir, progress, "Setting up venv...", ct);

                progress.Report(("Installing AutoSubSync (assy) — may take 1–3 minutes...", "Running pip install assy..."));
                await RunToolStreamingAsync(
                    venvPython,
                    new[] { "-m", "pip", "install", "--disable-pip-version-check", "assy" },
                    ManagedInstallDir,
                    progress,
                    "Installing assy...",
                    ct);

                progress.Report(("Ensuring maintained soundfile library...", "Removing legacy pysoundfile if present..."));
                await RunToolStreamingAsync(
                    venvPython,
                    new[] { "-m", "pip", "uninstall", "-y", "pysoundfile" },
                    ManagedInstallDir,
                    progress,
                    "Cleaning legacy pysoundfile...",
                    ct,
                    throwOnError: false);
                await RunToolStreamingAsync(
                    venvPython,
                    new[] { "-m", "pip", "install", "--disable-pip-version-check", "--force-reinstall", "--no-deps", "soundfile>=0.13.1" },
                    ManagedInstallDir,
                    progress,
                    "Verifying soundfile...",
                    ct);
            }
        }
        catch
        {
            TryDeleteFile(excludesFile);
            string expectedCli = Path.Combine(venvDir, "Scripts", "assy-cli.exe");
            if (!File.Exists(expectedCli))
                TryDeleteDirectory(venvDir);
            throw;
        }
        finally
        {
            TryDeleteFile(excludesFile);
        }

        progress.Report(("Verifying assy-cli installation...", null));
        var verified = await DetectAsync(ct);
        if (!verified.IsInstalled)
            throw new InvalidOperationException("AutoSubSync installation finished, but assy-cli.exe could not be verified.");

        progress.Report(($"AutoSubSync v{verified.Version} ready!", $"Verified {verified.CliPath} (v{verified.Version})"));
        return verified;
    }

    public async Task<AutoSubSyncResult> SyncAsync(
        AutoSubSyncInfo info,
        AutoSubSyncRequest request,
        IProgress<(string status, string? logLine)> progress,
        CancellationToken ct)
    {
        if (!info.IsInstalled || string.IsNullOrWhiteSpace(info.CliPath) || !File.Exists(info.CliPath))
            throw new InvalidOperationException("AutoSubSync (assy-cli) is not installed yet.");
        if (!File.Exists(request.VideoPath))
            throw new FileNotFoundException("Video file not found.", request.VideoPath);
        if (!File.Exists(request.SubtitlePath))
            throw new FileNotFoundException("Subtitle file not found.", request.SubtitlePath);

        string engine = (request.Engine ?? "ffsubsync").Trim().ToLowerInvariant();
        if (!ValidEngines.Contains(engine))
            engine = "ffsubsync";

        if (engine == "alass" && (request.VideoPath.Contains('[') || request.VideoPath.Contains(']')))
        {
            throw new InvalidOperationException(
                "ALASS cannot open video paths containing '[' or ']'.\n" +
                "Switch engine to ffsubsync, autosubsync, or lapse — or remove brackets from the video path.");
        }

        string workDir = Path.Combine(Path.GetTempPath(), "HyperBurnAMD", $"assy_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}");
        Directory.CreateDirectory(workDir);

        try
        {
            string configPath = Path.Combine(workDir, "config.json");
            await File.WriteAllTextAsync(configPath, ManagedConfigJson, new UTF8Encoding(false), ct);

            string effectiveSubPath = request.SubtitlePath;
            string effectiveOutPath = request.OutputPath;
            bool stagedOutput = false;

            if (engine == "alass" && ContainsBrackets(request.SubtitlePath))
            {
                string ext = Path.GetExtension(request.SubtitlePath);
                string prefix = request.IsExtractedEmbeddedTrack ? "extracted_track0_und" : "input_sub";
                effectiveSubPath = Path.Combine(workDir, prefix + ext);
                File.Copy(request.SubtitlePath, effectiveSubPath, overwrite: true);
                progress.Report(("Staging subtitle without brackets for ALASS...", "Copied input subtitle to bracket-free temp path for ALASS."));
            }

            if (engine == "alass" && ContainsBrackets(request.OutputPath))
            {
                string ext = Path.GetExtension(request.OutputPath);
                effectiveOutPath = Path.Combine(workDir, "synced_out" + ext);
                stagedOutput = true;
            }
            else
            {
                string? outDir = Path.GetDirectoryName(effectiveOutPath);
                if (!string.IsNullOrEmpty(outDir))
                    Directory.CreateDirectory(outDir);
            }

            // Never use an embedded subtitle track as reference when syncing an extracted embedded track.
            bool useEmbeddedRef = request.UseEmbeddedReference && !request.IsExtractedEmbeddedTrack;

            var args = new[]
            {
                "--config-file", configPath,
                "--no-color",
                "sync",
                request.VideoPath,
                effectiveSubPath,
                "-o", effectiveOutPath,
                "-t", engine,
                "--encoding", "utf_8_sig",
                "--no-prefix",
                useEmbeddedRef ? "--embedded-subtitles" : "--no-embedded-subtitles",
                "--json"
            };

            string? ffmpegDir = !string.IsNullOrWhiteSpace(request.FfmpegPath)
                ? Path.GetDirectoryName(request.FfmpegPath)
                : null;

            var psi = CreateUtf8ProcessStartInfo(info.CliPath, workDir, ffmpegDir);
            foreach (string a in args) psi.ArgumentList.Add(a);

            progress.Report(($"Syncing with {engine}...", $"AutoSubSync ({engine}): {Path.GetFileName(request.SubtitlePath)} → {Path.GetFileName(request.VideoPath)}"));

            var sw = Stopwatch.StartNew();
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start assy-cli.");
            _activeProcesses[proc.Id] = proc;

            using var reg = ct.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            });

            var stdoutSb = new StringBuilder();
            var stderrTail = new Queue<string>(16);
            object errLock = new();

            var stdoutTask = Task.Run(async () =>
            {
                while (await proc.StandardOutput.ReadLineAsync() is { } line)
                    stdoutSb.AppendLine(line);
            });

            var stderrTask = Task.Run(async () =>
            {
                while (await proc.StandardError.ReadLineAsync() is { } rawLine)
                {
                    string clean = StripAnsi(rawLine).Trim();
                    if (string.IsNullOrEmpty(clean)) continue;
                    lock (errLock)
                    {
                        if (stderrTail.Count >= 16) stderrTail.Dequeue();
                        stderrTail.Enqueue(clean);
                    }
                    string shortStatus = clean.Length > 72 ? clean[..72] + "…" : clean;
                    progress.Report((shortStatus, $"[assy] {clean}"));
                }
            });

            try
            {
                await proc.WaitForExitAsync(ct);
                await Task.WhenAll(stdoutTask, stderrTask);
            }
            finally
            {
                _activeProcesses.TryRemove(proc.Id, out _);
            }

            sw.Stop();
            ct.ThrowIfCancellationRequested();

            var parsed = ParseJsonResult(stdoutSb.ToString());
            if (parsed != null)
            {
                if (!parsed.Ok)
                {
                    return new AutoSubSyncResult
                    {
                        Ok = false,
                        ToolUsed = string.IsNullOrWhiteSpace(parsed.ToolUsed) ? engine : parsed.ToolUsed,
                        Message = string.IsNullOrWhiteSpace(parsed.Message) ? BuildErrorFromStderr(stderrTail, errLock, proc.ExitCode) : parsed.Message,
                        ElapsedMs = parsed.ElapsedMs > 0 ? parsed.ElapsedMs : (int)sw.ElapsedMilliseconds,
                        NeedsReview = parsed.NeedsReview,
                        Cancelled = parsed.Cancelled
                    };
                }

                string producedPath = !string.IsNullOrWhiteSpace(parsed.OutputPath) ? parsed.OutputPath : effectiveOutPath;
                if (!File.Exists(producedPath) || new FileInfo(producedPath).Length == 0)
                {
                    return new AutoSubSyncResult
                    {
                        Ok = false,
                        ToolUsed = string.IsNullOrWhiteSpace(parsed.ToolUsed) ? engine : parsed.ToolUsed,
                        Message = "AutoSubSync reported success, but no output subtitle file was created.",
                        ElapsedMs = (int)sw.ElapsedMilliseconds
                    };
                }

                string finalPath = request.OutputPath;
                if (stagedOutput || !PathsEqual(producedPath, finalPath))
                {
                    string? finalDir = Path.GetDirectoryName(finalPath);
                    if (!string.IsNullOrEmpty(finalDir))
                        Directory.CreateDirectory(finalDir);
                    File.Copy(producedPath, finalPath, overwrite: true);
                }

                return new AutoSubSyncResult
                {
                    Ok = true,
                    OutputPath = finalPath,
                    ToolUsed = string.IsNullOrWhiteSpace(parsed.ToolUsed) ? engine : parsed.ToolUsed,
                    Message = parsed.Message,
                    ElapsedMs = parsed.ElapsedMs > 0 ? parsed.ElapsedMs : (int)sw.ElapsedMilliseconds,
                    NeedsReview = parsed.NeedsReview
                };
            }

            if (proc.ExitCode != 0)
            {
                return new AutoSubSyncResult
                {
                    Ok = false,
                    ToolUsed = engine,
                    Message = BuildErrorFromStderr(stderrTail, errLock, proc.ExitCode),
                    ElapsedMs = (int)sw.ElapsedMilliseconds
                };
            }

            if (File.Exists(effectiveOutPath) && new FileInfo(effectiveOutPath).Length > 0)
            {
                if (stagedOutput)
                {
                    string? finalDir = Path.GetDirectoryName(request.OutputPath);
                    if (!string.IsNullOrEmpty(finalDir))
                        Directory.CreateDirectory(finalDir);
                    File.Copy(effectiveOutPath, request.OutputPath, overwrite: true);
                }

                return new AutoSubSyncResult
                {
                    Ok = true,
                    OutputPath = request.OutputPath,
                    ToolUsed = engine,
                    ElapsedMs = (int)sw.ElapsedMilliseconds
                };
            }

            return new AutoSubSyncResult
            {
                Ok = false,
                ToolUsed = engine,
                Message = BuildErrorFromStderr(stderrTail, errLock, proc.ExitCode),
                ElapsedMs = (int)sw.ElapsedMilliseconds
            };
        }
        finally
        {
            TryDeleteDirectory(workDir);
        }
    }

    public static async Task<string> ExtractEmbeddedSubtitleForSyncAsync(
        string ffmpegPath, string videoPath, SubtitleTrackInfo track, string workDir, CancellationToken ct)
    {
        Directory.CreateDirectory(workDir);
        string safeLang = SanitizeFileToken(string.IsNullOrWhiteSpace(track.Language) ? "und" : track.Language);
        string codec = (track.Codec ?? "").ToLowerInvariant();
        (string ext, string outCodec) = codec switch
        {
            "ass" => (".ass", "ass"),
            "ssa" => (".ssa", "ass"),
            "webvtt" => (".vtt", "webvtt"),
            _ => (".srt", "srt")
        };

        // Keep the "extracted_track" prefix so AutoSubSync treats it as an extracted track (audio-only sync).
        string outPath = Path.Combine(workDir, $"extracted_track{track.TrackIndex}_{safeLang}{ext}");
        var psi = CreateUtf8ProcessStartInfo(ffmpegPath, workDir, Path.GetDirectoryName(ffmpegPath));
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-nostdin");
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-loglevel"); psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-i"); psi.ArgumentList.Add(videoPath);
        psi.ArgumentList.Add("-map"); psi.ArgumentList.Add($"0:s:{track.TrackIndex}");
        psi.ArgumentList.Add("-c:s"); psi.ArgumentList.Add(outCodec);
        psi.ArgumentList.Add(outPath);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start FFmpeg to extract embedded subtitle.");
        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });

        string stderr = await proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        ct.ThrowIfCancellationRequested();

        if (proc.ExitCode != 0 || !File.Exists(outPath) || new FileInfo(outPath).Length == 0)
            throw new InvalidOperationException($"Could not extract embedded subtitle track #{track.TrackIndex + 1}:\n{stderr.Trim()}");

        return outPath;
    }

    public static string BuildSyncedOutputPath(
        string videoPath, string sourceSubPath, string engine, bool isEmbeddedTrack, SubtitleTrackInfo? embeddedTrack)
    {
        string safeEngine = ValidEngines.Contains(engine.ToLowerInvariant()) ? engine.ToLowerInvariant() : "ffsubsync";
        string ext = Path.GetExtension(sourceSubPath);
        if (string.IsNullOrWhiteSpace(ext)) ext = ".srt";

        string targetDir;
        string baseName;

        if (isEmbeddedTrack && embeddedTrack != null)
        {
            targetDir = Path.GetDirectoryName(videoPath) ?? FallbackSyncedSubsDir;
            string safeLang = SanitizeFileToken(string.IsNullOrWhiteSpace(embeddedTrack.Language) ? "und" : embeddedTrack.Language);
            baseName = $"{Path.GetFileNameWithoutExtension(videoPath)}.track{embeddedTrack.TrackIndex + 1}_{safeLang}";
        }
        else
        {
            targetDir = Path.GetDirectoryName(sourceSubPath) ?? Path.GetDirectoryName(videoPath) ?? FallbackSyncedSubsDir;
            baseName = Path.GetFileNameWithoutExtension(sourceSubPath);
        }

        if (!IsDirectoryWritable(targetDir))
        {
            Directory.CreateDirectory(FallbackSyncedSubsDir);
            targetDir = FallbackSyncedSubsDir;
        }

        string candidate = Path.Combine(targetDir, $"{baseName}.synced.{safeEngine}{ext}");
        if (PathsEqual(candidate, sourceSubPath))
            candidate = Path.Combine(targetDir, $"{baseName}.synced.{safeEngine}_out{ext}");

        return candidate;
    }

    private enum InstallerKind { None, Uv, Python }

    private sealed record InstallerRuntime(InstallerKind Kind, string Executable, string[] PrefixArgs, string Hint);

    private static async Task<InstallerRuntime> DetectInstallerRuntimeAsync(CancellationToken ct)
    {
        string? uvPath = FindExecutableOnSystem("uv.exe", new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "hermes", "bin"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "uv")
        });
        if (!string.IsNullOrEmpty(uvPath))
            return new InstallerRuntime(InstallerKind.Uv, uvPath, Array.Empty<string>(), "uv detected — ready for 1-click install");

        // Try Windows Python launcher with supported versions (3.10–3.14) first.
        string? pyLauncher = FindExecutableOnSystem("py.exe", Array.Empty<string>());
        if (!string.IsNullOrEmpty(pyLauncher))
        {
            foreach (string verFlag in new[] { "-3.13", "-3.12", "-3.11", "-3.14", "-3.10" })
            {
                string? ver = await TryReadPythonVersionAsync(pyLauncher, new[] { verFlag }, ct);
                if (ver != null)
                    return new InstallerRuntime(InstallerKind.Python, pyLauncher, new[] { verFlag }, $"Python {ver} detected — ready for 1-click install");
            }
        }

        string? pythonPath = FindExecutableOnSystem("python.exe", Array.Empty<string>());
        if (!string.IsNullOrEmpty(pythonPath))
        {
            string? ver = await TryReadPythonVersionAsync(pythonPath, Array.Empty<string>(), ct);
            if (ver != null)
                return new InstallerRuntime(InstallerKind.Python, pythonPath, Array.Empty<string>(), $"Python {ver} detected — ready for 1-click install");
        }

        return new InstallerRuntime(InstallerKind.None, "", Array.Empty<string>(), "Requires uv or Python 3.10–3.14 (winget install astral-sh.uv)");
    }

    private static async Task<string?> TryReadPythonVersionAsync(string exe, string[] prefixArgs, CancellationToken ct)
    {
        try
        {
            var psi = CreateUtf8ProcessStartInfo(exe, null, null);
            foreach (string a in prefixArgs) psi.ArgumentList.Add(a);
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("import sys; print(f'{sys.version_info.major}.{sys.version_info.minor}.{sys.version_info.micro}') if (3,10) <= sys.version_info[:2] <= (3,14) else print('UNSUPPORTED')");

            using var proc = Process.Start(psi);
            if (proc == null) return null;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(6));
            string stdout = (await proc.StandardOutput.ReadToEndAsync(timeoutCts.Token)).Trim();
            await proc.WaitForExitAsync(timeoutCts.Token);

            if (proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(stdout) && stdout != "UNSUPPORTED" && char.IsDigit(stdout[0]))
                return stdout;
        }
        catch { }
        return null;
    }

    private static async Task<string?> TryReadCliVersionAsync(string cliPath, CancellationToken ct)
    {
        try
        {
            var psi = CreateUtf8ProcessStartInfo(cliPath, null, null);
            psi.ArgumentList.Add("--no-color");
            psi.ArgumentList.Add("version");

            using var proc = Process.Start(psi);
            if (proc == null) return null;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));
            var outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await Task.WhenAll(outTask, errTask, proc.WaitForExitAsync(timeoutCts.Token));

            string outText = outTask.Result.Trim();
            if (proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(outText))
                return outText.Split('\n').LastOrDefault()?.Trim() ?? outText;
        }
        catch { }
        return null;
    }

    private static IEnumerable<(string path, string sourceLabel)> EnumerateCliCandidates()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static bool AddIfNew(HashSet<string> set, string path)
        {
            try { return set.Add(Path.GetFullPath(path)); }
            catch { return false; }
        }

        string portable = Path.Combine(AppContext.BaseDirectory, "bin", "autosubsync", "venv", "Scripts", "assy-cli.exe");
        if (AddIfNew(seen, portable)) yield return (portable, "Portable venv");

        string managed = Path.Combine(ManagedInstallDir, "venv", "Scripts", "assy-cli.exe");
        if (AddIfNew(seen, managed)) yield return (managed, "Managed venv");

        string uvTools = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "assy-cli.exe");
        if (AddIfNew(seen, uvTools)) yield return (uvTools, "uv tools");

        string uvToolEnv = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "uv", "tools", "assy", "Scripts", "assy-cli.exe");
        if (AddIfNew(seen, uvToolEnv)) yield return (uvToolEnv, "uv tools");

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (string rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string dir = rawDir.Trim().Trim('"');
                if (string.IsNullOrEmpty(dir)) continue;
                string cand = Path.Combine(dir, "assy-cli.exe");
                if (AddIfNew(seen, cand)) yield return (cand, "System PATH");
            }
        }

        string[] pyRoots =
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Python"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Python")
        };
        foreach (string root in pyRoots)
        {
            if (!Directory.Exists(root)) continue;
            string[] subDirs;
            try { subDirs = Directory.GetDirectories(root, "Python3*"); }
            catch { continue; }
            foreach (string sub in subDirs.OrderByDescending(s => s))
            {
                string cand = Path.Combine(sub, "Scripts", "assy-cli.exe");
                if (AddIfNew(seen, cand)) yield return (cand, "Python Scripts");
            }
        }
    }

    private static string? FindExecutableOnSystem(string exeName, string[] extraDirs)
    {
        foreach (string dir in extraDirs)
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            string cand = Path.Combine(dir, exeName);
            if (File.Exists(cand)) return cand;
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (string rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string cand = Path.Combine(rawDir.Trim().Trim('"'), exeName);
                    if (File.Exists(cand)) return cand;
                }
                catch { }
            }
        }
        return null;
    }

    private async Task<int> RunToolStreamingAsync(
        string exe,
        string[] args,
        string workDir,
        IProgress<(string status, string? logLine)> progress,
        string fallbackStatus,
        CancellationToken ct,
        bool throwOnError = true)
    {
        var psi = CreateUtf8ProcessStartInfo(exe, workDir, null);
        foreach (string a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {Path.GetFileName(exe)}.");
        _activeProcesses[proc.Id] = proc;

        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });

        var tail = new Queue<string>(16);
        object lockObj = new();

        async Task PumpAsync(StreamReader reader)
        {
            while (await reader.ReadLineAsync() is { } rawLine)
            {
                string clean = StripAnsi(rawLine).Trim();
                if (string.IsNullOrEmpty(clean)) continue;
                lock (lockObj)
                {
                    if (tail.Count >= 16) tail.Dequeue();
                    tail.Enqueue(clean);
                }
                string status = clean.Length > 70 ? clean[..70] + "…" : clean;
                progress.Report((string.IsNullOrEmpty(status) ? fallbackStatus : status, $"[setup] {clean}"));
            }
        }

        try
        {
            var tOut = PumpAsync(proc.StandardOutput);
            var tErr = PumpAsync(proc.StandardError);
            await proc.WaitForExitAsync(ct);
            await Task.WhenAll(tOut, tErr);
        }
        finally
        {
            _activeProcesses.TryRemove(proc.Id, out _);
        }

        if (throwOnError)
        {
            ct.ThrowIfCancellationRequested();
            if (proc.ExitCode != 0)
            {
                string detail;
                lock (lockObj) detail = string.Join(Environment.NewLine, tail);
                throw new InvalidOperationException($"{Path.GetFileName(exe)} exited with code {proc.ExitCode}:\n{detail}");
            }
        }

        return proc.ExitCode;
    }

    private static ProcessStartInfo CreateUtf8ProcessStartInfo(string exe, string? workDir, string? prependPathDir)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (!string.IsNullOrWhiteSpace(workDir) && Directory.Exists(workDir))
            psi.WorkingDirectory = workDir;

        psi.Environment["PYTHONUTF8"] = "1";
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        psi.Environment["NO_COLOR"] = "1";

        if (!string.IsNullOrWhiteSpace(prependPathDir) && Directory.Exists(prependPathDir))
        {
            string existing = Environment.GetEnvironmentVariable("PATH") ?? "";
            psi.Environment["PATH"] = prependPathDir + Path.PathSeparator + existing;
        }
        return psi;
    }

    private static AutoSubSyncResult? ParseJsonResult(string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout)) return null;

        string[] lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (int i = lines.Length - 1; i >= 0; i--)
        {
            string line = lines[i];
            if (!line.StartsWith('{') || !line.EndsWith('}')) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (!root.TryGetProperty("ok", out var okEl)) continue;

                return new AutoSubSyncResult
                {
                    Ok = okEl.ValueKind == JsonValueKind.True,
                    OutputPath = root.TryGetProperty("output", out var outEl) && outEl.ValueKind == JsonValueKind.String ? outEl.GetString() ?? "" : "",
                    ToolUsed = root.TryGetProperty("tool", out var toolEl) && toolEl.ValueKind == JsonValueKind.String ? toolEl.GetString() ?? "" : "",
                    Message = root.TryGetProperty("message", out var msgEl) && msgEl.ValueKind == JsonValueKind.String ? msgEl.GetString() ?? "" : "",
                    ElapsedMs = root.TryGetProperty("elapsed_ms", out var elEl) && elEl.TryGetInt32(out int ms) ? ms : 0,
                    NeedsReview = root.TryGetProperty("needs_review", out var nrEl) && nrEl.ValueKind == JsonValueKind.True,
                    Cancelled = root.TryGetProperty("cancelled", out var cEl) && cEl.ValueKind == JsonValueKind.True
                };
            }
            catch { }
        }
        return null;
    }

    private static string BuildErrorFromStderr(Queue<string> tail, object errLock, int exitCode)
    {
        string details;
        lock (errLock)
            details = string.Join(Environment.NewLine, tail.TakeLast(6));
        return string.IsNullOrWhiteSpace(details)
            ? $"assy-cli exited with code {exitCode}."
            : $"assy-cli exited with code {exitCode}:\n{details}";
    }

    private static string StripAnsi(string s) =>
        Regex.Replace(s, @"\x1B\[[0-9;]*[A-Za-z]", string.Empty);

    private static bool ContainsBrackets(string path) =>
        path.Contains('[') || path.Contains(']');

    private static string SanitizeFileToken(string s)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(s.Where(c => !invalid.Contains(c) && c != '[' && c != ']').ToArray()).Trim();
        return string.IsNullOrEmpty(clean) ? "und" : clean;
    }

    private static bool PathsEqual(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
    }

    private static bool IsDirectoryWritable(string dir)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return false;
            string probe = Path.Combine(dir, $".hb_probe_{Guid.NewGuid():N}");
            using (File.Create(probe, 1, FileOptions.DeleteOnClose)) { }
            return true;
        }
        catch { return false; }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }
}
