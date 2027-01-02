using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TBDMovies.Application.Diagnostics;
using TBDMovies.Domain.Core.Safety;
using TBDMovies.Domain.Media;

namespace TBDMovies.Application.Services;

/// <summary>Represents a planned or executed companion subtitle move paired with a video move/rename.</summary>
public sealed record SidecarSubtitleMove(string SourcePath, string DestinationPath);

/// <summary>
/// Discovers, validates, and safely moves companion sidecar subtitle files alongside a video file
/// during Move/Rename and Undo operations without touching unrelated files or reparse points.
/// </summary>
public static class SidecarSubtitlePlanner
{
    public static readonly IReadOnlySet<string> SupportedExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".srt", ".ass", ".ssa", ".vtt", ".sub", ".idx"
        };

    /// <summary>
    /// Discovers matching companion sidecar subtitles next to <paramref name="sourceVideoPath"/>
    /// and computes their destination paths next to <paramref name="destinationVideoPath"/>.
    /// </summary>
    public static IReadOnlyList<SidecarSubtitleMove> PlanSidecarMoves(
        string sourceVideoPath,
        string destinationVideoPath,
        IReadOnlyList<string>? approvedRoots = null)
    {
        if (string.IsNullOrWhiteSpace(sourceVideoPath) ||
            string.IsNullOrWhiteSpace(destinationVideoPath) ||
            !Path.IsPathFullyQualified(sourceVideoPath) ||
            !Path.IsPathFullyQualified(destinationVideoPath) ||
            PathSafetyGuards.HasAlternateDataStream(sourceVideoPath) ||
            PathSafetyGuards.HasAlternateDataStream(destinationVideoPath))
        {
            return Array.Empty<SidecarSubtitleMove>();
        }

        string sourceFull;
        string destinationFull;
        try
        {
            sourceFull = Path.GetFullPath(sourceVideoPath);
            destinationFull = Path.GetFullPath(destinationVideoPath);
        }
        catch
        {
            return Array.Empty<SidecarSubtitleMove>();
        }

        var sourceDir = Path.GetDirectoryName(sourceFull);
        var destinationDir = Path.GetDirectoryName(destinationFull);
        if (string.IsNullOrEmpty(sourceDir) ||
            string.IsNullOrEmpty(destinationDir) ||
            !Directory.Exists(sourceDir) ||
            HasReparseComponent(sourceDir) ||
            HasReparseComponent(destinationDir))
        {
            return Array.Empty<SidecarSubtitleMove>();
        }

        var sourceStem = Path.GetFileNameWithoutExtension(sourceFull);
        var destinationStem = Path.GetFileNameWithoutExtension(destinationFull);
        if (string.IsNullOrEmpty(sourceStem) || string.IsNullOrEmpty(destinationStem))
        {
            return Array.Empty<SidecarSubtitleMove>();
        }

        var dottedPrefix = sourceStem + ".";
        var normalizedRoots = NormalizeRoots(approvedRoots);
        if (approvedRoots is not null && normalizedRoots.Length == 0)
        {
            return Array.Empty<SidecarSubtitleMove>();
        }
        var planned = new List<SidecarSubtitleMove>();

        IEnumerable<string> entries;
        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = false,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };
            entries = Directory.EnumerateFiles(sourceDir, "*", options).ToArray();
        }
        catch
        {
            return Array.Empty<SidecarSubtitleMove>();
        }

        // D9: stems of OTHER video files in the folder. A dotted sidecar such as
        // "Movie.en.srt" belongs to "Movie.en.mkv" when that video exists, not to "Movie.mkv".
        var otherVideoStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entryPath in entries)
        {
            try
            {
                if (MediaFormatPolicy.SupportedVideoExtensions.Contains(Path.GetExtension(entryPath)) &&
                    !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(entryPath), sourceFull))
                {
                    otherVideoStems.Add(Path.GetFileNameWithoutExtension(entryPath));
                }
            }
            catch
            {
                // Ignore unparseable entries; the main loop skips them too.
            }
        }

        foreach (var candidatePath in entries)
        {
            if (PathSafetyGuards.HasAlternateDataStream(candidatePath) ||
                PathSafetyGuards.IsReparsePoint(candidatePath))
            {
                continue;
            }

            string candidateFull;
            try
            {
                candidateFull = Path.GetFullPath(candidatePath);
            }
            catch
            {
                continue;
            }

            if (StringComparer.OrdinalIgnoreCase.Equals(candidateFull, sourceFull))
            {
                continue;
            }

            var ext = Path.GetExtension(candidateFull);
            if (!SupportedExtensions.Contains(ext))
            {
                continue;
            }

            var fileName = Path.GetFileName(candidateFull);
            var fileStem = Path.GetFileNameWithoutExtension(candidateFull);

            string suffix;
            if (fileStem.Equals(sourceStem, StringComparison.OrdinalIgnoreCase))
            {
                suffix = ext;
            }
            else if (fileStem.StartsWith(dottedPrefix, StringComparison.OrdinalIgnoreCase))
            {
                if (BelongsToAnotherVideo(fileStem, sourceStem, otherVideoStems))
                {
                    continue;
                }

                suffix = fileName[sourceStem.Length..];
            }
            else
            {
                continue;
            }

            var destinationPath = Path.GetFullPath(Path.Combine(destinationDir, destinationStem + suffix));
            if (StringComparer.OrdinalIgnoreCase.Equals(candidateFull, destinationPath) ||
                PathSafetyGuards.HasAlternateDataStream(destinationPath))
            {
                continue;
            }

            if (normalizedRoots.Length > 0 &&
                (!IsWithinApprovedRoots(candidateFull, normalizedRoots) ||
                 !IsWithinApprovedRoots(destinationPath, normalizedRoots)))
            {
                continue;
            }

            if (DestinationExistsOrCollides(candidateFull, destinationPath))
            {
                continue;
            }

            planned.Add(new SidecarSubtitleMove(candidateFull, destinationPath));
        }

        return planned
            .OrderBy(static move => move.SourcePath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool BelongsToAnotherVideo(
        string sidecarStem,
        string sourceStem,
        HashSet<string> otherVideoStems)
    {
        // Any dotted prefix longer than the source stem that is itself another
        // video's stem owns this sidecar (e.g. Movie.en.forced.srt -> Movie.en.mkv).
        var prefix = sidecarStem;
        while (prefix.Length > sourceStem.Length)
        {
            if (otherVideoStems.Contains(prefix))
            {
                return true;
            }

            var lastDot = prefix.LastIndexOf('.');
            if (lastDot <= sourceStem.Length)
            {
                break;
            }

            prefix = prefix[..lastDot];
        }

        return false;
    }

    /// <summary>
    /// Computes safe reverse moves for previously moved companion subtitles during Undo.
    /// Fails closed when approved roots are empty or a target path is outside approved roots,
    /// traverses a reparse point, or already exists on disk.
    /// </summary>
    public static IReadOnlyList<SidecarSubtitleMove> PlanUndoMoves(
        IReadOnlyList<SidecarSubtitleMove> recordedMoves,
        IReadOnlyList<string> approvedRoots)
    {
        if (recordedMoves is null || recordedMoves.Count == 0)
        {
            return Array.Empty<SidecarSubtitleMove>();
        }

        var normalizedRoots = NormalizeRoots(approvedRoots);
        if (normalizedRoots.Length == 0)
        {
            return Array.Empty<SidecarSubtitleMove>();
        }

        var reverseMoves = new List<SidecarSubtitleMove>(recordedMoves.Count);
        foreach (var move in recordedMoves)
        {
            if (string.IsNullOrWhiteSpace(move.SourcePath) ||
                string.IsNullOrWhiteSpace(move.DestinationPath) ||
                !Path.IsPathFullyQualified(move.SourcePath) ||
                !Path.IsPathFullyQualified(move.DestinationPath) ||
                PathSafetyGuards.HasAlternateDataStream(move.SourcePath) ||
                PathSafetyGuards.HasAlternateDataStream(move.DestinationPath))
            {
                continue;
            }

            string currentPath;
            string originalPath;
            try
            {
                currentPath = Path.GetFullPath(move.DestinationPath);
                originalPath = Path.GetFullPath(move.SourcePath);
            }
            catch
            {
                continue;
            }

            if (StringComparer.OrdinalIgnoreCase.Equals(currentPath, originalPath))
            {
                continue;
            }

            if (!IsWithinApprovedRoots(currentPath, normalizedRoots) ||
                !IsWithinApprovedRoots(originalPath, normalizedRoots))
            {
                continue;
            }

            if (!File.Exists(currentPath) ||
                PathSafetyGuards.IsReparsePoint(currentPath) ||
                HasReparseComponent(currentPath))
            {
                continue;
            }

            var originalDir = Path.GetDirectoryName(originalPath);
            if (string.IsNullOrEmpty(originalDir) ||
                HasReparseComponent(originalDir))
            {
                continue;
            }

            if (DestinationExistsOrCollides(currentPath, originalPath))
            {
                continue;
            }

            reverseMoves.Add(new SidecarSubtitleMove(currentPath, originalPath));
        }

        return reverseMoves.ToArray();
    }

    /// <summary>
    /// Best-effort execution of planned companion subtitle moves after the video operation has committed.
    /// Never overwrites an existing destination file and never throws if an individual sidecar fails.
    /// </summary>
    public static IReadOnlyList<SidecarSubtitleMove> ExecuteSidecarMoves(
        IReadOnlyList<SidecarSubtitleMove> plannedMoves,
        IReadOnlyList<string> approvedRoots)
    {
        if (plannedMoves is null || plannedMoves.Count == 0)
        {
            return Array.Empty<SidecarSubtitleMove>();
        }

        var normalizedRoots = NormalizeRoots(approvedRoots);
        if (normalizedRoots.Length == 0)
        {
            return Array.Empty<SidecarSubtitleMove>();
        }

        var moved = new List<SidecarSubtitleMove>(plannedMoves.Count);
        foreach (var move in plannedMoves)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(move.SourcePath) ||
                    string.IsNullOrWhiteSpace(move.DestinationPath) ||
                    !Path.IsPathFullyQualified(move.SourcePath) ||
                    !Path.IsPathFullyQualified(move.DestinationPath) ||
                    PathSafetyGuards.HasAlternateDataStream(move.SourcePath) ||
                    PathSafetyGuards.HasAlternateDataStream(move.DestinationPath))
                {
                    continue;
                }

                var sourceFull = Path.GetFullPath(move.SourcePath);
                var destinationFull = Path.GetFullPath(move.DestinationPath);
                if (StringComparer.OrdinalIgnoreCase.Equals(sourceFull, destinationFull))
                {
                    continue;
                }

                if (!IsWithinApprovedRoots(sourceFull, normalizedRoots) ||
                    !IsWithinApprovedRoots(destinationFull, normalizedRoots))
                {
                    continue;
                }

                if (!File.Exists(sourceFull) ||
                    PathSafetyGuards.IsReparsePoint(sourceFull) ||
                    HasReparseComponent(sourceFull))
                {
                    continue;
                }

                var destinationDir = Path.GetDirectoryName(destinationFull);
                if (string.IsNullOrEmpty(destinationDir) ||
                    !Directory.Exists(destinationDir) ||
                    HasReparseComponent(destinationDir))
                {
                    continue;
                }

                if (DestinationExistsOrCollides(sourceFull, destinationFull))
                {
                    continue;
                }

                if (MoveSidecarVerified(sourceFull, destinationFull))
                {
                    moved.Add(new SidecarSubtitleMove(sourceFull, destinationFull));
                }
            }
            catch
            {
                // Never fail the already-committed video move or block remaining sidecars.
            }
        }

        return moved.ToArray();
    }

    /// <summary>
    /// D4: moves a sidecar without ever leaving a truncated file at the destination.
    /// Copies to a uniquely named temp file in the destination directory, verifies
    /// length + SHA-256 against the source bytes actually read, atomically renames
    /// temp -&gt; destination (overwrite: false), then deletes the source. Cleanup only
    /// ever removes the temp file this call created (FileMode.CreateNew); a
    /// pre-existing destination/user file is never deleted or overwritten.
    /// Returns false (source left intact) on any failure before the rename commits.
    /// </summary>
    private static bool MoveSidecarVerified(string sourceFull, string destinationFull)
    {
        var destinationDir = Path.GetDirectoryName(destinationFull);
        if (string.IsNullOrEmpty(destinationDir))
        {
            return false;
        }

        // Rename fast path (deferred decision, implemented): same volume root
        // + the caller's reparse checks already passed (junctions/mount points
        // are reparse points, excluded in ExecuteSidecarMoves) means a plain
        // rename is atomic and preserves ACL/creation-time/ADS/hardlinks,
        // where copy+hash+delete loses them, doubles space, and can fail on a
        // full volume. Destination collision was already checked by the
        // caller and File.Move is overwrite:false, so a race can only fail.
        if (SameVolumeRoot(sourceFull, destinationFull))
        {
            try
            {
                File.Move(sourceFull, destinationFull, overwrite: false);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Fall through to the verified copy only when it can still be
                // safe: destination still absent and source still present
                // (e.g. source open in a player without delete sharing).
                // If the destination appeared, never touch either file.
                if (DestinationExistsOrCollides(sourceFull, destinationFull) ||
                    !File.Exists(sourceFull))
                {
                    return false;
                }
            }
        }

        var tempPath = Path.Combine(
            destinationDir,
            // Short fixed-shape name: embedding the destination name could exceed
            // filename limits for long subtitle names.
            ".tbdmovies-partial-" + Guid.NewGuid().ToString("N") + ".tmp");
        var tempCreated = false;
        try
        {
            var sourceInfoBefore = new FileInfo(sourceFull);
            var sourceLength = sourceInfoBefore.Length;
            var sourceWriteUtc = sourceInfoBefore.LastWriteTimeUtc;

            byte[] sourceHash;
            using (var sourceStream = new FileStream(
                       sourceFull, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var tempStream = new FileStream(
                       tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                tempCreated = true;
                using var sha = SHA256.Create();
                var buffer = new byte[81920];
                int read;
                while ((read = sourceStream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    sha.TransformBlock(buffer, 0, read, null, 0);
                    tempStream.Write(buffer, 0, read);
                }

                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                sourceHash = sha.Hash!;
                tempStream.Flush(flushToDisk: true);
            }

            var tempInfo = new FileInfo(tempPath);
            if (tempInfo.Length != sourceLength)
            {
                return false;
            }

            byte[] tempHash;
            using (var tempRead = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                tempHash = SHA256.HashData(tempRead);
            }

            if (!CryptographicOperations.FixedTimeEquals(sourceHash, tempHash))
            {
                return false;
            }

            // Source must not have changed under us while copying.
            var sourceInfoAfter = new FileInfo(sourceFull);
            if (!sourceInfoAfter.Exists ||
                sourceInfoAfter.Length != sourceLength ||
                sourceInfoAfter.LastWriteTimeUtc != sourceWriteUtc)
            {
                return false;
            }

            try
            {
                File.SetLastWriteTimeUtc(tempPath, sourceWriteUtc);
            }
            catch
            {
                // Timestamp preservation is best-effort only.
            }

            // Final collision recheck; rename itself is overwrite:false, so a race
            // can only fail this move, never clobber the other file.
            if (DestinationExistsOrCollides(sourceFull, destinationFull))
            {
                return false;
            }

            File.Move(tempPath, destinationFull, overwrite: false);
            tempCreated = false; // Renamed: destination is the verified copy, never clean it up.

            try
            {
                // Re-stat before deleting by path: if a different file was
                // swapped in at the source path after the copy, it is not
                // ours to delete. Leave it; destination holds the copy.
                var sourceBeforeDelete = new FileInfo(sourceFull);
                if (sourceBeforeDelete.Exists &&
                    sourceBeforeDelete.Length == sourceLength &&
                    sourceBeforeDelete.LastWriteTimeUtc == sourceWriteUtc)
                {
                    File.Delete(sourceFull);
                }
            }
            catch
            {
                // Destination already holds the verified copy. A leftover source is
                // safe (undo planning skips occupied originals); still report moved
                // so the ledger records where the subtitle now lives.
            }

            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (tempCreated)
            {
                try { File.Delete(tempPath); } catch { /* best effort; unique name, ours only */ }
            }
        }
    }

    // Same volume root lexically (drive letter or UNC share), ignoring the
    // \\?\ extended-length prefix. False negatives (subst spellings, mapped
    // drive vs UNC for the same share) safely take the copy path.
    private static bool SameVolumeRoot(string sourceFull, string destinationFull)
    {
        var sourceRoot = VolumeRoot(sourceFull);
        var destinationRoot = VolumeRoot(destinationFull);
        return sourceRoot.Length > 0 &&
               StringComparer.OrdinalIgnoreCase.Equals(sourceRoot, destinationRoot);
    }

    private static string VolumeRoot(string fullPath)
    {
        var path = fullPath;
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            path = @"\\" + path[8..];
        else if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            path = path[4..];
        return Path.GetPathRoot(path) ?? string.Empty;
    }

    private static string[] NormalizeRoots(IReadOnlyList<string>? approvedRoots)
    {
        if (approvedRoots is null || approvedRoots.Count == 0)
        {
            return Array.Empty<string>();
        }

        var list = new List<string>(approvedRoots.Count);
        foreach (var root in approvedRoots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            {
                continue;
            }

            try
            {
                var full = Path.GetFullPath(root);
                if (!HasReparseComponent(full))
                {
                    list.Add(full);
                }
            }
            catch
            {
                // Ignore malformed root entries.
            }
        }

        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static bool IsWithinApprovedRoots(string candidateFullPath, string[] normalizedRoots)
    {
        foreach (var root in normalizedRoots)
        {
            var relative = Path.GetRelativePath(root, candidateFullPath);
            if (relative == "." ||
                (!relative.Equals("..", StringComparison.Ordinal) &&
                 !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                 !relative.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal) &&
                 !Path.IsPathRooted(relative)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasReparseComponent(string fullPath)
    {
        try
        {
            var root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrEmpty(root))
            {
                return true;
            }

            var current = root;
            var remainder = fullPath[root.Length..];
            var segments = remainder.Split(
                new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                StringSplitOptions.RemoveEmptyEntries);

            foreach (var segment in segments)
            {
                current = Path.Combine(current, segment);
                if (!File.Exists(current) && !Directory.Exists(current))
                {
                    break;
                }

                if (PathSafetyGuards.IsReparsePoint(current))
                {
                    return true;
                }
            }

            return false;
        }
        catch
        {
            return true;
        }
    }

    private static bool DestinationExistsOrCollides(string sourceFullPath, string destinationFullPath)
    {
        if (File.Exists(destinationFullPath) || Directory.Exists(destinationFullPath))
        {
            return true;
        }

        var destinationDir = Path.GetDirectoryName(destinationFullPath);
        if (string.IsNullOrEmpty(destinationDir) || !Directory.Exists(destinationDir))
        {
            return false;
        }

        var desiredName = Path.GetFileName(destinationFullPath);
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(destinationDir))
            {
                if (StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(entry), sourceFullPath))
                {
                    continue;
                }

                if (StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileName(entry), desiredName))
                {
                    return true;
                }
            }
        }
        catch
        {
            return true;
        }

        return false;
    }
}

/// <summary>
/// Persists actually-moved companion subtitle pairs per committed file operation ID in a bounded
/// JSON ledger alongside app data so Undo can restore them without any DB schema change.
/// </summary>
internal static class SidecarOperationLedger
{
    private const string LedgerFileName = "sidecar-subtitle-ledger.json";
    private const int MaxRecordedOperations = 500;

    private static readonly ConcurrentDictionary<string, object> PathLocks =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static void RecordMoves(
        string? explicitDirectory,
        string operationId,
        IReadOnlyList<SidecarSubtitleMove> movedSubtitles)
    {
        if (string.IsNullOrWhiteSpace(operationId) || movedSubtitles is null || movedSubtitles.Count == 0)
        {
            return;
        }

        var ledgerPath = ResolveLedgerPath(explicitDirectory);
        if (string.IsNullOrEmpty(ledgerPath))
        {
            return;
        }

        var gate = PathLocks.GetOrAdd(ledgerPath, static _ => new object());
        lock (gate)
        {
            try
            {
                var directory = Path.GetDirectoryName(ledgerPath);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                var document = ReadDocumentUnsafe(ledgerPath, out var ledgerCorrupt);
                if (ledgerCorrupt)
                {
                    // D3: never silently overwrite a corrupt ledger and destroy every
                    // prior undo record. Preserve it aside first; if that fails this
                    // throws and RecordMoves aborts without touching the file.
                    PreserveCorruptLedgerUnsafe(ledgerPath);
                }

                document.Operations[operationId] = new LedgerEntry
                {
                    RecordedAtUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                    Moves = movedSubtitles
                        .Select(static m => new LedgerMove { SourcePath = m.SourcePath, DestinationPath = m.DestinationPath })
                        .ToList()
                };

                PruneDocumentUnsafe(document);
                WriteDocumentAtomicallyUnsafe(ledgerPath, document);
            }
            catch
            {
                // Best-effort ledger persistence; never fail an already-committed video move.
            }
        }
    }

    public static IReadOnlyList<SidecarSubtitleMove> GetMoves(string? explicitDirectory, string operationId)
    {
        if (string.IsNullOrWhiteSpace(operationId))
        {
            return Array.Empty<SidecarSubtitleMove>();
        }

        var ledgerPath = ResolveLedgerPath(explicitDirectory);
        if (string.IsNullOrEmpty(ledgerPath))
        {
            return Array.Empty<SidecarSubtitleMove>();
        }

        var gate = PathLocks.GetOrAdd(ledgerPath, static _ => new object());
        lock (gate)
        {
            try
            {
                var document = ReadDocumentUnsafe(ledgerPath, out _);
                if (!document.Operations.TryGetValue(operationId, out var entry) ||
                    entry.Moves is null ||
                    entry.Moves.Count == 0)
                {
                    return Array.Empty<SidecarSubtitleMove>();
                }

                return entry.Moves
                    .Where(static m => !string.IsNullOrWhiteSpace(m.SourcePath) && !string.IsNullOrWhiteSpace(m.DestinationPath))
                    .Select(static m => new SidecarSubtitleMove(m.SourcePath!, m.DestinationPath!))
                    .ToArray();
            }
            catch
            {
                return Array.Empty<SidecarSubtitleMove>();
            }
        }
    }

    private static string? ResolveLedgerPath(string? explicitDirectory)
    {
        var baseDir = SecurityDiagnostics.ResolveDataFolder(explicitDirectory);
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            return null;
        }

        return Path.Combine(baseDir, LedgerFileName);
    }

    /// <summary>
    /// Reads the ledger. <paramref name="isCorrupt"/> is true when the file exists but
    /// cannot be parsed (caller must preserve it before any overwrite). I/O errors and
    /// a reparse-point ledger throw instead of masquerading as an empty document, so
    /// RecordMoves fails closed rather than overwriting unknown content.
    /// </summary>
    private static LedgerDocument ReadDocumentUnsafe(string ledgerPath, out bool isCorrupt)
    {
        isCorrupt = false;
        if (!File.Exists(ledgerPath))
        {
            return new LedgerDocument();
        }

        if (PathSafetyGuards.IsReparsePoint(ledgerPath))
        {
            throw new IOException("Sidecar ledger is a reparse point; refusing to use it.");
        }

        var json = File.ReadAllText(ledgerPath, Encoding.UTF8);
        if (string.IsNullOrWhiteSpace(json))
        {
            isCorrupt = true;
            return new LedgerDocument();
        }

        LedgerDocument? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<LedgerDocument>(json, JsonOptions);
        }
        catch (JsonException)
        {
            isCorrupt = true;
            return new LedgerDocument();
        }

        if (parsed is null)
        {
            isCorrupt = true;
            return new LedgerDocument();
        }

        parsed.Operations ??= new Dictionary<string, LedgerEntry>(StringComparer.Ordinal);
        foreach (var key in parsed.Operations.Keys.ToArray())
        {
            var entry = parsed.Operations[key] ?? new LedgerEntry();
            entry.Moves ??= new List<LedgerMove>();
            parsed.Operations[key] = entry;
        }

        return parsed;
    }

    private static void PreserveCorruptLedgerUnsafe(string ledgerPath)
    {
        var directory = Path.GetDirectoryName(ledgerPath) ?? string.Empty;
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
        var preservedPath = Path.Combine(
            directory,
            $"sidecar-subtitle-ledger.corrupt-{stamp}-{Guid.NewGuid():N}.json");
        // overwrite:false + unique name: never clobbers an earlier preserved copy.
        File.Move(ledgerPath, preservedPath, overwrite: false);
    }

    private static void PruneDocumentUnsafe(LedgerDocument document)
    {
        if (document.Operations.Count <= MaxRecordedOperations)
        {
            return;
        }

        var toRemove = document.Operations
            .OrderBy(static pair => ParseUtcOrMin(pair.Value.RecordedAtUtc))
            .Take(document.Operations.Count - MaxRecordedOperations)
            .Select(static pair => pair.Key)
            .ToArray();

        foreach (var key in toRemove)
        {
            document.Operations.Remove(key);
        }
    }

    private static DateTimeOffset ParseUtcOrMin(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value) &&
            DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            return parsed;
        }

        return DateTimeOffset.MinValue;
    }

    private static void WriteDocumentAtomicallyUnsafe(string ledgerPath, LedgerDocument document)
    {
        var json = JsonSerializer.Serialize(document, JsonOptions);
        var tempPath = ledgerPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, ledgerPath, overwrite: true);
        }
        catch
        {
            try { File.Delete(tempPath); } catch { /* best effort */ }
            throw;
        }
    }

    private sealed class LedgerDocument
    {
        public int Version { get; set; } = 1;
        public Dictionary<string, LedgerEntry> Operations { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class LedgerEntry
    {
        public string? RecordedAtUtc { get; set; }
        public List<LedgerMove> Moves { get; set; } = new();
    }

    private sealed class LedgerMove
    {
        public string? SourcePath { get; set; }
        public string? DestinationPath { get; set; }
    }
}
