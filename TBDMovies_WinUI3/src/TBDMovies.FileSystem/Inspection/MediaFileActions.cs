using System.Diagnostics;
using TBDMovies.Application.External;
using TBDMovies.Domain.Core.Safety;
using TBDMovies.Domain.Library.Availability;
using TBDMovies.Domain.Media;
using TBDMovies.FileSystem.Playback;

namespace TBDMovies.FileSystem.Inspection;

public sealed record FileActionResult(AvailabilityInspectionStatus Status, string? ErrorCode = null);

/// <summary>Read-only shell actions. Availability checks and shell activation run away from the UI.</summary>
public sealed class MediaFileActions
{
    private readonly IAvailabilityInspector _inspector;
    // (path, selectFile, directory): the mode verified by OpenAsync travels
    // into the launch so it never re-probes the path to decide what it is.
    private readonly Action<string, bool, bool> _launch;

    public MediaFileActions(IAvailabilityInspector inspector, Action<string, bool>? launch = null)
    {
        _inspector = inspector;
        _launch = launch is not null
            ? (path, selectFile, _) => launch(path, selectFile)
            : Launch;
    }

    public Task<FileActionResult> OpenFileAsync(string path, CancellationToken token = default) =>
        OpenAsync(path, selectFile: false, directory: false, token);

    public Task<FileActionResult> OpenContainingFolderAsync(string path, CancellationToken token = default) =>
        OpenAsync(path, selectFile: true, directory: false, token);

    public Task<FileActionResult> OpenFolderAsync(string path, CancellationToken token = default) =>
        OpenAsync(path, selectFile: false, directory: true, token);

    private Task<FileActionResult> OpenAsync(string path, bool selectFile, bool directory, CancellationToken token) =>
        Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || PathSafetyGuards.HasAlternateDataStream(path))
                    return new FileActionResult(AvailabilityInspectionStatus.Error, "InvalidPath");

                string fullPath;
                try
                {
                    fullPath = Path.GetFullPath(path).TrimEnd(' ', '.');
                }
                catch (Exception)
                {
                    return new FileActionResult(AvailabilityInspectionStatus.Error, "InvalidPath");
                }

                if (PathSafetyGuards.HasAlternateDataStream(fullPath))
                    return new FileActionResult(AvailabilityInspectionStatus.Error, "InvalidPath");

                if (!selectFile && !directory && !MediaFormatPolicy.IsSupportedVideoPath(fullPath))
                    return new FileActionResult(AvailabilityInspectionStatus.Error, "UnsupportedMediaType");

                var status = directory ? InspectFolder(fullPath, token) : _inspector.Inspect(fullPath).Status;
                token.ThrowIfCancellationRequested();
                if (status != AvailabilityInspectionStatus.Present) return new FileActionResult(status);

                _launch(fullPath, selectFile, directory);
                return new FileActionResult(AvailabilityInspectionStatus.Present);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                or System.ComponentModel.Win32Exception or ArgumentException or InvalidOperationException)
            {
                token.ThrowIfCancellationRequested();
                // The share can disconnect between verification and shell activation.
                return new FileActionResult(_inspector.IsStorageAvailable(path)
                    ? AvailabilityInspectionStatus.Error : AvailabilityInspectionStatus.StorageUnavailable,
                    error.GetType().Name);
            }
        }, token);

    private AvailabilityInspectionStatus InspectFolder(string path, CancellationToken token) => NetworkReadGuard.Shared.Execute(
        path,
        () =>
        {
            try
            {
                var attributes = File.GetAttributes(path);
                return (attributes & FileAttributes.Directory) != 0
                    ? AvailabilityInspectionStatus.Present : AvailabilityInspectionStatus.Missing;
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                // Use a raw share-root probe here: nesting the shared guard would report its own work busy.
                var root = Path.GetPathRoot(Path.GetFullPath(path))!;
                if (NetworkReadGuard.IsNetworkPath(path))
                {
                    try { return (File.GetAttributes(root) & FileAttributes.Directory) != 0
                        ? AvailabilityInspectionStatus.Missing : AvailabilityInspectionStatus.StorageUnavailable; }
                    catch (Exception rootError) when (rootError is IOException or UnauthorizedAccessException)
                    { return AvailabilityInspectionStatus.StorageUnavailable; }
                }
                return _inspector.IsStorageAvailable(path)
                    ? AvailabilityInspectionStatus.Missing : AvailabilityInspectionStatus.StorageUnavailable;
            }
        },
        () => AvailabilityInspectionStatus.StorageUnavailable,
        () => token.IsCancellationRequested);

    private static readonly string WindowsDirectory =
        Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    private static readonly string SystemExplorerPath =
        string.IsNullOrWhiteSpace(WindowsDirectory) ? "explorer.exe" : Path.Combine(WindowsDirectory, "explorer.exe");

    private static void Launch(string path, bool selectFile, bool directory)
    {
        using var process = Process.Start(BuildStartInfo(path, selectFile, directory));
    }

    internal static ProcessStartInfo BuildStartInfo(string path, bool selectFile, bool directory)
    {
        var cleanPath = Path.GetFullPath(path).TrimEnd(' ', '.').Replace("\"", "");
        var quotedPath = PlayerProcessLauncher.QuoteCommandLineArgument(cleanPath);
        var explorerWorkingDirectory =
            string.IsNullOrWhiteSpace(WindowsDirectory) ? string.Empty : WindowsDirectory;
        if (selectFile)
        {
            return new ProcessStartInfo(SystemExplorerPath)
            {
                Arguments = $"/select,{quotedPath}",
                UseShellExecute = true,
                WorkingDirectory = explorerWorkingDirectory
            };
        }

        if (directory)
        {
            // Folder mode ALWAYS goes through Explorer with the path as an
            // argument, decided by the mode OpenAsync verified — never by
            // re-probing Directory.Exists here. The old probe-then-shell-
            // execute fallthrough would execute a .exe/.lnk/.bat swapped in
            // at the folder path between verification and launch.
            return new ProcessStartInfo(SystemExplorerPath)
            {
                Arguments = quotedPath,
                UseShellExecute = true,
                WorkingDirectory = explorerWorkingDirectory
            };
        }

        // File mode: extension was already restricted to supported video.
        // No Directory.Exists probe for the working directory (unbounded on
        // a dead share); a vanished folder surfaces as a launch error.
        var workingDir = Path.GetDirectoryName(cleanPath);
        return new ProcessStartInfo(cleanPath)
        {
            UseShellExecute = true,
            WorkingDirectory = !string.IsNullOrEmpty(workingDir)
                ? workingDir
                : explorerWorkingDirectory
        };
    }
}
