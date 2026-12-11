using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TBDMovies.Application.Repositories;
using TBDMovies.Domain.Core.Safety;
using TBDMovies.Domain.Media;

namespace TBDMovies.Application.Services;

public sealed record OrphanedSubtitleInfo(
    string FilePath,
    string FileName,
    string DirectoryPath,
    long SizeBytes);

public sealed record DuplicateMediaItem(
    string Kind,
    int ItemId,
    string Title,
    IReadOnlyList<string> FilePaths);

public sealed record SmartCleanupDeleteResult(
    int DeletedCount,
    IReadOnlyList<string> DeletedPaths,
    IReadOnlyList<string> Errors);

/// <summary>
/// Off-thread detection of orphaned subtitle files and duplicate media entries, plus
/// approved-root-validated file deletion.
/// </summary>
public static class SmartCleanupService
{
    private static readonly HashSet<string> TargetSubtitleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".srt", ".ass", ".vtt"
    };

    private static readonly HashSet<string> VideoExtensions = BuildVideoExtensions();

    private static readonly HashSet<string> LanguageQualifierTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "forced", "sdh", "hi", "cc", "default"
    };

    private static readonly HashSet<string> ProtectedDatabaseFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "library.db", "library.db-wal", "library.db-shm",
        "operations.db", "operations.db-wal", "operations.db-shm"
    };

    private static readonly HashSet<string> ReservedDosDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static HashSet<string> BuildVideoExtensions()
    {
        var set = new HashSet<string>(MediaFormatPolicy.SupportedVideoExtensions, StringComparer.OrdinalIgnoreCase)
        {
            ".webm",
            ".ts"
        };
        return set;
    }

    /// <summary>
    /// Scans enabled media roots off the UI thread for .srt/.ass/.vtt files that have no
    /// matching video file (exact base name or base.lang.ext) in the same folder.
    /// </summary>
    public static Task<IReadOnlyList<OrphanedSubtitleInfo>> FindOrphanedSubtitlesAsync(
        IReadOnlyList<string> roots,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(roots);

        return Task.Run<IReadOnlyList<OrphanedSubtitleInfo>>(() =>
        {
            var orphans = new List<OrphanedSubtitleInfo>();
            var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var enumOptions = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };

            foreach (var rawRoot in roots)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(rawRoot) || !Path.IsPathFullyQualified(rawRoot))
                    continue;

                string fullRoot;
                try
                {
                    fullRoot = Path.GetFullPath(rawRoot.Trim());
                }
                catch
                {
                    continue;
                }

                if (!Directory.Exists(fullRoot) || HasReparseComponents(fullRoot))
                    continue;

                var dirsToCheck = new List<string> { fullRoot };
                try
                {
                    foreach (var subDir in Directory.EnumerateDirectories(fullRoot, "*", enumOptions))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!HasReparseComponents(subDir))
                        {
                            dirsToCheck.Add(subDir);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // Skip unreadable directory trees without aborting the entire scan.
                }

                foreach (var dir in dirsToCheck)
                {
                    ct.ThrowIfCancellationRequested();
                    ScanDirectoryForOrphanedSubtitles(dir, seenFiles, orphans, ct);
                }
            }

            orphans.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.FilePath, b.FilePath));
            return orphans;
        }, ct);
    }

    private static void ScanDirectoryForOrphanedSubtitles(
        string directory,
        HashSet<string> seenFiles,
        List<OrphanedSubtitleInfo> orphans,
        CancellationToken ct)
    {
        var videoBaseNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var subtitleCandidates = new List<string>();

        try
        {
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                ct.ThrowIfCancellationRequested();
                var ext = Path.GetExtension(file);
                if (VideoExtensions.Contains(ext))
                {
                    var baseName = Path.GetFileNameWithoutExtension(file);
                    if (!string.IsNullOrEmpty(baseName))
                    {
                        videoBaseNames.Add(baseName);
                    }
                }
                else if (TargetSubtitleExtensions.Contains(ext))
                {
                    subtitleCandidates.Add(file);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return;
        }

        foreach (var subPath in subtitleCandidates)
        {
            ct.ThrowIfCancellationRequested();
            if (!seenFiles.Add(subPath))
                continue;

            var subBaseName = Path.GetFileNameWithoutExtension(subPath);
            if (IsSubtitleMatched(subBaseName, videoBaseNames))
                continue;

            long sizeBytes = 0;
            try
            {
                sizeBytes = new FileInfo(subPath).Length;
            }
            catch
            {
                // Best effort size read.
            }

            orphans.Add(new OrphanedSubtitleInfo(
                subPath,
                Path.GetFileName(subPath),
                directory,
                sizeBytes));
        }
    }

    private static bool IsSubtitleMatched(string subBaseName, HashSet<string> videoBaseNames)
    {
        if (string.IsNullOrEmpty(subBaseName) || videoBaseNames.Count == 0)
            return false;

        // Exact base name match: movie.srt <-> movie.mkv
        if (videoBaseNames.Contains(subBaseName))
            return true;

        // base.lang.ext pattern: movie.en.srt <-> movie.mkv
        var lastDot = subBaseName.LastIndexOf('.');
        if (lastDot <= 0)
            return false;

        var withoutLastSegment = subBaseName[..lastDot];
        if (videoBaseNames.Contains(withoutLastSegment))
            return true;

        // base.lang.forced.ext pattern: movie.en.forced.srt <-> movie.mkv
        var lastSegment = subBaseName[(lastDot + 1)..];
        if (LanguageQualifierTokens.Contains(lastSegment))
        {
            var prevDot = withoutLastSegment.LastIndexOf('.');
            if (prevDot > 0 && videoBaseNames.Contains(withoutLastSegment[..prevDot]))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Validates each path against <paramref name="approvedRoots"/> (canonicalization, reparse-point check,
    /// protected DB file guard, and root containment) before deleting off the UI thread.
    /// </summary>
    public static Task<SmartCleanupDeleteResult> DeleteFilesSafelyAsync(
        IEnumerable<string> paths,
        IReadOnlyList<string> approvedRoots,
        CancellationToken ct = default) =>
        DeleteFilesSafelyAsync(paths, approvedRoots, batchDeleter: null, ct);

    /// <summary>
    /// Validates each path against <paramref name="approvedRoots"/> (canonicalization, ADS/DOS-device check,
    /// protected DB file guard, reparse-point check, root containment, and file existence) before invoking
    /// <paramref name="batchDeleter"/> (or permanent <see cref="File.Delete(string)"/> when null) off the UI thread.
    /// </summary>
    public static Task<SmartCleanupDeleteResult> DeleteFilesSafelyAsync(
        IEnumerable<string> paths,
        IReadOnlyList<string> approvedRoots,
        Func<IReadOnlyList<string>, SmartCleanupDeleteResult>? batchDeleter,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(approvedRoots);

        var pathList = paths.ToArray();
        var rootList = approvedRoots.ToArray();

        return Task.Run(() =>
        {
            var normalizedRoots = NormalizeApprovedRoots(rootList);
            var deleted = new List<string>();
            var errors = new List<string>();
            var validatedPaths = new List<string>();
            var seenValidated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var rawPath in pathList)
            {
                ct.ThrowIfCancellationRequested();

                if (!TryValidatePathForDeletion(rawPath, normalizedRoots, out var canonicalPath, out var reason))
                {
                    errors.Add(reason);
                    continue;
                }

                if (!File.Exists(canonicalPath))
                {
                    errors.Add($"File not found: {canonicalPath}");
                    continue;
                }

                if (batchDeleter is null)
                {
                    try
                    {
                        File.Delete(canonicalPath);
                        deleted.Add(canonicalPath);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        errors.Add($"{canonicalPath}: {ex.Message}");
                    }
                }
                else if (seenValidated.Add(canonicalPath))
                {
                    validatedPaths.Add(canonicalPath);
                }
            }

            if (batchDeleter is not null && validatedPaths.Count > 0)
            {
                ct.ThrowIfCancellationRequested();

                try
                {
                    var batchResult = batchDeleter(validatedPaths.ToArray());
                    if (batchResult is not null)
                    {
                        if (batchResult.DeletedPaths is not null)
                        {
                            deleted.AddRange(batchResult.DeletedPaths);
                        }

                        if (batchResult.Errors is not null)
                        {
                            errors.AddRange(batchResult.Errors);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    errors.Add($"Batch delete failed: {ex.Message}");
                }
            }

            return new SmartCleanupDeleteResult(deleted.Count, deleted.ToArray(), errors.ToArray());
        }, ct);
    }

    /// <summary>
    /// Finds movies with more than one registered media file from preloaded maps.
    /// </summary>
    public static IReadOnlyList<DuplicateMediaItem> FindDuplicateMovies(
        IReadOnlyDictionary<int, IReadOnlyList<string>> movieFilePaths,
        IReadOnlyDictionary<int, string> movieTitles)
    {
        ArgumentNullException.ThrowIfNull(movieFilePaths);
        ArgumentNullException.ThrowIfNull(movieTitles);

        var duplicates = new List<DuplicateMediaItem>();
        foreach (var (movieId, paths) in movieFilePaths)
        {
            if (paths.Count <= 1)
                continue;

            var title = movieTitles.TryGetValue(movieId, out var foundTitle) && !string.IsNullOrWhiteSpace(foundTitle)
                ? foundTitle
                : $"Movie #{movieId}";

            duplicates.Add(new DuplicateMediaItem("Movie", movieId, title, paths.ToArray()));
        }

        duplicates.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Title, b.Title));
        return duplicates;
    }

    /// <summary>
    /// Finds movies with more than one registered media file directly from <see cref="IMediaFileRepository"/>.
    /// </summary>
    public static IReadOnlyList<DuplicateMediaItem> FindDuplicateMediaFromRepository(
        IMediaFileRepository mediaFiles,
        IMovieRepository? movies = null)
    {
        ArgumentNullException.ThrowIfNull(mediaFiles);

        var grouped = mediaFiles.ListAll()
            .Where(f => f.MovieId.HasValue)
            .GroupBy(f => f.MovieId!.Value)
            .Where(g => g.Count() > 1);

        var duplicates = new List<DuplicateMediaItem>();
        foreach (var group in grouped)
        {
            var title = movies?.GetById(group.Key)?.Title;
            if (string.IsNullOrWhiteSpace(title))
            {
                title = $"Movie #{group.Key}";
            }

            duplicates.Add(new DuplicateMediaItem(
                "Movie",
                group.Key,
                title,
                group.Select(f => f.CurrentPath).ToArray()));
        }

        duplicates.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Title, b.Title));
        return duplicates;
    }

    private static string[] NormalizeApprovedRoots(IReadOnlyList<string> approvedRoots)
    {
        var result = new List<string>(approvedRoots.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in approvedRoots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
                continue;

            try
            {
                var full = Path.GetFullPath(root.Trim());
                if (Directory.Exists(full) && !HasReparseComponents(full) && seen.Add(full))
                {
                    result.Add(full);
                }
            }
            catch
            {
                // Ignore invalid root entries.
            }
        }

        return result.ToArray();
    }

    private static bool TryValidatePathForDeletion(
        string? rawPath,
        string[] normalizedRoots,
        out string canonicalPath,
        out string error)
    {
        canonicalPath = string.Empty;

        if (normalizedRoots.Length == 0)
        {
            error = "No valid approved roots are configured.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(rawPath) || !Path.IsPathFullyQualified(rawPath))
        {
            error = $"Path must be absolute: {rawPath}";
            return false;
        }

        if (PathSafetyGuards.HasAlternateDataStream(rawPath) || HasDosDeviceName(rawPath))
        {
            error = $"Unsafe path rejected: {rawPath}";
            return false;
        }

        try
        {
            canonicalPath = Path.GetFullPath(rawPath);
        }
        catch (Exception ex)
        {
            error = $"Invalid path '{rawPath}': {ex.Message}";
            return false;
        }

        if (PathSafetyGuards.HasAlternateDataStream(canonicalPath) || HasDosDeviceName(canonicalPath))
        {
            error = $"Unsafe path rejected: {canonicalPath}";
            return false;
        }

        var fileName = Path.GetFileName(canonicalPath);
        if (ProtectedDatabaseFiles.Contains(fileName))
        {
            error = $"Cannot delete protected database file: {fileName}";
            return false;
        }

        if (HasReparseComponents(canonicalPath))
        {
            error = $"Link/reparse traversal is not allowed: {canonicalPath}";
            return false;
        }

        if (!IsWithinAnyRoot(canonicalPath, normalizedRoots))
        {
            error = $"Path is outside approved roots: {canonicalPath}";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static bool IsWithinAnyRoot(string candidate, string[] normalizedRoots)
    {
        foreach (var root in normalizedRoots)
        {
            var relative = Path.GetRelativePath(root, candidate);
            if (relative == "." ||
                (!relative.Equals("..", StringComparison.Ordinal) &&
                 !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                 !Path.IsPathRooted(relative)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasReparseComponents(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root))
            return false;

        var current = root;
        foreach (var part in fullPath[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if (!File.Exists(current) && !Directory.Exists(current))
                break;

            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                return true;
        }

        return false;
    }

    private static bool HasDosDeviceName(string path)
    {
        var segments = path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            var trimmed = segment.TrimEnd(' ', '.');
            if (string.IsNullOrWhiteSpace(trimmed))
                continue;

            if (ReservedDosDeviceNames.Contains(trimmed))
                return true;

            var dotIndex = trimmed.IndexOf('.');
            if (dotIndex > 0 && ReservedDosDeviceNames.Contains(trimmed[..dotIndex]))
                return true;
        }

        return false;
    }
}
