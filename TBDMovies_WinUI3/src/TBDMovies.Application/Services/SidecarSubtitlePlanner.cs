using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TBDMovies.Application.Diagnostics;
using TBDMovies.Domain.Core.Safety;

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
            entries = Directory.EnumerateFiles(sourceDir, "*", options);
        }
        catch
        {
            return Array.Empty<SidecarSubtitleMove>();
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

                File.Move(sourceFull, destinationFull, overwrite: false);
                moved.Add(new SidecarSubtitleMove(sourceFull, destinationFull));
            }
            catch
            {
                // Never fail the already-committed video move or block remaining sidecars.
            }
        }

        return moved.ToArray();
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

                var document = ReadDocumentUnsafe(ledgerPath);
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
                var document = ReadDocumentUnsafe(ledgerPath);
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

    private static LedgerDocument ReadDocumentUnsafe(string ledgerPath)
    {
        if (!File.Exists(ledgerPath) || PathSafetyGuards.IsReparsePoint(ledgerPath))
        {
            return new LedgerDocument();
        }

        try
        {
            var json = File.ReadAllText(ledgerPath, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<LedgerDocument>(json, JsonOptions);
            if (parsed is null)
            {
                return new LedgerDocument();
            }

            parsed.Operations ??= new Dictionary<string, LedgerEntry>(StringComparer.Ordinal);
            return parsed;
        }
        catch
        {
            return new LedgerDocument();
        }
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
