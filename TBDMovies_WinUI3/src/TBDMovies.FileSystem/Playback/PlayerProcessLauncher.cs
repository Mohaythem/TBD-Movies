using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using TBDMovies.Application.Playback;
using TBDMovies.Domain.Media;
using TBDMovies.Domain.Playback;
using TBDMovies.FileSystem.Playback.Trackers;
using TBDMovies.FileSystem.Safety;

namespace TBDMovies.FileSystem.Playback;

public sealed record DetectedPlayerInfo(
    MediaPlayerType PlayerType,
    string DisplayName,
    string ExecutablePath);

public sealed class PlayerProcessLauncher : IPlayerProcessLauncher
{
    public static readonly PlayerProcessLauncher Shared = new();

    public async Task<bool> LaunchAndTrackAsync(
        string mediaPath,
        double startPositionSeconds,
        double? totalDurationSeconds,
        MediaPlayerType playerType,
        string? customPlayerPath,
        string? customArgsTemplate,
        Func<double, double?, Task> onPlaybackEnded,
        CancellationToken cancellationToken = default,
        Func<double, double?, bool, Task>? onProgressTick = null,
        string? subtitleFilePath = null)
    {
        // A-M6: launch prep is synchronous filesystem/registry work (File.Exists on
        // the media/subtitle/player paths, MPC INI read/write). UI callers await this
        // from click handlers, so a dead NAS share froze the window for the SMB
        // timeout. Run the whole prep + Process.Start off the caller thread.
        try
        {
            return await Task.Run(
                () => LaunchAndTrackCore(
                    mediaPath, startPositionSeconds, totalDurationSeconds, playerType,
                    customPlayerPath, customArgsTemplate, onPlaybackEnded,
                    cancellationToken, onProgressTick, subtitleFilePath),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private bool LaunchAndTrackCore(
        string mediaPath,
        double startPositionSeconds,
        double? totalDurationSeconds,
        MediaPlayerType playerType,
        string? customPlayerPath,
        string? customArgsTemplate,
        Func<double, double?, Task> onPlaybackEnded,
        CancellationToken cancellationToken,
        Func<double, double?, bool, Task>? onProgressTick,
        string? subtitleFilePath)
    {
        // A-L3: never launch a player for an already-cancelled start (the tracking
        // task would never run and onPlaybackEnded would never fire).
        if (cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(mediaPath) ||
            mediaPath.IndexOf('"') >= 0 || // '"' is illegal in NTFS names; reject explicitly so argv quoting can assume it (SEC-L2)
            !File.Exists(mediaPath) ||
            !MediaFormatPolicy.IsSupportedVideoPath(mediaPath) ||
            PathPolicy.HasAlternateDataStream(mediaPath))
        {
            return false;
        }

        var safeSubtitlePath = IsSafeSubtitleFile(subtitleFilePath) ? subtitleFilePath : null;
        if (totalDurationSeconds is double duration && (!double.IsFinite(duration) || duration <= 0))
        {
            totalDurationSeconds = null;
        }
        // A-M1/A-M2: a corrupt/NaN/huge saved position must not reach the player argv
        // ("--start=NaN", FormatHms overflow), and a start at/past the known duration
        // restarts from 0 instead of seeking past EOF into an instant false "watched".
        startPositionSeconds = ClampStartPositionSeconds(startPositionSeconds, totalDurationSeconds);

        ProcessStartInfo startInfo;
        var useShell = false;
        IPlayerTimelineTracker? tracker = null;

        switch (playerType)
        {
            case MediaPlayerType.Vlc:
                (startInfo, useShell, tracker) = BuildKnownPlayerLaunchConfig(
                    MediaPlayerType.Vlc, ResolveVlcPath(), mediaPath, startPositionSeconds, safeSubtitlePath);
                break;

            case MediaPlayerType.Mpc:
                (startInfo, useShell, tracker) = BuildKnownPlayerLaunchConfig(
                    MediaPlayerType.Mpc, ResolveMpcPath(), mediaPath, startPositionSeconds, safeSubtitlePath);
                break;

            case MediaPlayerType.Mpv:
                (startInfo, useShell, tracker) = BuildKnownPlayerLaunchConfig(
                    MediaPlayerType.Mpv, ResolveMpvPath(), mediaPath, startPositionSeconds, safeSubtitlePath);
                break;

            case MediaPlayerType.Custom when !string.IsNullOrWhiteSpace(customPlayerPath):
                if (!IsPermittedCustomPlayerPath(customPlayerPath))
                {
                    Trace.WriteLine($"[PlayerProcessLauncher] Custom player path '{customPlayerPath}' is rejected due to unsafe script extension.");
                    return false;
                }
                // A-L7: expand %ProgramFiles%-style variables like the registry path does.
                var normalizedCustomPath = Environment.ExpandEnvironmentVariables(customPlayerPath.Trim().Trim('"'));
                // An explicitly configured args template wins over known-player detection;
                // silently dropping the user's template would change their launch behavior.
                var detectedCustomPlayer = string.IsNullOrWhiteSpace(customArgsTemplate)
                    ? DetectKnownPlayerType(normalizedCustomPath)
                    : null;
                if (detectedCustomPlayer.HasValue)
                {
                    (startInfo, useShell, tracker) = BuildKnownPlayerLaunchConfig(
                        detectedCustomPlayer.Value, normalizedCustomPath, mediaPath, startPositionSeconds, safeSubtitlePath);
                }
                else
                {
                    var customArgs = BuildArguments(mediaPath, startPositionSeconds, playerType, customArgsTemplate, safeSubtitlePath);
                    useShell = IsWindowsAppsPath(normalizedCustomPath);
                    startInfo = new ProcessStartInfo(normalizedCustomPath, customArgs) { UseShellExecute = useShell };
                }
                break;

            default:
                if (ResolveDefaultAssociatedPlayer(mediaPath) is { } associatedPlayer)
                {
                    (startInfo, useShell, tracker) = BuildKnownPlayerLaunchConfig(
                        associatedPlayer.PlayerType, associatedPlayer.ExecutablePath, mediaPath, startPositionSeconds, safeSubtitlePath);
                }
                else
                {
                    useShell = true;
                    startInfo = new ProcessStartInfo(mediaPath) { UseShellExecute = true };
                    tracker = new WindowsMediaTimelineTracker();
                }
                break;
        }

        var startTime = DateTimeOffset.UtcNow;
        Process? process;

        try
        {
            process = Process.Start(startInfo);
        }
        catch (System.ComponentModel.Win32Exception ex) when (!useShell)
        {
            Trace.WriteLine($"[PlayerProcessLauncher] Direct launch failed with Win32 error (0x{ex.NativeErrorCode:X8}). Retrying with UseShellExecute = true.");
            try
            {
                var shellStartInfo = new ProcessStartInfo(startInfo.FileName, startInfo.Arguments)
                {
                    UseShellExecute = true
                };
                useShell = true;
                process = Process.Start(shellStartInfo);
            }
            catch (Exception fallbackEx)
            {
                Trace.WriteLine($"[PlayerProcessLauncher] Shell fallback launch failed: {fallbackEx.Message}");
                try
                {
                    useShell = true;
                    tracker = new WindowsMediaTimelineTracker();
                    process = Process.Start(new ProcessStartInfo(mediaPath) { UseShellExecute = true });
                }
                catch (Exception mediaLaunchEx)
                {
                    Trace.WriteLine($"[PlayerProcessLauncher] Default media launch failed: {mediaLaunchEx.Message}");
                    return false;
                }
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[PlayerProcessLauncher] Player process start threw: {ex.Message}");
            if (!useShell)
            {
                try
                {
                    useShell = true;
                    tracker = new WindowsMediaTimelineTracker();
                    process = Process.Start(new ProcessStartInfo(mediaPath) { UseShellExecute = true });
                }
                catch (Exception mediaLaunchEx)
                {
                    Trace.WriteLine($"[PlayerProcessLauncher] Default media launch failed: {mediaLaunchEx.Message}");
                    return false;
                }
            }
            else
            {
                return false;
            }
        }

        if (process is null && tracker is null)
        {
            return true;
        }

        // Background monitor for player process exit and timeline tracking
        _ = Task.Run(async () =>
        {
            try
            {
                if (tracker != null)
                {
                    await using (tracker.ConfigureAwait(false))
                    {
                        await RunTrackingLoopAsync(process, tracker, mediaPath, startPositionSeconds, totalDurationSeconds, startTime, useShell, onPlaybackEnded, onProgressTick, cancellationToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    await RunTrackingLoopAsync(process, null, mediaPath, startPositionSeconds, totalDurationSeconds, startTime, useShell, onPlaybackEnded, onProgressTick, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Trace.WriteLine($"[PlayerProcessLauncher] Background tracking error: {ex}");
            }
            // A-L3: do not pass the start token to Task.Run — an already-cancelled
            // token would skip the tracking task entirely (process launched,
            // onPlaybackEnded never fires). The loop still observes the token.
        }, CancellationToken.None);

        return true;
    }

    public static bool IsWindowsAppsPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        return path.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase) ||
               path.Contains(@"/WindowsApps/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool SafeHasExited(Process? process)
    {
        if (process is null) return false;
        try
        {
            return process.HasExited;
        }
        catch
        {
            return true;
        }
    }

    public static async Task RunTrackingLoopAsync(
        Process? process,
        IPlayerTimelineTracker? tracker,
        string mediaPath,
        double startPositionSeconds,
        double? totalDurationSeconds,
        DateTimeOffset startTime,
        bool useShell,
        Func<double, double?, Task>? onPlaybackEnded,
        Func<double, double?, bool, Task>? onProgressTick,
        CancellationToken cancellationToken,
        int pollIntervalMs = 1000)
    {
        using (process)
        {
            var lastReportedPosition = ClampStartPositionSeconds(startPositionSeconds, totalDurationSeconds);
            var lastSavedPosition = lastReportedPosition;
            var lastSavedTime = DateTimeOffset.UtcNow;
            var wasPaused = false;
            var hadActiveSession = false;
            var consecutiveNulls = 0;

            async Task FlushProgressAsync(double position, double? duration, bool isPaused)
            {
                if (onProgressTick != null)
                {
                    try
                    {
                        await onProgressTick(position, duration, isPaused).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Trace.WriteLine($"[PlayerProcessLauncher] onProgressTick error: {ex.Message}");
                    }
                }
                lastSavedPosition = position;
                lastSavedTime = DateTimeOffset.UtcNow;
            }

            var exitTask = (process != null && (tracker == null || !useShell))
                ? process.WaitForExitAsync(cancellationToken)
                : null;

            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    if (tracker == null && process == null)
                    {
                        break;
                    }

                    if (process != null && !useShell && SafeHasExited(process))
                    {
                        break;
                    }

                    var delayTask = Task.Delay(pollIntervalMs > 0 ? pollIntervalMs : 1000, cancellationToken);

                    if (exitTask != null)
                    {
                        var completed = await Task.WhenAny(exitTask, delayTask).ConfigureAwait(false);
                        if (completed == exitTask)
                        {
                            break;
                        }
                    }
                    else
                    {
                        await delayTask.ConfigureAwait(false);
                    }

                    if (tracker != null)
                    {
                        var snapshot = await tracker.PollAsync(cancellationToken).ConfigureAwait(false);
                        // A-L2: Math.Max(0, NaN) is NaN in the VLC/mpv trackers; an
                        // invalid snapshot counts as no snapshot, never as a position.
                        if (snapshot != null
                            && double.IsFinite(snapshot.PositionSeconds)
                            && snapshot.PositionSeconds >= 0)
                        {
                            hadActiveSession = true;
                            consecutiveNulls = 0;

                            if (snapshot.DurationSeconds.HasValue && snapshot.DurationSeconds.Value > 0
                                && double.IsFinite(snapshot.DurationSeconds.Value) && !totalDurationSeconds.HasValue)
                            {
                                totalDurationSeconds = snapshot.DurationSeconds;
                            }

                            var isSeekJump = Math.Abs(snapshot.PositionSeconds - lastReportedPosition) >= 5.0;
                            var isPauseTransition = (!wasPaused && snapshot.IsPaused);
                            var isResumeTransition = (wasPaused && !snapshot.IsPaused);
                            wasPaused = snapshot.IsPaused;
                            lastReportedPosition = snapshot.PositionSeconds;

                            if (isPauseTransition || isResumeTransition || isSeekJump)
                            {
                                await FlushProgressAsync(lastReportedPosition, totalDurationSeconds, snapshot.IsPaused).ConfigureAwait(false);
                            }
                            else
                            {
                                // Periodic save (every 5 seconds) if not paused and position changed
                                var elapsedSinceSave = (DateTimeOffset.UtcNow - lastSavedTime).TotalSeconds;
                                if (!snapshot.IsPaused && Math.Abs(lastReportedPosition - lastSavedPosition) >= 3.0 && elapsedSinceSave >= 5.0)
                                {
                                    await FlushProgressAsync(lastReportedPosition, totalDurationSeconds, snapshot.IsPaused).ConfigureAwait(false);
                                }
                            }
                        }
                        else
                        {
                            consecutiveNulls++;
                            if (useShell && hadActiveSession && consecutiveNulls >= 4)
                            {
                                // In Shell mode (e.g. Windows Media Player), 4 consecutive nulls (~4s of absence) indicates player closed
                                break;
                            }
                            else if (useShell && (DateTimeOffset.UtcNow - startTime).TotalSeconds >= 10.0 && !hadActiveSession)
                            {
                                if (process == null || SafeHasExited(process))
                                {
                                    break;
                                }
                            }
                            // Frozen at lastReportedPosition without blind wall-clock overwrite
                        }
                    }
                    else
                    {
                        var elapsed = (DateTimeOffset.UtcNow - startTime).TotalSeconds;
                        lastReportedPosition = ClampStartPositionSeconds(startPositionSeconds, totalDurationSeconds) + elapsed;
                    }
                }
            }
            catch (OperationCanceledException) { }

            // Final poll on exit
            if (tracker != null)
            {
                try
                {
                    var finalSnapshot = await tracker.PollAsync(CancellationToken.None).ConfigureAwait(false);
                    if (finalSnapshot != null && finalSnapshot.PositionSeconds > 0
                        && double.IsFinite(finalSnapshot.PositionSeconds))
                    {
                        lastReportedPosition = finalSnapshot.PositionSeconds;
                        if (finalSnapshot.DurationSeconds.HasValue && finalSnapshot.DurationSeconds.Value > 0
                            && double.IsFinite(finalSnapshot.DurationSeconds.Value) && !totalDurationSeconds.HasValue)
                        {
                            totalDurationSeconds = finalSnapshot.DurationSeconds;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"[PlayerProcessLauncher] Final poll error: {ex.Message}");
                }
            }

            var finalPos = double.IsFinite(lastReportedPosition) && lastReportedPosition > 0
                ? lastReportedPosition
                : 0.0;
            if (totalDurationSeconds.HasValue && totalDurationSeconds.Value > 0 && finalPos > totalDurationSeconds.Value)
            {
                finalPos = totalDurationSeconds.Value;
            }

            if (onPlaybackEnded != null)
            {
                try
                {
                    await onPlaybackEnded(finalPos, totalDurationSeconds).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"[PlayerProcessLauncher] onPlaybackEnded error: {ex.Message}");
                }
            }
        }
    }

    private static (ProcessStartInfo StartInfo, bool UseShell, IPlayerTimelineTracker Tracker) BuildKnownPlayerLaunchConfig(
        MediaPlayerType knownPlayerType,
        string executablePath,
        string mediaPath,
        double startPositionSeconds,
        string? safeSubtitlePath)
    {
        var useShell = IsWindowsAppsPath(executablePath);
        switch (knownPlayerType)
        {
            case MediaPlayerType.Vlc:
                var vlcPort = GetEphemeralPort();
                var vlcPassword = GenerateSessionPassword(16);
                var vlcArgs = BuildVlcTrackingArguments(mediaPath, startPositionSeconds, vlcPort, vlcPassword, safeSubtitlePath);
                return (new ProcessStartInfo(executablePath, vlcArgs) { UseShellExecute = useShell }, useShell, new VlcHttpTimelineTracker(vlcPort, vlcPassword));

            case MediaPlayerType.Mpc:
                var mpcPort = MpcWebTimelineTracker.ConfigureWebInterface(executablePath);
                var mpcArgs = BuildArguments(mediaPath, startPositionSeconds, MediaPlayerType.Mpc, subtitleFilePath: safeSubtitlePath);
                return (new ProcessStartInfo(executablePath, mpcArgs) { UseShellExecute = useShell }, useShell, new MpcWebTimelineTracker(mpcPort));

            case MediaPlayerType.Mpv:
                var pipeName = $"tbd_mpv_{Guid.NewGuid():N}";
                var mpvArgs = BuildMpvTrackingArguments(mediaPath, startPositionSeconds, pipeName, safeSubtitlePath);
                return (new ProcessStartInfo(executablePath, mpvArgs) { UseShellExecute = useShell }, useShell, new MpvPipeTimelineTracker(pipeName));

            default:
                throw new ArgumentOutOfRangeException(nameof(knownPlayerType), knownPlayerType, "Expected VLC, MPC, or mpv.");
        }
    }

    public static MediaPlayerType? DetectKnownPlayerType(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return null;
        var trimmed = executablePath.Trim().Trim('"', ' ').TrimEnd('.', ' ');
        if (string.IsNullOrWhiteSpace(trimmed)) return null;

        // Split on both Windows and POSIX separators so cross-platform unit tests work on Linux.
        var lastSeparator = trimmed.LastIndexOfAny(['\\', '/']);
        var fileName = lastSeparator >= 0 ? trimmed[(lastSeparator + 1)..] : trimmed;
        var baseName = Path.GetFileNameWithoutExtension(fileName);
        if (string.IsNullOrWhiteSpace(baseName)) return null;

        if (baseName.Equals("vlc", StringComparison.OrdinalIgnoreCase))
            return MediaPlayerType.Vlc;
        if (baseName.Equals("mpv", StringComparison.OrdinalIgnoreCase))
            return MediaPlayerType.Mpv;
        if (baseName.Equals("mpc-hc", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("mpc-hc64", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("mpc-be", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("mpc-be64", StringComparison.OrdinalIgnoreCase))
            return MediaPlayerType.Mpc;

        return null;
    }

    public static string? ExtractExecutableFromShellCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var trimmed = command.Trim();
        string extracted;

        if (trimmed[0] == '"')
        {
            var closingQuote = trimmed.IndexOf('"', 1);
            if (closingQuote <= 1) return null;
            extracted = trimmed[1..closingQuote].Trim();
        }
        else
        {
            var exeIndex = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exeIndex >= 0)
            {
                var endOfExe = exeIndex + 4;
                if (endOfExe == trimmed.Length || char.IsWhiteSpace(trimmed[endOfExe]))
                {
                    extracted = trimmed[..endOfExe].Trim();
                }
                else
                {
                    var firstSpace = trimmed.IndexOfAny([' ', '\t']);
                    extracted = firstSpace > 0 ? trimmed[..firstSpace].Trim() : trimmed;
                }
            }
            else
            {
                var firstSpace = trimmed.IndexOfAny([' ', '\t']);
                extracted = firstSpace > 0 ? trimmed[..firstSpace].Trim() : trimmed;
            }
        }

        if (string.IsNullOrWhiteSpace(extracted)) return null;
        if (extracted.Contains('%'))
        {
            extracted = Environment.ExpandEnvironmentVariables(extracted);
        }

        return string.IsNullOrWhiteSpace(extracted) ? null : extracted;
    }

    private static (MediaPlayerType PlayerType, string ExecutablePath)? ResolveDefaultAssociatedPlayer(string mediaPath)
    {
        if (!OperatingSystem.IsWindows()) return null;

        var ext = Path.GetExtension(mediaPath);
        if (string.IsNullOrWhiteSpace(ext)) return null;

        try
        {
            string? command = null;

            // 1. Prefer Explorer UserChoice ProgId for the current user.
            using (var userChoiceKey = Registry.CurrentUser.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\{ext}\UserChoice"))
            {
                var progId = userChoiceKey?.GetValue("ProgId") as string;
                if (!string.IsNullOrWhiteSpace(progId))
                {
                    command = ReadShellOpenCommandForProgId(progId);
                }
            }

            // 2. Fallback to HKCR\<ext> ProgId or direct HKCR\<ext>\shell\open\command.
            if (string.IsNullOrWhiteSpace(command))
            {
                using var extKey = Registry.ClassesRoot.OpenSubKey(ext);
                var fallbackProgId = extKey?.GetValue(null) as string;
                if (!string.IsNullOrWhiteSpace(fallbackProgId))
                {
                    command = ReadShellOpenCommandForProgId(fallbackProgId);
                }

                if (string.IsNullOrWhiteSpace(command))
                {
                    using var directCmdKey = extKey?.OpenSubKey(@"shell\open\command");
                    command = directCmdKey?.GetValue(null) as string;
                }
            }

            var exePath = ExtractExecutableFromShellCommand(command);
            if (string.IsNullOrWhiteSpace(exePath) || !IsPermittedCustomPlayerPath(exePath))
                return null;

            var playerType = DetectKnownPlayerType(exePath);
            if (!playerType.HasValue || !File.Exists(exePath))
                return null;

            return (playerType.Value, exePath);
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadShellOpenCommandForProgId(string progId)
    {
        if (!OperatingSystem.IsWindows()) return null;
        // ProgId comes from the registry; reject path separators so it cannot traverse
        // to an unrelated shell\open\command key.
        if (string.IsNullOrWhiteSpace(progId) || progId.IndexOfAny(['\\', '/']) >= 0) return null;
        try
        {
            using var cmdKey = Registry.ClassesRoot.OpenSubKey($@"{progId}\shell\open\command");
            return cmdKey?.GetValue(null) as string;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// A-M1/A-M2: finite, non-negative, capped at a week, and restarted from 0 when
    /// at/past a known duration. A huge-but-finite saved resume (1e20 s) previously
    /// overflowed TimeSpan.FromSeconds in FormatHms and threw out of the launcher.
    /// </summary>
    internal static double ClampStartPositionSeconds(double startPositionSeconds, double? totalDurationSeconds)
    {
        if (!double.IsFinite(startPositionSeconds) || startPositionSeconds <= 0)
        {
            return 0.0;
        }

        const double maxStartPositionSeconds = 7 * 24 * 3600;
        var clamped = Math.Min(startPositionSeconds, maxStartPositionSeconds);
        if (totalDurationSeconds is > 0 && double.IsFinite(totalDurationSeconds.Value)
            && clamped >= totalDurationSeconds.Value)
        {
            return 0.0;
        }

        return clamped;
    }

    public static string FormatHms(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0) seconds = 0;
        // Cap below TimeSpan overflow and the (int)TotalHours cast.
        seconds = Math.Min(seconds, 7 * 24 * 3600);
        var ts = TimeSpan.FromSeconds(seconds);
        return string.Create(CultureInfo.InvariantCulture, $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}");
    }

    public static IReadOnlyList<string> GetVlcCandidatePaths(string? programFiles = null, string? programFilesX86 = null)
    {
        var pf = programFiles ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = programFilesX86 ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var candidates = new List<string>(2);

        if (!string.IsNullOrWhiteSpace(pf))
        {
            candidates.Add(Path.Combine(pf, "VideoLAN", "VLC", "vlc.exe"));
        }

        if (!string.IsNullOrWhiteSpace(pf86))
        {
            candidates.Add(Path.Combine(pf86, "VideoLAN", "VLC", "vlc.exe"));
        }

        return candidates;
    }

    public static IReadOnlyList<DetectedPlayerInfo> DetectInstalledPlayers()
        => DetectInstalledPlayers(
            vlcCandidates: null,
            mpcCandidates: null,
            mpvCandidates: null,
            fileExists: null,
            includeRegistry: true);

    public static IReadOnlyList<DetectedPlayerInfo> DetectInstalledPlayers(
        IEnumerable<string>? vlcCandidates,
        IEnumerable<string>? mpcCandidates,
        IEnumerable<string>? mpvCandidates,
        Func<string, bool>? fileExists = null,
        bool includeRegistry = false)
    {
        var exists = fileExists ?? File.Exists;
        var detected = new List<DetectedPlayerInfo>(3);

        var vlcPath = FindFirstInstalledPath(
            includeRegistry ? new[] { "vlc.exe" } : Array.Empty<string>(),
            vlcCandidates ?? GetVlcCandidatePaths(),
            exists);
        if (!string.IsNullOrWhiteSpace(vlcPath))
        {
            detected.Add(new DetectedPlayerInfo(MediaPlayerType.Vlc, "VLC", vlcPath));
        }

        var mpcPath = FindFirstInstalledPath(
            includeRegistry ? new[] { "mpc-be64.exe", "mpc-hc64.exe", "mpc-be.exe", "mpc-hc.exe" } : Array.Empty<string>(),
            mpcCandidates ?? GetMpcCandidatePaths(),
            exists);
        if (!string.IsNullOrWhiteSpace(mpcPath))
        {
            var lastSep = mpcPath.LastIndexOfAny(['\\', '/']);
            var fileName = lastSep >= 0 ? mpcPath[(lastSep + 1)..] : mpcPath;
            var displayName = fileName.StartsWith("mpc-be", StringComparison.OrdinalIgnoreCase)
                ? "MPC-BE"
                : "MPC-HC";
            detected.Add(new DetectedPlayerInfo(MediaPlayerType.Mpc, displayName, mpcPath));
        }

        var mpvPath = FindFirstInstalledPath(
            includeRegistry ? new[] { "mpv.exe" } : Array.Empty<string>(),
            mpvCandidates ?? GetMpvCandidatePaths(),
            exists);
        if (!string.IsNullOrWhiteSpace(mpvPath))
        {
            detected.Add(new DetectedPlayerInfo(MediaPlayerType.Mpv, "mpv", mpvPath));
        }

        return detected;
    }

    private static string? FindFirstInstalledPath(
        IReadOnlyList<string> registryExeNames,
        IEnumerable<string> candidatePaths,
        Func<string, bool> exists)
    {
        foreach (var exe in registryExeNames)
        {
            var appPath = ReadAppPathRegistry(exe);
            if (!string.IsNullOrWhiteSpace(appPath) && exists(appPath))
            {
                return appPath;
            }
        }

        foreach (var candidate in candidatePaths)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static string ResolveVlcPath()
    {
        return FindFirstInstalledPath(new[] { "vlc.exe" }, GetVlcCandidatePaths(), File.Exists)
            ?? "vlc.exe";
    }

    public static IReadOnlyList<string> GetMpcCandidatePaths(string? programFiles = null, string? programFilesX86 = null)
    {
        var pf = programFiles ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = programFilesX86 ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var candidates = new List<string>(7);

        if (!string.IsNullOrWhiteSpace(pf))
        {
            candidates.Add(Path.Combine(pf, "MPC-BE x64", "mpc-be64.exe"));
            candidates.Add(Path.Combine(pf, "MPC-HC", "mpc-hc64.exe"));
            candidates.Add(Path.Combine(pf, "K-Lite Codec Pack", "MPC-HC64", "mpc-hc64.exe"));
        }

        if (!string.IsNullOrWhiteSpace(pf86))
        {
            candidates.Add(Path.Combine(pf86, "MPC-BE", "mpc-be.exe"));
            candidates.Add(Path.Combine(pf86, "MPC-HC", "mpc-hc.exe"));
            candidates.Add(Path.Combine(pf86, "K-Lite Codec Pack", "MPC-HC64", "mpc-hc64.exe"));
            candidates.Add(Path.Combine(pf86, "K-Lite Codec Pack", "MPC-HC", "mpc-hc.exe"));
        }

        return candidates;
    }

    private static string ResolveMpcPath()
    {
        foreach (var exe in new[] { "mpc-be64.exe", "mpc-hc64.exe", "mpc-be.exe", "mpc-hc.exe" })
        {
            var appPath = ReadAppPathRegistry(exe);
            if (!string.IsNullOrWhiteSpace(appPath) && File.Exists(appPath)) return appPath;
        }

        foreach (var p in GetMpcCandidatePaths())
        {
            if (File.Exists(p)) return p;
        }

        return "mpc-hc64.exe";
    }

    public static IReadOnlyList<string> GetMpvCandidatePaths(
        string? programFiles = null,
        string? localAppData = null,
        string? userProfile = null,
        string? programData = null,
        string? pathEnv = null,
        char? pathSeparator = null)
    {
        var pf = programFiles ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var localApp = localAppData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var profile = userProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var commonApp = programData ?? Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var pathVar = pathEnv ?? Environment.GetEnvironmentVariable("PATH");
        var separator = pathSeparator ?? Path.PathSeparator;

        var candidates = new List<string>(8);

        if (!string.IsNullOrWhiteSpace(pf))
        {
            candidates.Add(Path.Combine(pf, "mpv", "mpv.exe"));
        }

        if (!string.IsNullOrWhiteSpace(localApp))
        {
            candidates.Add(Path.Combine(localApp, "mpv", "mpv.exe"));
            candidates.Add(Path.Combine(localApp, "Programs", "mpv", "mpv.exe"));
        }

        if (!string.IsNullOrWhiteSpace(profile))
        {
            candidates.Add(Path.Combine(profile, "scoop", "shims", "mpv.exe"));
        }

        if (!string.IsNullOrWhiteSpace(commonApp))
        {
            candidates.Add(Path.Combine(commonApp, "chocolatey", "bin", "mpv.exe"));
        }
        else if (OperatingSystem.IsWindows())
        {
            candidates.Add(@"C:\ProgramData\chocolatey\bin\mpv.exe");
        }

        if (!string.IsNullOrWhiteSpace(pathVar))
        {
            foreach (var rawDir in pathVar.Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var dir = rawDir.Trim('"');
                if (string.IsNullOrWhiteSpace(dir)) continue;
                try
                {
                    candidates.Add(Path.Combine(dir, "mpv.exe"));
                }
                catch
                {
                    // Ignore malformed PATH entries.
                }
            }
        }

        return candidates;
    }

    private static string ResolveMpvPath()
    {
        var appPath = ReadAppPathRegistry("mpv.exe");
        if (!string.IsNullOrWhiteSpace(appPath) && File.Exists(appPath)) return appPath;

        foreach (var p in GetMpvCandidatePaths())
        {
            if (File.Exists(p)) return p;
        }

        return "mpv.exe";
    }

    private static string? ReadAppPathRegistry(string exeName)
    {
        if (!OperatingSystem.IsWindows()) return null;

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exeName}");
            var value = (key?.GetValue(null) as string)?.Trim().Trim('"');
            if (!string.IsNullOrWhiteSpace(value) && File.Exists(value)) return value;
        }
        catch { }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{exeName}");
            var value = (key?.GetValue(null) as string)?.Trim().Trim('"');
            if (!string.IsNullOrWhiteSpace(value) && File.Exists(value)) return value;
        }
        catch { }

        return null;
    }

    /// <summary>
    /// Canonical Windows argv quoting (CommandLineToArgvW rules): the value is always
    /// wrapped in a single quoted region; backslash runs are doubled only when they
    /// precede a quote or terminate the argument, so a trailing backslash can no
    /// longer turn the closing quote into an escape (SEC-L1/SEC-L2). Embedded quotes
    /// are escaped instead of terminating the region.
    /// </summary>
    public static string QuoteCommandLineArgument(string value)
    {
        if (string.IsNullOrEmpty(value)) return "\"\"";

        var sb = new System.Text.StringBuilder(value.Length + 8);
        sb.Append('"');
        var backslashes = 0;
        foreach (var ch in value)
        {
            if (ch == '\\')
            {
                backslashes++;
                continue;
            }

            if (ch == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                backslashes = 0;
            }
            else if (backslashes > 0)
            {
                sb.Append('\\', backslashes);
                backslashes = 0;
            }

            sb.Append(ch);
        }

        sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }

    private static bool IsSafeSubtitleFile(string? subtitleFilePath) =>
        !string.IsNullOrWhiteSpace(subtitleFilePath) &&
        subtitleFilePath.IndexOf('"') < 0 &&
        File.Exists(subtitleFilePath) &&
        !PathPolicy.HasAlternateDataStream(subtitleFilePath);

    private static string? FormatQuotedSubtitlePath(string? subtitleFilePath) =>
        !string.IsNullOrWhiteSpace(subtitleFilePath) && subtitleFilePath.IndexOf('"') < 0
            ? QuoteCommandLineArgument(subtitleFilePath)
            : null;

    public static string BuildArguments(string mediaPath, double startPositionSeconds, MediaPlayerType playerType, string? customArgsTemplate = null, string? subtitleFilePath = null)
    {
        startPositionSeconds = ClampStartPositionSeconds(startPositionSeconds, null);
        var quotedPath = QuoteCommandLineArgument(mediaPath);
        var quotedSub = FormatQuotedSubtitlePath(subtitleFilePath);
        var subPrefix = quotedSub is null
            ? string.Empty
            : playerType switch
            {
                MediaPlayerType.Vlc or MediaPlayerType.Mpv => $"--sub-file={quotedSub} ",
                MediaPlayerType.Mpc => $"/sub {quotedSub} ",
                _ => string.Empty
            };

        var invariantStartSeconds = Math.Floor(startPositionSeconds).ToString(CultureInfo.InvariantCulture);

        return playerType switch
        {
            MediaPlayerType.Vlc => startPositionSeconds > 0
                ? $"{subPrefix}--start-time={invariantStartSeconds} {quotedPath}"
                : $"{subPrefix}{quotedPath}",
            MediaPlayerType.Mpc => startPositionSeconds > 0
                ? $"{subPrefix}/startpos {FormatHms(startPositionSeconds)} {quotedPath}"
                : $"{subPrefix}{quotedPath}",
            MediaPlayerType.Mpv => startPositionSeconds > 0
                ? $"{subPrefix}--start={invariantStartSeconds} {quotedPath}"
                : $"{subPrefix}{quotedPath}",
            MediaPlayerType.Custom when !string.IsNullOrWhiteSpace(customArgsTemplate) =>
                BuildCustomArguments(customArgsTemplate, mediaPath, startPositionSeconds, subtitleFilePath),
            _ => quotedPath
        };
    }

    public static string BuildCustomArguments(string customArgsTemplate, string mediaPath, double startPositionSeconds, string? subtitleFilePath = null)
    {
        var quotedPath = QuoteCommandLineArgument(mediaPath);
        var quotedSub = FormatQuotedSubtitlePath(subtitleFilePath);
        startPositionSeconds = ClampStartPositionSeconds(startPositionSeconds, null);
        var formattedSeconds = Math.Floor(startPositionSeconds).ToString(CultureInfo.InvariantCulture);
        var formattedHms = FormatHms(startPositionSeconds);

        var template = customArgsTemplate;
        if (quotedSub is null && template.Contains("{subtitle}", StringComparison.OrdinalIgnoreCase))
        {
            // A-M4: strip the whole flag in every form — `--flag={subtitle}`,
            // `"--flag={subtitle}"`, and the space form `--flag {subtitle}` /
            // `/flag "{subtitle}"`. Leaving a dangling `--sub-file` made the player
            // consume the media path as its subtitle argument and open nothing.
            template = Regex.Replace(
                template,
                @"(?:""(?:--?|/)[A-Za-z0-9_-]+=\{subtitle\}""|(?:--?|/)[A-Za-z0-9_-]+[ \t]+(?:""\{subtitle\}""|\{subtitle\})|(?:(?:--?|/)?[A-Za-z0-9_-]+=)?(?:""\{subtitle\}""|\{subtitle\}))",
                string.Empty,
                RegexOptions.IgnoreCase);
            template = Regex.Replace(template, @"[ \t]{2,}", " ").Trim();
        }

        return Regex.Replace(
            template,
            @"(""\{path\}""|\{path\}|""\{subtitle\}""|\{subtitle\}|\{seconds\}|\{time\})",
            match => match.Value.ToLowerInvariant() switch
            {
                "\"{path}\"" or "{path}" => quotedPath,
                "\"{subtitle}\"" or "{subtitle}" => quotedSub ?? string.Empty,
                "{seconds}" => formattedSeconds,
                "{time}" => formattedHms,
                _ => match.Value
            },
            RegexOptions.IgnoreCase);
    }

    public static string BuildVlcTrackingArguments(string mediaPath, double startPositionSeconds, int port, string password, string? subtitleFilePath = null)
    {
        startPositionSeconds = ClampStartPositionSeconds(startPositionSeconds, null);
        var startArg = startPositionSeconds > 0
            ? $"--start-time={Math.Floor(startPositionSeconds).ToString(CultureInfo.InvariantCulture)} "
            : "";
        var quotedSub = FormatQuotedSubtitlePath(subtitleFilePath);
        var subArg = quotedSub is null ? "" : $"--sub-file={quotedSub} ";
        var portText = port.ToString(CultureInfo.InvariantCulture);
        return $"--extraintf=http --http-host=127.0.0.1 --http-port={portText} --http-password={password} --no-one-instance {subArg}{startArg}-- {QuoteCommandLineArgument(mediaPath)}";
    }

    public static string BuildMpvTrackingArguments(string mediaPath, double startPositionSeconds, string pipeName, string? subtitleFilePath = null)
    {
        startPositionSeconds = ClampStartPositionSeconds(startPositionSeconds, null);
        var startArg = startPositionSeconds > 0
            ? $"--start={Math.Floor(startPositionSeconds).ToString(CultureInfo.InvariantCulture)} "
            : "";
        var quotedSub = FormatQuotedSubtitlePath(subtitleFilePath);
        var subArg = quotedSub is null ? "" : $"--sub-file={quotedSub} ";
        return $"--input-ipc-server=\\\\.\\pipe\\{pipeName} {subArg}{startArg}-- {QuoteCommandLineArgument(mediaPath)}";
    }

    public static int GetEphemeralPort()
    {
        // Ask the OS for a free loopback port, retrying transient bind failures. The old
        // fixed 8088 fallback collided with VLC's own default HTTP port and silently
        // disabled tracking (SEC-M2 note).
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                listener.Stop();
                return port;
            }
            catch
            {
                // Retry with a fresh ephemeral request.
            }
        }

        // Last resort: a process-derived port in the dynamic range, never VLC's default.
        var processId = 0;
        try { processId = Environment.ProcessId; } catch { }
        return 20000 + (processId % 20000);
    }

    public static string GenerateSessionPassword(int byteLength = 16)
    {
        Span<byte> bytes = stackalloc byte[byteLength];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public static bool IsPermittedCustomPlayerPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        // A-L7: judge the expanded path (%ProgramFiles%\...), and reject
        // current-drive-relative forms (\player.exe, C:player.exe) whose target
        // depends on the process working directory. UNC stays rejected (tested
        // security decision), bare names stay allowed (PATH lookup).
        var trimmed = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"', ' ')).TrimEnd('.', ' ');
        if (string.IsNullOrWhiteSpace(trimmed)) return false;
        if (trimmed.Contains('\0') || trimmed.Contains('"') || trimmed.EndsWith('\\') || trimmed.EndsWith('/')) return false;
        if (trimmed.Length >= 2 && (trimmed[0] == '\\' || trimmed[0] == '/') && (trimmed[1] == '\\' || trimmed[1] == '/')) return false;
        if (trimmed[0] == '\\' || trimmed[0] == '/') return false;
        if (trimmed.Length >= 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':'
            && (trimmed.Length == 2 || (trimmed[2] != '\\' && trimmed[2] != '/'))) return false;
        if (TBDMovies.FileSystem.Safety.PathPolicy.HasAlternateDataStream(trimmed)) return false;

        var baseName = Path.GetFileNameWithoutExtension(trimmed);
        if (baseName.Equals("cmd", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("powershell", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("pwsh", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("wscript", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("cscript", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("mshta", StringComparison.OrdinalIgnoreCase)
            || baseName.Equals("rundll32", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var ext = Path.GetExtension(trimmed);
        if (string.IsNullOrEmpty(ext))
        {
            return trimmed.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, '\\', '/', ':']) < 0;
        }

        return ext.Equals(".exe", StringComparison.OrdinalIgnoreCase);
    }
}
