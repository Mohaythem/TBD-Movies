using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using TBDMovies.Application.Repositories;
using TBDMovies.Domain.Library.Movies;

namespace TBDMovies.Application.Services;

/// <summary>
/// A single registered media file matched during an offline-root remap preview.
/// </summary>
public sealed record OfflineRootRemapItem(
    int MediaFileId,
    int? MovieId,
    string OldPath,
    string NewPath,
    long ExpectedSize,
    long ActualSize,
    MediaFileStatus PreviousStatus);

/// <summary>
/// A sample old-to-new path mapping shown in the remap confirmation dialog.
/// </summary>
public sealed record OfflineRootRemapSamplePair(string OldPath, string NewPath);

/// <summary>
/// Dry-run preview of relocating registered media files from an offline root to a new root on disk.
/// </summary>
public sealed record OfflineRootRemapPreview(
    string OldRoot,
    string NewRoot,
    int TotalUnderOldRoot,
    IReadOnlyList<OfflineRootRemapItem> MatchedItems,
    int UnmatchedCount,
    int ConflictCount,
    IReadOnlyList<OfflineRootRemapSamplePair> SamplePairs)
{
    public int MatchedCount => MatchedItems.Count;
}

/// <summary>
/// Outcome of executing an <see cref="OfflineRootRemapPreview"/>.
/// </summary>
public sealed record OfflineRootRemapResult(
    string OldRoot,
    string NewRoot,
    int RemappedCount,
    int UpdatedFolderConfigCount,
    IReadOnlyList<int> RemappedMediaFileIds);

/// <summary>
/// Previews and atomically executes drive-letter or storage-root relocation for offline media roots
/// without deleting or recreating <see cref="MediaFile"/> rows (preserving IDs, watch history,
/// playback progress, ratings, custom lists, and episode links).
/// </summary>
public static class OfflineRootRemapService
{
    public const string MediaFoldersSettingKey = "ui_media_folders";

    /// <summary>
    /// Scans the catalog for media files lexically under <paramref name="oldRoot"/>, maps each to
    /// <paramref name="newRoot"/> + relative path, verifies disk presence, reparse-point safety,
    /// containment, file size, and absence of destination ownership conflicts.
    /// Must be called off the UI thread.
    /// </summary>
    public static OfflineRootRemapPreview PreviewRemap(
        string oldRoot,
        string newRoot,
        ICatalogUnitOfWorkFactory uowFactory,
        int maxSamplePairs = 5)
    {
        ArgumentNullException.ThrowIfNull(uowFactory);
        if (string.IsNullOrWhiteSpace(oldRoot))
            throw new ArgumentException("Old root must be specified.", nameof(oldRoot));
        if (string.IsNullOrWhiteSpace(newRoot))
            throw new ArgumentException("New root must be specified.", nameof(newRoot));

        var trimmedOldRoot = oldRoot.Trim();
        var canonicalNewRoot = ValidateAccessibleNewRoot(newRoot);

        // Read catalog snapshot and close unit-of-work before performing any disk I/O.
        IReadOnlyList<MediaFile> allFiles;
        using (var uow = uowFactory.BeginReadOnly())
        {
            allFiles = uow.MediaFiles.ListAll();
        }

        var existingOwners = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in allFiles)
        {
            var key = NormalizePathForOwnershipKey(file.CurrentPath);
            if (!string.IsNullOrEmpty(key))
            {
                existingOwners[key] = file.Id;
            }
        }

        var sameRoot = LexicalRootEquals(trimmedOldRoot, canonicalNewRoot);
        var matched = new List<OfflineRootRemapItem>();
        var claimedDestinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var totalUnderOldRoot = 0;
        var unmatchedCount = 0;
        var conflictCount = 0;

        foreach (var file in allFiles.OrderBy(f => f.Id))
        {
            if (!TryExtractRelativeSegments(file.CurrentPath, trimmedOldRoot, out var relativeSegments, out var hasUnsafeSegment))
            {
                continue;
            }

            totalUnderOldRoot++;

            if (sameRoot || hasUnsafeSegment || relativeSegments.Length == 0)
            {
                unmatchedCount++;
                continue;
            }

            if (!TryResolveSafeCandidatePath(canonicalNewRoot, relativeSegments, out var candidatePath))
            {
                unmatchedCount++;
                continue;
            }

            if (!TryVerifyCandidateFile(canonicalNewRoot, candidatePath, file.FileSize, out var actualSize))
            {
                unmatchedCount++;
                continue;
            }

            var candidateKey = NormalizePathForOwnershipKey(candidatePath);
            if ((existingOwners.TryGetValue(candidateKey, out var ownerId) && ownerId != file.Id)
                || !claimedDestinations.Add(candidateKey))
            {
                conflictCount++;
                continue;
            }

            matched.Add(new OfflineRootRemapItem(
                file.Id,
                file.MovieId,
                file.CurrentPath,
                candidatePath,
                file.FileSize,
                actualSize,
                file.Status));
        }

