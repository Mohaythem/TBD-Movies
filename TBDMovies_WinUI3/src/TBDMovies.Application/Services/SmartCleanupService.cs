using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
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
    long SizeBytes,
    // Identity captured at scan time so deletion can refuse a file that was
    // replaced after the scan (same path, different content).
    DateTime? LastWriteTimeUtc = null);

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

    // Strict allowlist for cleanup deletion: only media/subtitle files and TBDMovies' own
    // crash-temp files may ever be deleted through this API, regardless of what a caller
    // passes. Anything else under an approved root (databases, settings, artwork, .nfo,
    // executables, user documents) is refused.
    private static readonly HashSet<string> DeletableSubtitleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".srt", ".ass", ".vtt", ".sub", ".ssa"
    };

    private static readonly HashSet<string> LanguageQualifierTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "forced", "sdh", "hi", "cc", "default"
    };

    private static readonly HashSet<string> StandaloneSubtitleTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "ar", "ara", "arabic", "العربية", "عربي",
        "en", "eng", "english",
        "sub", "subs", "subtitle", "subtitles",
        "forced", "force", "sdh", "hi", "cc", "default"
    };

    private static readonly char[] SubtitleTokenDelimiters =
        new[] { '.', '_', '-', ' ', '[', ']', '(', ')', '{', '}' };

    // SxxExx and NxNN (1x01) episode naming. The NxNN alternative cannot match resolutions
    // such as 720x480/1920x1080: the season part is at most 2 digits bounded by a
    // non-alphanumeric, so a longer leading number never aligns with the 'x'.
    private static readonly Regex EpisodeMarkerRegex = new(
        @"(?i)(?:^|[^a-z0-9])(?:S(\d{1,2})E(\d{1,3})|(\d{1,2})x(\d{1,3}))(?:[^a-z0-9]|$)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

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
                    ScanDirectoryForOrphanedSubtitles(dir, fullRoot, seenFiles, orphans, ct);
                }
            }

            orphans.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.FilePath, b.FilePath));
            return orphans;
        }, ct);
    }

    private static void ScanDirectoryForOrphanedSubtitles(
        string directory,
        string root,
        HashSet<string> seenFiles,
        List<OrphanedSubtitleInfo> orphans,
        CancellationToken ct)
    {
        var videoBaseNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var episodeMarkers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var subtitleCandidates = new List<string>();
        var localVideoCount = 0;

        try
        {
            var dirEnumOptions = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                AttributesToSkip = FileAttributes.ReparsePoint
            };

            foreach (var file in Directory.EnumerateFiles(directory, "*", dirEnumOptions))
            {
                ct.ThrowIfCancellationRequested();
                var ext = Path.GetExtension(file);
                if (VideoExtensions.Contains(ext))
                {
                    var baseName = Path.GetFileNameWithoutExtension(file);
                    if (!string.IsNullOrEmpty(baseName))
                    {
                        localVideoCount++;
                        videoBaseNames.Add(baseName);
                        if (TryExtractEpisodeMarker(baseName, out var marker))
                        {
                            episodeMarkers.Add(marker);
                        }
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

        if (subtitleCandidates.Count == 0)
        {
            return;
        }

        var parentVideoCount = 0;
        var nestedFolderMatchesParentVideo = false;
        if (TryFindSubsParentDirectory(directory, root, out var parentMediaDir, out var nestedFolderNames))
        {
            var parentVideoBaseNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var parentEpisodeMarkers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                var parentEnumOptions = new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    RecurseSubdirectories = false,
                    AttributesToSkip = FileAttributes.ReparsePoint
                };

                foreach (var parentFile in Directory.EnumerateFiles(parentMediaDir, "*", parentEnumOptions))
                {
                    ct.ThrowIfCancellationRequested();
                    var ext = Path.GetExtension(parentFile);
                    if (!VideoExtensions.Contains(ext))
                        continue;

                    var baseName = Path.GetFileNameWithoutExtension(parentFile);
                    if (string.IsNullOrEmpty(baseName))
                        continue;

                    parentVideoCount++;
                    videoBaseNames.Add(baseName);
                    parentVideoBaseNames.Add(baseName);

                    if (TryExtractEpisodeMarker(baseName, out var marker))
                    {
                        episodeMarkers.Add(marker);
                        parentEpisodeMarkers.Add(marker);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Best effort parent inspection.
            }

            if (nestedFolderNames.Count > 0 && parentVideoCount > 0)
            {
                foreach (var folderName in nestedFolderNames)
                {
                    if (parentVideoBaseNames.Contains(folderName) ||
                        (TryExtractEpisodeMarker(folderName, out var folderMarker) && parentEpisodeMarkers.Contains(folderMarker)))
                    {
                        nestedFolderMatchesParentVideo = true;
                        break;
                    }
                }
            }
        }

        // A standalone language subtitle (ar.srt, English.srt, Subs/ar/ar.srt) belongs to a
        // present video whenever any video sits in the same folder or in the Subs parent
        // folder — including beside the video itself and when the parent holds several
        // videos/episodes. Flagging it as orphaned risks bulk-deleting a needed subtitle;
        // the safe failure direction is to only report it when no video is nearby at all.
        var allowStandaloneSubsMatch = localVideoCount > 0 || parentVideoCount > 0;

        foreach (var subPath in subtitleCandidates)
        {
            ct.ThrowIfCancellationRequested();
            if (!seenFiles.Add(subPath))
                continue;

            var subBaseName = Path.GetFileNameWithoutExtension(subPath);
            if (nestedFolderMatchesParentVideo ||
                IsSubtitleMatched(subBaseName, videoBaseNames, episodeMarkers) ||
                (allowStandaloneSubsMatch && !TryExtractEpisodeMarker(subBaseName, out _) && IsStandaloneLanguageSubtitle(subBaseName)))
            {
                continue;
            }

            long sizeBytes = 0;
            DateTime? lastWriteUtc = null;
            try
            {
                var info = new FileInfo(subPath);
                sizeBytes = info.Length;
                lastWriteUtc = info.LastWriteTimeUtc;
            }
            catch
            {
                // Best effort identity read; deletion revalidates regardless.
            }

            orphans.Add(new OrphanedSubtitleInfo(
                subPath,
                Path.GetFileName(subPath),
                directory,
                sizeBytes,
                lastWriteUtc));
        }
    }

    private static bool TryFindSubsParentDirectory(
        string directory,
        string root,
        out string parentMediaDir,
        out List<string> nestedFolderNames)
    {
        parentMediaDir = string.Empty;
        nestedFolderNames = new List<string>();

        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));

        while (!string.IsNullOrEmpty(current) &&
               !string.Equals(current, normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            var folderName = Path.GetFileName(current);
            var parentInfo = Directory.GetParent(current);
            if (parentInfo is null)
            {
                break;
            }

            var parentPath = Path.TrimEndingDirectorySeparator(parentInfo.FullName);
            if (!IsWithinRoot(parentPath, normalizedRoot))
            {
                break;
            }

            if (string.Equals(folderName, "Subs", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(folderName, "Subtitles", StringComparison.OrdinalIgnoreCase))
            {
                if (Directory.Exists(parentPath) && !HasReparseComponents(parentPath))
                {
                    parentMediaDir = parentPath;
                    return true;
                }

                return false;
            }

            if (!string.IsNullOrEmpty(folderName))
            {
                nestedFolderNames.Add(folderName);
            }

            current = parentPath;
        }

        return false;
    }

    private static bool IsWithinRoot(string candidate, string normalizedRoot)
    {
        var relative = Path.GetRelativePath(normalizedRoot, candidate);
        return relative == "." ||
               (!relative.Equals("..", StringComparison.Ordinal) &&
                !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                !Path.IsPathRooted(relative));
    }

    private static bool IsSubtitleMatched(
        string subBaseName,
        HashSet<string> videoBaseNames,
        HashSet<string>? episodeMarkers = null)
    {
        if (string.IsNullOrEmpty(subBaseName))
            return false;

        if (videoBaseNames.Count > 0)
        {
            // Exact base name match: movie.srt <-> movie.mkv
            if (videoBaseNames.Contains(subBaseName))
                return true;

            // Strip trailing dot-segments that mark language/qualifier/ordinal in ANY order:
            // movie.en, movie.en.forced, movie.forced.en, Film.2.ar, Film.ar.2 all reduce to
            // the video base name. The first strip also accepts an arbitrary language code
            // (movie.fr) for parity with the historical base.lang pattern; further strips
            // must be known qualifier/language/ordinal tokens so unrelated dotted names
            // (orphan.bluray) are not excused.
            var current = subBaseName;
            for (var strip = 0; strip < 4; strip++)
            {
                var dot = current.LastIndexOf('.');
                if (dot <= 0)
                    break;

                var suffix = current[(dot + 1)..];
                var strippable = strip == 0
                    || LanguageQualifierTokens.Contains(suffix)
                    || StandaloneSubtitleTokens.Contains(suffix)
                    || IsPositiveOrdinal(suffix);
                if (!strippable)
                    break;

                current = current[..dot];
                if (videoBaseNames.Contains(current))
                    return true;
            }
        }

        // TV episode marker fallback (e.g. Subs/S01E01.ar.srt matching parent Show.S01E01.mkv)
        if (episodeMarkers is not null &&
            episodeMarkers.Count > 0 &&
            TryExtractEpisodeMarker(subBaseName, out var subEpisodeMarker) &&
            episodeMarkers.Contains(subEpisodeMarker))
        {
            return true;
        }

        return false;
    }

    private static bool IsPositiveOrdinal(string token)
    {
        return int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0;
    }

    private static bool TryExtractEpisodeMarker(string name, out string normalizedMarker)
    {
        var match = EpisodeMarkerRegex.Match(name);
        var seasonText = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[3].Value;
        var episodeText = match.Groups[2].Success ? match.Groups[2].Value : match.Groups[4].Value;
        if (match.Success &&
            int.TryParse(seasonText, NumberStyles.None, CultureInfo.InvariantCulture, out var season) &&
            int.TryParse(episodeText, NumberStyles.None, CultureInfo.InvariantCulture, out var episode))
        {
            normalizedMarker = string.Create(CultureInfo.InvariantCulture, $"S{season:D2}E{episode:D2}");
            return true;
        }

        normalizedMarker = string.Empty;
        return false;
    }

    private static bool IsStandaloneLanguageSubtitle(string subBaseName)
    {
        var tokens = subBaseName.Split(
            SubtitleTokenDelimiters,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (tokens.Length == 0)
        {
            return false;
        }

        foreach (var token in tokens)
        {
            if (!StandaloneSubtitleTokens.Contains(token) && !IsPositiveOrdinal(token))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Identity a cleanup candidate had when it was scanned.</summary>
    public sealed record CleanupCandidate(string Path, long? SizeBytes = null, DateTime? LastWriteTimeUtc = null);

    /// <summary>
    /// Validates each path against <paramref name="approvedRoots"/> (canonicalization, extension
    /// allowlist, reparse-point check, protected DB file guard, and root containment) before
    /// deleting off the UI thread.
    /// </summary>
    public static Task<SmartCleanupDeleteResult> DeleteFilesSafelyAsync(
        IEnumerable<string> paths,
        IReadOnlyList<string> approvedRoots,
        CancellationToken ct = default) =>
        DeleteFilesSafelyAsync(paths, approvedRoots, batchDeleter: null, ct);

    /// <summary>
    /// Validates each path against <paramref name="approvedRoots"/> (canonicalization, ADS/DOS-device check,
    /// protected DB file guard, extension allowlist, reparse-point check, root containment, and file
    /// existence) before invoking
    /// <paramref name="batchDeleter"/> (or permanent <see cref="File.Delete(string)"/> when null) off the UI thread.
    /// </summary>
    public static Task<SmartCleanupDeleteResult> DeleteFilesSafelyAsync(
        IEnumerable<string> paths,
        IReadOnlyList<string> approvedRoots,
        Func<IReadOnlyList<string>, SmartCleanupDeleteResult>? batchDeleter,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return DeleteCandidatesSafelyAsync(
            paths.Select(path => new CleanupCandidate(path)).ToArray(),
            approvedRoots, batchDeleter, ct);
    }

    /// <summary>
    /// Identity-checked variant: a candidate whose size/mtime no longer matches
    /// what the scan recorded (replaced after scanning) is refused, and every
    /// file is revalidated (roots, reparse, identity) immediately before the
    /// delete / batch deleter runs, narrowing the validate-to-delete window.
    /// </summary>
    public static Task<SmartCleanupDeleteResult> DeleteCandidatesSafelyAsync(
        IEnumerable<CleanupCandidate> candidates,
        IReadOnlyList<string> approvedRoots,
        Func<IReadOnlyList<string>, SmartCleanupDeleteResult>? batchDeleter = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(approvedRoots);

        var candidateList = candidates.ToArray();
        var rootList = approvedRoots.ToArray();

        return Task.Run(() =>
        {
            var normalizedRoots = NormalizeApprovedRoots(rootList);
            var deleted = new List<string>();
            var errors = new List<string>();
            var validated = new List<(string Path, long Size, DateTime LastWriteUtc)>();
            var seenValidated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var candidate in candidateList)
            {
                ct.ThrowIfCancellationRequested();

                if (!TryValidatePathForDeletion(candidate.Path, normalizedRoots, out var canonicalPath, out var reason))
                {
                    errors.Add(reason);
                    continue;
                }

                if (!TryStat(canonicalPath, out var size, out var lastWriteUtc))
                {
                    errors.Add($"File not found: {canonicalPath}");
                    continue;
                }

                if (!IdentityMatches(candidate, size, lastWriteUtc))
                {
                    errors.Add($"File changed since it was scanned, not deleted: {canonicalPath}");
                    continue;
                }

                if (batchDeleter is null)
                {
                    // Revalidate immediately before deleting: the path must
                    // still be inside the roots, reparse-free, and the same
                    // file (size+mtime) that was just validated.
                    if (!StillSameFile(canonicalPath, normalizedRoots, size, lastWriteUtc))
                    {
                        errors.Add($"File changed before deletion, not deleted: {canonicalPath}");
                        continue;
                    }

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
                    validated.Add((canonicalPath, size, lastWriteUtc));
                }
            }

            if (batchDeleter is not null && validated.Count > 0)
            {
                ct.ThrowIfCancellationRequested();

                var stillValid = new List<string>(validated.Count);
                foreach (var (path, size, lastWriteUtc) in validated)
                {
                    if (StillSameFile(path, normalizedRoots, size, lastWriteUtc))
                        stillValid.Add(path);
                    else
                        errors.Add($"File changed before deletion, not deleted: {path}");
                }

                if (stillValid.Count > 0)
                {
                    try
                    {
                        var batchResult = batchDeleter(stillValid.ToArray());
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
            }

            return new SmartCleanupDeleteResult(deleted.Count, deleted.ToArray(), errors.ToArray());
        }, ct);
    }

    private static bool IdentityMatches(CleanupCandidate candidate, long size, DateTime lastWriteUtc) =>
        (candidate.SizeBytes is null || candidate.SizeBytes.Value == size) &&
        (candidate.LastWriteTimeUtc is null || candidate.LastWriteTimeUtc.Value == lastWriteUtc);

    private static bool TryStat(string path, out long size, out DateTime lastWriteUtc)
    {
        size = 0;
        lastWriteUtc = default;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                return false;
            size = info.Length;
            lastWriteUtc = info.LastWriteTimeUtc;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool StillSameFile(string canonicalPath, string[] normalizedRoots, long size, DateTime lastWriteUtc) =>
        TryValidatePathForDeletion(canonicalPath, normalizedRoots, out var revalidated, out _) &&
        StringComparer.OrdinalIgnoreCase.Equals(revalidated, canonicalPath) &&
        TryStat(canonicalPath, out var currentSize, out var currentWriteUtc) &&
        currentSize == size &&
        currentWriteUtc == lastWriteUtc;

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
        // Win32 strips trailing dots/spaces, so "library.db." resolves to the protected file.
        if (ProtectedDatabaseFiles.Contains(fileName.TrimEnd('.', ' ')))
        {
            error = $"Cannot delete protected database file: {fileName}";
            return false;
        }

        if (!IsAllowedCleanupTarget(fileName))
        {
            error = $"File type is not allowed for cleanup deletion: {canonicalPath}";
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

    private static bool IsAllowedCleanupTarget(string fileName)
    {
        var extension = Path.GetExtension(fileName.TrimEnd('.', ' '));
        if (VideoExtensions.Contains(extension) || DeletableSubtitleExtensions.Contains(extension))
        {
            return true;
        }

        // TBDMovies' own crash-temp files (*.tbdmovies-*.tmp), the only temp shape the
        // stale-temp detector reports and cleanup is asked to remove.
        return extension.Equals(".tmp", StringComparison.OrdinalIgnoreCase) &&
               fileName.Contains(".tbdmovies-", StringComparison.OrdinalIgnoreCase);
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
        // Fail closed: an access-denied / raced component must skip this path,
        // never abort the whole scan or delete batch (and lose the results
        // already collected) with an uncaught GetAttributes throw.
        try
        {
            var root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrEmpty(root))
                return true;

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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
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
