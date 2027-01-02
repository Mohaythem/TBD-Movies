using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using TBDMovies.Application.Dto;
using TBDMovies.Domain.Core.Safety;
using TBDMovies.Domain.Media;

namespace TBDMovies.Application.Services;

public static class StorageAnalysisService
{
    private const int PartialHashChunkSize = 64 * 1024;
    private const int FullHashThresholdBytes = 192 * 1024;

    private static readonly string[] ByteUnits = { "B", "KB", "MB", "GB", "TB" };

    private static readonly HashSet<string> ScanVideoExtensions = BuildScanVideoExtensions();

    private static HashSet<string> BuildScanVideoExtensions()
    {
        var set = new HashSet<string>(MediaFormatPolicy.SupportedVideoExtensions, StringComparer.OrdinalIgnoreCase)
        {
            ".webm",
            ".ts"
        };
        return set;
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0)
        {
            return "0 B";
        }

        if (bytes < 1024)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
        }

        double value = bytes;
        var unitIndex = 0;
        while (value >= 1024.0 && unitIndex < ByteUnits.Length - 1)
        {
            value /= 1024.0;
            unitIndex++;
        }

        return string.Create(CultureInfo.InvariantCulture, $"{value:0.##} {ByteUnits[unitIndex]}");
    }

    public static IReadOnlyList<DuplicateGroup> FindLibraryDuplicates(IReadOnlyList<MediaFileStorageRow> rows)
    {
        if (rows is null || rows.Count == 0)
        {
            return Array.Empty<DuplicateGroup>();
        }

        // Only files currently present on disk can be real duplicates; missing/offline paths
        // must never inflate duplicate counts or be suggested for recycling.
        var distinctRows = DeduplicateRows(rows)
            .Where(r => r.IsPresent)
            .ToList();
        if (distinctRows.Count < 2)
        {
            return Array.Empty<DuplicateGroup>();
        }

        var groups = new List<DuplicateGroup>();
        var sameExternalIdMovieIds = new HashSet<int>();

        // (a) SameExternalIdMovie: 2+ distinct MovieIds sharing the same non-empty (MovieProvider, MovieExternalId).
        // Computed before MultiFileMovie so movies already covered here are not double-counted with conflicting
        // keep recommendations in MultiFileMovie.
        foreach (var extGroup in distinctRows
                     .Where(r => r.MovieId.HasValue
                                 && !string.IsNullOrWhiteSpace(r.MovieProvider)
                                 && !string.IsNullOrWhiteSpace(r.MovieExternalId))
                     .GroupBy(r => (
                         Provider: r.MovieProvider!.Trim().ToUpperInvariant(),
                         ExternalId: r.MovieExternalId!.Trim().ToUpperInvariant())))
        {
            var files = extGroup.ToList();
            if (files.Count <= 1)
            {
                continue;
            }

            var distinctMovieIds = files.Select(f => f.MovieId!.Value).Distinct().ToList();
            if (distinctMovieIds.Count < 2)
            {
                continue;
            }

            foreach (var movieId in distinctMovieIds)
            {
                sameExternalIdMovieIds.Add(movieId);
            }

            var orderedRows = OrderLibraryCandidates(files);
            var primary = orderedRows[0];
            var title = orderedRows.Select(f => f.MovieTitle).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t))
                        ?? $"Movie #{primary.MovieId!.Value}";

            groups.Add(CreateLibraryDuplicateGroup(
                DuplicateGroupKind.SameExternalIdMovie,
                primary.MovieId,
                title,
                orderedRows));
        }

        // (b) MultiFileMovie: same MovieId with >1 distinct files (excluding MovieIds already in SameExternalIdMovie).
        foreach (var movieGroup in distinctRows
                     .Where(r => r.MovieId.HasValue && !sameExternalIdMovieIds.Contains(r.MovieId.Value))
                     .GroupBy(r => r.MovieId!.Value))
        {
            var files = movieGroup.ToList();
            if (files.Count <= 1)
            {
                continue;
            }

            var title = files.Select(f => f.MovieTitle).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t))
                        ?? $"Movie #{movieGroup.Key}";

            groups.Add(CreateLibraryDuplicateGroup(
                DuplicateGroupKind.MultiFileMovie,
                movieGroup.Key,
                title,
                files));
        }

        // (c) MultiFileEpisode: same (ShowId, SeasonNumber, EpisodeNumber) with >1 distinct files.
        foreach (var episodeGroup in distinctRows
                     .Where(r => r.ShowId.HasValue && r.SeasonNumber.HasValue && r.EpisodeNumber.HasValue)
                     .GroupBy(r => (ShowId: r.ShowId!.Value, Season: r.SeasonNumber!.Value, Episode: r.EpisodeNumber!.Value)))
        {
            var files = episodeGroup.ToList();
            if (files.Count <= 1)
            {
                continue;
            }

            var showTitle = files.Select(f => f.ShowTitle).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t))
                            ?? $"Show #{episodeGroup.Key.ShowId}";
            var title = string.Create(
                CultureInfo.InvariantCulture,
                $"{showTitle} · S{episodeGroup.Key.Season:D2}E{episodeGroup.Key.Episode:D2}");

            groups.Add(CreateLibraryDuplicateGroup(
                DuplicateGroupKind.MultiFileEpisode,
                episodeGroup.Key.ShowId,
                title,
                files));
        }

        return groups
            .OrderByDescending(g => g.ReclaimableBytes)
            .ThenBy(g => g.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.Kind)
            .ToArray();
    }

    public static StorageAnalysisSummary BuildStorageAnalysis(
        IReadOnlyList<MediaFileStorageRow> rows,
        IReadOnlyList<DuplicateGroup> duplicateGroups)
    {
        var distinctRows = rows is null || rows.Count == 0
            ? new List<MediaFileStorageRow>()
            : DeduplicateRows(rows).Where(r => r.FileSizeBytes >= 0).ToList();

        long totalBytes = 0;
        long moviesBytes = 0;
        long tvBytes = 0;
        var totalFileCount = distinctRows.Count;
        var movieFileCount = 0;
        var tvFileCount = 0;

        var resolutionTotals = new Dictionary<string, (long Bytes, int Count)>(StringComparer.Ordinal);
        var driveTotals = new Dictionary<string, (long Bytes, int Count)>(StringComparer.OrdinalIgnoreCase);
        var movieTotals = new Dictionary<int, (string Title, long Bytes, int Count)>();
        var showTotals = new Dictionary<int, (string Title, long Bytes, int Count)>();

        foreach (var row in distinctRows)
        {
            var size = row.FileSizeBytes;
            totalBytes += size;

            if (row.MovieId.HasValue)
            {
                moviesBytes += size;
                movieFileCount++;

                var movieId = row.MovieId.Value;
                var movieTitle = !string.IsNullOrWhiteSpace(row.MovieTitle) ? row.MovieTitle : $"Movie #{movieId}";
                if (movieTotals.TryGetValue(movieId, out var existingMovie))
                {
                    movieTotals[movieId] = (existingMovie.Title, existingMovie.Bytes + size, existingMovie.Count + 1);
                }
                else
                {
                    movieTotals[movieId] = (movieTitle, size, 1);
                }
            }
            else if (row.ShowId.HasValue)
            {
                tvBytes += size;
                tvFileCount++;

                var showId = row.ShowId.Value;
                var showTitle = !string.IsNullOrWhiteSpace(row.ShowTitle) ? row.ShowTitle : $"Show #{showId}";
                if (showTotals.TryGetValue(showId, out var existingShow))
                {
                    showTotals[showId] = (existingShow.Title, existingShow.Bytes + size, existingShow.Count + 1);
                }
                else
                {
                    showTotals[showId] = (showTitle, size, 1);
                }
            }

            var resBucket = ClassifyResolutionBucket(row.Resolution);
            if (resolutionTotals.TryGetValue(resBucket, out var existingRes))
            {
                resolutionTotals[resBucket] = (existingRes.Bytes + size, existingRes.Count + 1);
            }
            else
            {
                resolutionTotals[resBucket] = (size, 1);
            }

            var driveKey = ExtractDriveRoot(row.FilePath);
            if (driveTotals.TryGetValue(driveKey, out var existingDrive))
            {
                driveTotals[driveKey] = (existingDrive.Bytes + size, existingDrive.Count + 1);
            }
            else
            {
                driveTotals[driveKey] = (size, 1);
            }
        }

        var resolutionBreakdown = resolutionTotals
            .Where(kvp => kvp.Value.Count > 0)
            .OrderByDescending(kvp => kvp.Value.Bytes)
            .ThenBy(kvp => kvp.Key, StringComparer.Ordinal)
            .Select(kvp => new StorageBreakdownBucket(
                kvp.Key,
                kvp.Key,
                kvp.Value.Bytes,
                kvp.Value.Count,
                totalBytes > 0 ? Math.Round(kvp.Value.Bytes * 100.0 / totalBytes, 1) : 0.0))
            .ToArray();

        var driveBreakdown = driveTotals
            .Where(kvp => kvp.Value.Count > 0)
            .OrderByDescending(kvp => kvp.Value.Bytes)
            .ThenBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kvp => new StorageBreakdownBucket(
                kvp.Key,
                kvp.Key,
                kvp.Value.Bytes,
                kvp.Value.Count,
                totalBytes > 0 ? Math.Round(kvp.Value.Bytes * 100.0 / totalBytes, 1) : 0.0))
            .ToArray();

        var largestItems = movieTotals
            .Select(kvp => new StorageLargestItem("Movie", kvp.Key, kvp.Value.Title, kvp.Value.Bytes, kvp.Value.Count))
            .Concat(showTotals.Select(kvp => new StorageLargestItem("Show", kvp.Key, kvp.Value.Title, kvp.Value.Bytes, kvp.Value.Count)))
            .OrderByDescending(i => i.TotalBytes)
            .ThenBy(i => i.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.ItemId)
            .Take(10)
            .ToArray();

        var safeGroups = duplicateGroups ?? Array.Empty<DuplicateGroup>();
        var reclaimableByPath = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        foreach (var group in safeGroups)
        {
            if (group.Files is null)
            {
                continue;
            }

            foreach (var file in group.Files)
            {
                if (file.IsRecommendedToKeep || !file.IsPresent)
                {
                    continue;
                }

                var pathKey = NormalizePathForDedup(file.FilePath);
                if (!reclaimableByPath.ContainsKey(pathKey))
                {
                    reclaimableByPath[pathKey] = Math.Max(0L, file.FileSizeBytes);
                }
            }
        }

        long reclaimableBytes = 0;
        foreach (var bytes in reclaimableByPath.Values)
        {
            reclaimableBytes += bytes;
        }

        return new StorageAnalysisSummary(
            TotalBytes: totalBytes,
            MoviesBytes: moviesBytes,
            TvBytes: tvBytes,
            TotalFileCount: totalFileCount,
            MovieFileCount: movieFileCount,
            TvFileCount: tvFileCount,
            ReclaimableDuplicateBytes: reclaimableBytes,
            DuplicateGroupCount: safeGroups.Count,
            DuplicateExtraFileCount: reclaimableByPath.Count,
            ResolutionBreakdown: resolutionBreakdown,
            DriveBreakdown: driveBreakdown,
            LargestItems: largestItems);
    }

    public static Task<IReadOnlyList<DuplicateGroup>> FindExactBinaryDuplicatesAsync(
        IReadOnlyList<string> approvedRoots,
        IReadOnlyDictionary<string, MediaFileStorageRow>? registeredByPath = null,
        CancellationToken ct = default)
    {
        return Task.Run<IReadOnlyList<DuplicateGroup>>(
            () => FindExactBinaryDuplicatesCore(approvedRoots, registeredByPath, ct),
            ct);
    }

    private static IReadOnlyList<DuplicateGroup> FindExactBinaryDuplicatesCore(
        IReadOnlyList<string> approvedRoots,
        IReadOnlyDictionary<string, MediaFileStorageRow>? registeredByPath,
        CancellationToken ct)
    {
        if (approvedRoots is null || approvedRoots.Count == 0)
        {
            return Array.Empty<DuplicateGroup>();
        }

        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var bySize = new Dictionary<long, List<string>>();

        var enumOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false
        };

        foreach (var root in approvedRoots)
        {
            ct.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            string fullRoot;
            try
            {
                fullRoot = Path.GetFullPath(root);
            }
            catch
            {
                continue;
            }

            if (!Directory.Exists(fullRoot) || PathSafetyGuards.IsReparsePoint(fullRoot))
            {
                continue;
            }

            IEnumerable<string> enumeratedFiles;
            try
            {
                enumeratedFiles = Directory.EnumerateFiles(fullRoot, "*", enumOptions);
            }
            catch
            {
                continue;
            }

            // Audit 2026-12-29 B: EnumerateFiles is lazy - a root that disconnects or a
            // subdirectory that becomes inaccessible mid-walk throws during iteration, not
            // at creation. Keep whatever was collected and move to the next root instead of
            // losing the whole deep scan.
            using var enumerator = enumeratedFiles.GetEnumerator();
            while (true)
            {
                string filePath;
                try
                {
                    if (!enumerator.MoveNext())
                    {
                        break;
                    }

                    filePath = enumerator.Current;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    break;
                }

                ct.ThrowIfCancellationRequested();

                if (PathSafetyGuards.HasAlternateDataStream(filePath))
                {
                    continue;
                }

                string ext;
                try
                {
                    ext = Path.GetExtension(filePath);
                }
                catch
                {
                    continue;
                }

                if (string.IsNullOrEmpty(ext) || !ScanVideoExtensions.Contains(ext))
                {
                    continue;
                }

                string canonicalPath;
                FileInfo info;
                try
                {
                    canonicalPath = Path.GetFullPath(filePath);
                    if (!seenPaths.Add(canonicalPath))
                    {
                        continue;
                    }

                    info = new FileInfo(canonicalPath);
                    if (!info.Exists || PathSafetyGuards.IsReparsePoint(info))
                    {
                        continue;
                    }

                    var length = info.Length;
                    if (length <= 0)
                    {
                        continue;
                    }

                    if (!bySize.TryGetValue(length, out var list))
                    {
                        list = new List<string>();
                        bySize[length] = list;
                    }

                    list.Add(canonicalPath);
                }
                catch
                {
                    continue;
                }
            }
        }

        var groups = new List<DuplicateGroup>();
        var buffer = new byte[PartialHashChunkSize];

        foreach (var sizeBucket in bySize)
        {
            ct.ThrowIfCancellationRequested();

            if (sizeBucket.Value.Count < 2)
            {
                continue;
            }

            var fileLength = sizeBucket.Key;
            var byHash = new Dictionary<string, List<string>>(StringComparer.Ordinal);

            foreach (var path in sizeBucket.Value)
            {
                ct.ThrowIfCancellationRequested();

                var hashHex = TryComputePartialSha256(path, fileLength, buffer, ct);
                if (hashHex is null)
                {
                    continue;
                }

                if (!byHash.TryGetValue(hashHex, out var matchingPaths))
                {
                    matchingPaths = new List<string>();
                    byHash[hashHex] = matchingPaths;
                }

                matchingPaths.Add(path);
            }

            foreach (var hashGroup in byHash.Values)
            {
                if (hashGroup.Count < 2)
                {
                    continue;
                }

                // The sampled hash above is only a prefilter for files over the full-hash
                // threshold: identical head/middle/tail samples do NOT prove byte identity.
                // Confirm every sampled collision with a full-file hash before labelling a
                // group ExactBinaryMatch, because these groups feed bulk-delete cleanup.
                foreach (var confirmedGroup in ConfirmExactMatches(hashGroup, fileLength, buffer, ct))
                {
                var enriched = confirmedGroup
                    .Select(path => (Path: path, Row: TryLookupRegistered(registeredByPath, path)))
                    .OrderByDescending(x => x.Row is not null)
                    .ThenBy(x => x.Path.Length)
                    .ThenBy(x => x.Path, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var candidates = new DuplicateFileCandidate[enriched.Count];
                for (var i = 0; i < enriched.Count; i++)
                {
                    var item = enriched[i];
                    var row = item.Row;
                    candidates[i] = new DuplicateFileCandidate(
                        MediaFileId: row?.MediaFileId,
                        FilePath: item.Path,
                        FileSizeBytes: fileLength,
                        Resolution: row?.Resolution,
                        Codec: row?.Codec,
                        Source: row?.Source,
                        IsRecommendedToKeep: i == 0,
                        IsPresent: true);
                }

                var primary = enriched[0];
                var primaryItemId = primary.Row?.MovieId ?? primary.Row?.ShowId;
                var title = !string.IsNullOrWhiteSpace(primary.Row?.MovieTitle)
                    ? primary.Row!.MovieTitle!
                    : !string.IsNullOrWhiteSpace(primary.Row?.ShowTitle)
                        ? primary.Row!.ShowTitle!
                        : Path.GetFileName(primary.Path);

                var totalBytes = fileLength * candidates.Length;
                var reclaimableBytes = fileLength * (candidates.Length - 1);

                groups.Add(new DuplicateGroup(
                    DuplicateGroupKind.ExactBinaryMatch,
                    primaryItemId,
                    title,
                    totalBytes,
                    reclaimableBytes,
                    candidates));
                }
            }
        }

        return groups
            .OrderByDescending(g => g.ReclaimableBytes)
            .ThenBy(g => g.Title, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string? TryComputePartialSha256(
        string filePath,
        long expectedLength,
        byte[] buffer,
        CancellationToken ct)
    {
        try
        {
            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: PartialHashChunkSize,
                options: FileOptions.RandomAccess);

            var actualLength = stream.Length;
            if (actualLength != expectedLength || actualLength <= 0)
            {
                return null;
            }

            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            Span<byte> lengthBytes = stackalloc byte[sizeof(long)];
            BinaryPrimitives.WriteInt64LittleEndian(lengthBytes, actualLength);
            hasher.AppendData(lengthBytes);

            if (actualLength <= FullHashThresholdBytes)
            {
                long remaining = actualLength;
                while (remaining > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    var toRead = (int)Math.Min(buffer.Length, remaining);
                    var read = stream.Read(buffer, 0, toRead);
                    if (read <= 0)
                    {
                        // The file shrank mid-read: a hash of the truncated content would be
                        // silently wrong, so abandon this file instead.
                        return null;
                    }

                    hasher.AppendData(buffer, 0, read);
                    remaining -= read;
                }
            }
            else
            {
                // First 64 KB
                if (!ReadChunkIntoHash(stream, 0, PartialHashChunkSize, buffer, hasher, ct))
                {
                    return null;
                }

                // Middle 64 KB
                var middleOffset = (actualLength - PartialHashChunkSize) / 2;
                if (!ReadChunkIntoHash(stream, middleOffset, PartialHashChunkSize, buffer, hasher, ct))
                {
                    return null;
                }

                // Last 64 KB
                var lastOffset = actualLength - PartialHashChunkSize;
                if (!ReadChunkIntoHash(stream, lastOffset, PartialHashChunkSize, buffer, hasher, ct))
                {
                    return null;
                }
            }

            var hash = hasher.GetHashAndReset();
            return Convert.ToHexString(hash);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Splits a sampled-hash collision group into subgroups proven byte-identical by a
    /// full-file SHA-256. Files at or below <see cref="FullHashThresholdBytes"/> were already
    /// hashed in full by the prefilter, so their group is returned unchanged. Files whose
    /// full hash cannot be computed (shrunk, unreadable) are dropped rather than guessed.
    /// </summary>
    private static IEnumerable<List<string>> ConfirmExactMatches(
        List<string> sampledGroup,
        long fileLength,
        byte[] buffer,
        CancellationToken ct)
    {
        if (fileLength <= FullHashThresholdBytes)
        {
            yield return sampledGroup;
            yield break;
        }

        var byFullHash = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var path in sampledGroup)
        {
            ct.ThrowIfCancellationRequested();

            var fullHash = TryComputeFullSha256(path, fileLength, buffer, ct);
            if (fullHash is null)
            {
                continue;
            }

            if (!byFullHash.TryGetValue(fullHash, out var matchingPaths))
            {
                matchingPaths = new List<string>();
                byFullHash[fullHash] = matchingPaths;
            }

            matchingPaths.Add(path);
        }

        foreach (var confirmed in byFullHash.Values)
        {
            if (confirmed.Count >= 2)
            {
                yield return confirmed;
            }
        }
    }

    private static string? TryComputeFullSha256(
        string filePath,
        long expectedLength,
        byte[] buffer,
        CancellationToken ct)
    {
        try
        {
            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: PartialHashChunkSize,
                options: FileOptions.SequentialScan);

            if (stream.Length != expectedLength || expectedLength <= 0)
            {
                return null;
            }

            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            Span<byte> lengthBytes = stackalloc byte[sizeof(long)];
            BinaryPrimitives.WriteInt64LittleEndian(lengthBytes, expectedLength);
            hasher.AppendData(lengthBytes);

            long remaining = expectedLength;
            while (remaining > 0)
            {
                ct.ThrowIfCancellationRequested();
                var toRead = (int)Math.Min(buffer.Length, remaining);
                var read = stream.Read(buffer, 0, toRead);
                if (read <= 0)
                {
                    // Shrank mid-read: abandon rather than hash truncated content.
                    return null;
                }

                hasher.AppendData(buffer, 0, read);
                remaining -= read;
            }

            // Grew mid-read: the hashed prefix is not the whole file anymore.
            if (stream.Length != expectedLength)
            {
                return null;
            }

            return Convert.ToHexString(hasher.GetHashAndReset());
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    /// <returns>False when the file shrank mid-read, so the caller abandons the hash.</returns>
    private static bool ReadChunkIntoHash(
        FileStream stream,
        long offset,
        int count,
        byte[] buffer,
        IncrementalHash hasher,
        CancellationToken ct)
    {
        stream.Seek(offset, SeekOrigin.Begin);
        var remaining = count;
        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();
            var toRead = Math.Min(buffer.Length, remaining);
            var read = stream.Read(buffer, 0, toRead);
            if (read <= 0)
            {
                return false;
            }

            hasher.AppendData(buffer, 0, read);
            remaining -= read;
        }

        return true;
    }

    private static MediaFileStorageRow? TryLookupRegistered(
        IReadOnlyDictionary<string, MediaFileStorageRow>? registeredByPath,
        string canonicalPath)
    {
        if (registeredByPath is null || registeredByPath.Count == 0)
        {
            return null;
        }

        if (registeredByPath.TryGetValue(canonicalPath, out var direct))
        {
            return direct;
        }

        var upperKey = canonicalPath.ToUpperInvariant();
        if (registeredByPath.TryGetValue(upperKey, out var byUpper))
        {
            return byUpper;
        }

        return null;
    }

    private static DuplicateGroup CreateLibraryDuplicateGroup(
        DuplicateGroupKind kind,
        int? primaryItemId,
        string title,
        List<MediaFileStorageRow> rows)
    {
        var ordered = OrderLibraryCandidates(rows);
        var candidates = new DuplicateFileCandidate[ordered.Count];
        long totalBytes = 0;
        long reclaimableBytes = 0;

        for (var i = 0; i < ordered.Count; i++)
        {
            var r = ordered[i];
            var isKeep = i == 0;
            var size = Math.Max(0L, r.FileSizeBytes);
            totalBytes += size;
            if (!isKeep)
            {
                reclaimableBytes += size;
            }

            candidates[i] = new DuplicateFileCandidate(
                MediaFileId: r.MediaFileId,
                FilePath: r.FilePath,
                FileSizeBytes: r.FileSizeBytes,
                Resolution: r.Resolution,
                Codec: r.Codec,
                Source: r.Source,
                IsRecommendedToKeep: isKeep,
                IsPresent: r.IsPresent);
        }

        return new DuplicateGroup(
            Kind: kind,
            PrimaryItemId: primaryItemId,
            Title: title,
            TotalBytes: totalBytes,
            ReclaimableBytes: reclaimableBytes,
            Files: candidates);
    }

    private static List<MediaFileStorageRow> OrderLibraryCandidates(IEnumerable<MediaFileStorageRow> rows)
    {
        return rows
            .OrderByDescending(r => r.IsPresent)
            .ThenByDescending(r => GetResolutionTier(r.Resolution))
            .ThenByDescending(r => r.FileSizeBytes)
            .ThenBy(r => r.FilePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<MediaFileStorageRow> DeduplicateRows(IReadOnlyList<MediaFileStorageRow> rows)
    {
        // Audit 2026-12-29 B: dedupe by physical path as well as by id. The same file can
        // reach here under two ids via aliased paths (\\?\ / \\?\UNC\ prefix vs plain);
        // counting it twice makes FindLibraryDuplicates recommend recycling the only
        // copy and double-counts it in storage totals. A present row wins over a missing
        // alias so duplicate detection still sees the file that is actually on disk.
        // Deferred: mapped-drive (Z:\...) vs its UNC target cannot be collapsed
        // lexically — that needs volume resolution, so those aliases still count twice.
        var indexById = new Dictionary<int, int>();
        var indexByPath = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var result = new List<MediaFileStorageRow>(rows.Count);
        foreach (var row in rows)
        {
            var pathKey = NormalizePathForDedup(row.FilePath);
            int? existingIndex = null;
            if (indexById.TryGetValue(row.MediaFileId, out var byId))
            {
                existingIndex = byId;
            }
            else if (pathKey.Length > 0 && indexByPath.TryGetValue(pathKey, out var byPath))
            {
                existingIndex = byPath;
            }

            if (existingIndex is int index)
            {
                if (row.IsPresent && !result[index].IsPresent)
                {
                    result[index] = row;
                }

                continue;
            }

            indexById[row.MediaFileId] = result.Count;
            if (pathKey.Length > 0)
            {
                indexByPath[pathKey] = result.Count;
            }

            result.Add(row);
        }

        return result;
    }

    private static int GetResolutionTier(string? resolution)
    {
        if (string.IsNullOrWhiteSpace(resolution))
        {
            return 0;
        }

        var normalized = resolution.Trim();
        if (normalized.Contains("2160", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("4K", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("UHD", StringComparison.OrdinalIgnoreCase))
        {
            return 4;
        }

        if (normalized.Contains("1080", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("FHD", StringComparison.OrdinalIgnoreCase))
        {
            return 3;
        }

        if (normalized.Contains("720", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("HD", StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        if (normalized.Contains("480", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("576", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("540", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("360", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("SD", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        return 0;
    }

    private static string ClassifyResolutionBucket(string? resolution)
    {
        return GetResolutionTier(resolution) switch
        {
            4 => "4K",
            3 => "1080p",
            2 => "720p",
            1 => "SD",
            _ => "Other"
        };
    }

    private static string ExtractDriveRoot(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return "Other";
        }

        var trimmed = filePath.Trim();

        // Strip Windows extended-length prefixes if present.
        if (trimmed.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = @"\\" + trimmed[@"\\?\UNC\".Length..];
        }
        else if (trimmed.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            trimmed = trimmed[@"\\?\".Length..];
        }

        // Windows drive letter root (works on both Windows and Linux test hosts).
        if (trimmed.Length >= 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
        {
            return $"{char.ToUpperInvariant(trimmed[0])}:\\";
        }

        // UNC path: \\SERVER\SHARE
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            var rest = trimmed[2..];
            var parts = rest.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                return $@"\\{parts[0].ToUpperInvariant()}\{parts[1].ToUpperInvariant()}";
            }

            return "Other";
        }

        try
        {
            var root = Path.GetPathRoot(trimmed);
            if (!string.IsNullOrWhiteSpace(root))
            {
                return root.ToUpperInvariant();
            }
        }
        catch
        {
            // Fall back to Other.
        }

        return "Other";
    }

    private static string NormalizePathForDedup(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return string.Empty;
        }

        var trimmed = filePath.Trim();

        // Strip Windows extended-length prefixes so \\?\D:\... dedupes
        // against D:\... and \\?\UNC\server\share against
        // \\server\share (GetFullPath preserves the prefix, so without
        // this the aliases never collapse).
        if (trimmed.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = @"\\" + trimmed[@"\\?\UNC\".Length..];
        }
        else if (trimmed.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            trimmed = trimmed[@"\\?\".Length..];
        }

        try
        {
            if (Path.IsPathFullyQualified(trimmed))
            {
                return Path.GetFullPath(trimmed).ToUpperInvariant();
            }
        }
        catch
        {
            // Fall through to case-normalized raw path.
        }

        return trimmed.ToUpperInvariant();
    }
}