        var sampleLimit = Math.Max(0, maxSamplePairs);
        var samplePairs = matched
            .Take(sampleLimit)
            .Select(item => new OfflineRootRemapSamplePair(item.OldPath, item.NewPath))
            .ToArray();

        return new OfflineRootRemapPreview(
            trimmedOldRoot,
            canonicalNewRoot,
            totalUnderOldRoot,
            matched.ToArray(),
            unmatchedCount,
            conflictCount,
            samplePairs);
    }

    /// <summary>
    /// Atomically updates all matched <see cref="MediaFile"/> paths (and sets status to Present)
    /// inside a single unit-of-work transaction, then updates matching <c>ui_media_folders</c> entries.
    /// Must be called off the UI thread.
    /// </summary>
    public static OfflineRootRemapResult ExecuteRemap(
        OfflineRootRemapPreview preview,
        ICatalogUnitOfWorkFactory uowFactory,
        ISettingsRepository? settingsRepository = null,
        Func<DateTimeOffset>? clock = null)
    {
        ArgumentNullException.ThrowIfNull(preview);
        ArgumentNullException.ThrowIfNull(uowFactory);

        if (preview.MatchedItems.Count == 0)
        {
            return new OfflineRootRemapResult(
                preview.OldRoot,
                preview.NewRoot,
                RemappedCount: 0,
                UpdatedFolderConfigCount: 0,
                RemappedMediaFileIds: Array.Empty<int>());
        }

        // Perform all filesystem verification strictly BEFORE acquiring the SQLite write transaction.
        var canonicalNewRoot = ValidateAccessibleNewRoot(preview.NewRoot);
        var verifiedSizes = new Dictionary<int, long>(preview.MatchedItems.Count);
        var seenDestinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in preview.MatchedItems)
        {
            var destKey = NormalizePathForOwnershipKey(item.NewPath);
            if (!seenDestinations.Add(destKey))
            {
                throw new InvalidOperationException(
                    string.Create(CultureInfo.InvariantCulture, $"Duplicate remap destination detected: {item.NewPath}"));
            }

            if (!IsStrictlyInsideDirectory(canonicalNewRoot, item.NewPath)
                || !TryVerifyCandidateFile(canonicalNewRoot, item.NewPath, item.ExpectedSize, out var actualSize))
            {
                throw new InvalidOperationException(
                    string.Create(CultureInfo.InvariantCulture, $"Destination file is no longer valid for remap: {item.NewPath}"));
            }

            verifiedSizes[item.MediaFileId] = actualSize;
        }

        var now = (clock ?? (() => DateTimeOffset.UtcNow))();
        var remappedIds = new List<int>(preview.MatchedItems.Count);

        // Single atomic unit-of-work transaction: preserves MediaFile.Id and all FK/personal data.
        using (var uow = uowFactory.Begin())
        {
            foreach (var item in preview.MatchedItems)
            {
                var current = uow.MediaFiles.GetById(item.MediaFileId)
                    ?? throw new InvalidOperationException(
                        string.Create(CultureInfo.InvariantCulture, $"Media file {item.MediaFileId} no longer exists."));

                if (!LexicalPathEquals(current.CurrentPath, item.OldPath))
                {
                    throw new InvalidOperationException(
                        string.Create(CultureInfo.InvariantCulture, $"Media file {item.MediaFileId} path changed before remap execution."));
                }

                var existingAtDest = uow.MediaFiles.GetByPath(item.NewPath);
                if (existingAtDest is not null && existingAtDest.Id != current.Id)
                {
                    throw new InvalidOperationException(
                        string.Create(CultureInfo.InvariantCulture, $"Destination path is already owned by media file {existingAtDest.Id}: {item.NewPath}"));
                }

                var extension = !string.IsNullOrWhiteSpace(current.Extension)
                    ? current.Extension
                    : ResolveExtension(item.NewPath);

                var facts = new VerifiedMediaFileFacts(
                    currentPath: item.NewPath,
                    fileSize: verifiedSizes[item.MediaFileId],
                    extension: extension,
                    resolution: current.Resolution,
                    codec: current.Codec,
                    source: current.Source,
                    observedAt: now);

                if (current.Status != MediaFileStatus.Missing)
                {
                    uow.MediaFiles.MarkMissing(current.Id, now);
                }

                uow.MediaFiles.Relink(current.Id, current.CurrentPath, facts);
                remappedIds.Add(current.Id);
            }

            uow.Commit();
        }

        // Update ui_media_folders after closing the catalog UoW so DatabaseWriteGate is never nested.
        var updatedFolderConfigCount = 0;
        if (settingsRepository is not null)
        {
            updatedFolderConfigCount = UpdateConfiguredMediaFolders(
                settingsRepository,
                preview.OldRoot,
                canonicalNewRoot,
                now);
        }

        return new OfflineRootRemapResult(
            preview.OldRoot,
            canonicalNewRoot,
            remappedIds.Count,
            updatedFolderConfigCount,
            remappedIds.ToArray());
    }

    private static int UpdateConfiguredMediaFolders(
        ISettingsRepository settingsRepository,
        string oldRoot,
        string newRoot,
        DateTimeOffset now)
    {
        var raw = settingsRepository.Get(MediaFoldersSettingKey);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return 0;
        }

        var entries = MediaFolderConfigCodec.Parse(raw);
        if (entries.Count == 0)
        {
            return 0;
        }

        var updatedEntries = new List<MediaFolderEntry>(entries.Count);
        var updatedCount = 0;

        foreach (var entry in entries)
        {
            if (TryRemapDirectoryPath(entry.Path, oldRoot, newRoot, out var remappedPath))
            {
                updatedEntries.Add(entry with { Path = remappedPath });
                updatedCount++;
            }
            else
            {
                updatedEntries.Add(entry);
            }
        }

        if (updatedCount > 0)
        {
            var serialized = MediaFolderConfigCodec.Serialize(updatedEntries);
            settingsRepository.Set(MediaFoldersSettingKey, serialized, now);
        }

        return updatedCount;
    }

    internal static bool TryRemapDirectoryPath(
        string folderPath,
        string oldRoot,
        string newRoot,
        out string remappedPath)
    {
        remappedPath = string.Empty;
        if (string.IsNullOrWhiteSpace(folderPath))
        {
            return false;
        }

        if (LexicalRootEquals(folderPath, oldRoot))
        {
            remappedPath = newRoot;
            return true;
        }

        if (!TryExtractRelativeSegments(folderPath, oldRoot, out var relativeSegments, out var hasUnsafeSegment)
            || hasUnsafeSegment
            || relativeSegments.Length == 0)
        {
            return false;
        }

        var combined = Path.Combine(new[] { newRoot }.Concat(relativeSegments).ToArray());
        remappedPath = combined;
        return true;
    }

    private static string ValidateAccessibleNewRoot(string newRoot)
    {
        var trimmed = newRoot.Trim();
        if (!Path.IsPathFullyQualified(trimmed))
        {
            throw new ArgumentException("New root must be an absolute path.", nameof(newRoot));
        }

        var canonical = Path.GetFullPath(trimmed);
        if (!Directory.Exists(canonical))
        {
            throw new DirectoryNotFoundException($"New root directory does not exist: {canonical}");
        }

        if (HasReparsePointComponent(canonical))
        {
            throw new InvalidOperationException($"New root cannot contain symlinks or reparse points: {canonical}");
        }

        return canonical;
    }

    private static bool TryResolveSafeCandidatePath(
        string canonicalNewRoot,
        string[] relativeSegments,
        out string candidatePath)
    {
        candidatePath = string.Empty;
        try
        {
            var parts = new string[relativeSegments.Length + 1];
            parts[0] = canonicalNewRoot;
            Array.Copy(relativeSegments, 0, parts, 1, relativeSegments.Length);
            var combined = Path.GetFullPath(Path.Combine(parts));
            if (!IsStrictlyInsideDirectory(canonicalNewRoot, combined))
            {
                return false;
            }

            candidatePath = combined;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool TryVerifyCandidateFile(
        string canonicalNewRoot,
        string candidatePath,
        long expectedSize,
        out long actualSize)
    {
        actualSize = 0;
        try
        {
            if (!IsStrictlyInsideDirectory(canonicalNewRoot, candidatePath))
            {
                return false;
            }

            if (!File.Exists(candidatePath))
            {
                return false;
            }

            if (HasReparsePointComponent(candidatePath))
            {
                return false;
            }

            var info = new FileInfo(candidatePath);
            if (!info.Exists || info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }

            actualSize = info.Length;
            if (expectedSize > 0 && actualSize != expectedSize)
            {
                return false;
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool IsStrictlyInsideDirectory(string rootDir, string candidatePath)
    {
        try
        {
            var fullRoot = Path.GetFullPath(rootDir);
            var fullCandidate = Path.GetFullPath(candidatePath);
            var relative = Path.GetRelativePath(fullRoot, fullCandidate);
            if (string.IsNullOrEmpty(relative)
                || relative.Equals(".", StringComparison.Ordinal)
                || relative.Equals("..", StringComparison.Ordinal)
                || relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || relative.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal)
                || Path.IsPathRooted(relative))
            {
                return false;
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool HasReparsePointComponent(string fullPath)
    {
        try
        {
            var normalized = Path.GetFullPath(fullPath);
            var root = Path.GetPathRoot(normalized);
            if (string.IsNullOrEmpty(root))
            {
                return true;
            }

            var current = root;
            var remainder = normalized[root.Length..];
            foreach (var part in remainder.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                if (!File.Exists(current) && !Directory.Exists(current))
                {
                    // Could be a broken symlink; check LinkTarget via FileSystemInfo.
                    if (new FileInfo(current).LinkTarget is not null || new DirectoryInfo(current).LinkTarget is not null)
                    {
                        return true;
                    }
                    break;
                }

                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }
            }

            return false;
        }
        catch (Exception)
        {
            return true;
        }
    }

    /// <summary>
    /// Lexically extracts relative path segments from <paramref name="filePath"/> when it is under
    /// <paramref name="oldRoot"/>, working consistently for Windows drive/UNC roots and POSIX paths.
    /// </summary>
    internal static bool TryExtractRelativeSegments(
        string filePath,
        string oldRoot,
        out string[] relativeSegments,
        out bool hasUnsafeSegment)
    {
        relativeSegments = Array.Empty<string>();
        hasUnsafeSegment = false;

        if (string.IsNullOrWhiteSpace(filePath) || string.IsNullOrWhiteSpace(oldRoot))
        {
            return false;
        }

        var normalizedFile = NormalizeLexicalPath(filePath);
        var normalizedRoot = NormalizeLexicalPrefix(oldRoot);
        if (string.IsNullOrEmpty(normalizedFile) || string.IsNullOrEmpty(normalizedRoot))
        {
            return false;
        }

        string relativePart;
        if (normalizedRoot.EndsWith('\\'))
        {
            if (!normalizedFile.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase)
                || normalizedFile.Length <= normalizedRoot.Length)
            {
                return false;
            }

            relativePart = normalizedFile[normalizedRoot.Length..];
        }
        else
        {
            if (!normalizedFile.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase)
                || normalizedFile.Length <= normalizedRoot.Length
                || normalizedFile[normalizedRoot.Length] != '\\')
            {
                return false;
            }

            relativePart = normalizedFile[(normalizedRoot.Length + 1)..];
        }

        var rawSegments = relativePart.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (rawSegments.Length == 0)
        {
            return false;
        }

        foreach (var seg in rawSegments)
        {
            if (seg.Equals("..", StringComparison.Ordinal)
                || seg.Equals(".", StringComparison.Ordinal)
                || seg.Contains(':', StringComparison.Ordinal))
            {
                hasUnsafeSegment = true;
                return true;
            }
        }

        relativeSegments = rawSegments;
        return true;
    }

    private static string NormalizeLexicalPath(string path)
    {
        var unified = path.Trim().Replace('/', '\\');
        if (unified.Length == 2 && char.IsLetter(unified[0]) && unified[1] == ':')
        {
            return unified + "\\";
        }

        return unified;
    }

    private static string NormalizeLexicalPrefix(string root)
    {
        var unified = root.Trim().Replace('/', '\\');
        if (unified.Length == 0)
        {
            return string.Empty;
        }

        // Bare Windows drive root: "D:" or "D:\" -> "D:\"
        if (unified.Length >= 2 && char.IsLetter(unified[0]) && unified[1] == ':')
        {
            var rest = unified[2..].TrimEnd('\\');
            return rest.Length == 0 ? unified[..2] + "\\" : unified[..2] + rest;
        }

        // Bare POSIX root "/" -> "\"
        var trimmed = unified.TrimEnd('\\');
        if (trimmed.Length == 0)
        {
            return "\\";
        }

        return trimmed;
    }

    private static bool LexicalRootEquals(string left, string right) =>
        string.Equals(
            NormalizeLexicalPrefix(left),
            NormalizeLexicalPrefix(right),
            StringComparison.OrdinalIgnoreCase);

    private static bool LexicalPathEquals(string left, string right) =>
        string.Equals(
            NormalizeLexicalPath(left).TrimEnd('\\'),
            NormalizeLexicalPath(right).TrimEnd('\\'),
            StringComparison.OrdinalIgnoreCase);

    private static string NormalizePathForOwnershipKey(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        var trimmed = path.Trim();
        if (Path.IsPathFullyQualified(trimmed))
        {
            try
            {
                return Path.GetFullPath(trimmed).ToUpperInvariant();
            }
            catch (Exception)
            {
                // Fall back to lexical normalization below.
            }
        }

        return NormalizeLexicalPath(trimmed).TrimEnd('\\').ToUpperInvariant();
    }

    private static string ResolveExtension(string path)
    {
        var ext = Path.GetExtension(path);
        if (!string.IsNullOrWhiteSpace(ext) && ext.StartsWith('.') && ext.Length >= 2)
        {
            return ext;
        }

        return ".bin";
    }
}
