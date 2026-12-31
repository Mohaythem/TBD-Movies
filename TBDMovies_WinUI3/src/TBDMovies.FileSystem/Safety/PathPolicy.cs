using TBDMovies.Domain.Core.Operations;
using TBDMovies.Domain.Core.Safety;

namespace TBDMovies.FileSystem.Safety;

public sealed record ValidatedPathPlan(string Source, string Destination, SourceIdentity Identity);

public sealed class PathPolicy
{
    private readonly string[] _approvedRoots;

    public PathPolicy(IEnumerable<string> approvedRoots)
    {
        ArgumentNullException.ThrowIfNull(approvedRoots);
        // H2: do NOT probe every root here. One dead NAS folder (or a root that has
        // become a junction) must not break undo/recovery of unrelated local files,
        // and Directory.Exists on a dead share can block for the SMB timeout.
        // Roots are only probed in AssertApproved, and only the ones that actually
        // contain the candidate path. A root that cannot even be canonicalized is
        // dropped (fail-safe: it approves nothing) instead of poisoning the list.
        var roots = new List<string>();
        foreach (var root in approvedRoots)
        {
            try
            {
                roots.Add(Canonical(root));
            }
            catch (FileSafetyException)
            {
                // Invalid/unsafe root spelling: approves nothing, skip it.
            }
        }

        _approvedRoots = roots.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (_approvedRoots.Length == 0) throw new ArgumentException("At least one approved root is required.");
    }

    public IReadOnlyList<string> ApprovedRoots => _approvedRoots;

    public ValidatedPathPlan ValidatePlan(string source, string destination, OperationType operationType)
    {
        if (!Enum.IsDefined(operationType)) throw new ArgumentOutOfRangeException(nameof(operationType));
        var sourcePath = Canonical(source);
        var destinationPath = Canonical(destination);
        AssertNoReparseComponents(sourcePath);
        AssertNoReparseComponents(Path.GetDirectoryName(destinationPath)!);
        AssertApproved(sourcePath);
        AssertApproved(destinationPath);
        AssertNotProtectedDatabaseFile(sourcePath);
        AssertNotProtectedDatabaseFile(destinationPath);

        if (!File.Exists(sourcePath)) throw new SourceMissingException($"Source is unavailable: {sourcePath}");
        var destinationParent = Path.GetDirectoryName(destinationPath)!;
        if (!Directory.Exists(destinationParent))
            throw new UnsafePathException($"Destination parent is unavailable: {destinationParent}");

        if (operationType == OperationType.Rename &&
            !StringComparer.OrdinalIgnoreCase.Equals(Path.GetDirectoryName(sourcePath), destinationParent))
            throw new InvalidRenameException("Rename operations must stay in the same directory.");

        if (StringComparer.OrdinalIgnoreCase.Equals(sourcePath, destinationPath))
            throw new SameFileException("Source and destination are the same Windows path.");

        var desiredName = Path.GetFileName(destinationPath);
        foreach (var entry in Directory.EnumerateFileSystemEntries(destinationParent))
        {
            var existingName = Path.GetFileName(entry);
            if (!StringComparer.OrdinalIgnoreCase.Equals(existingName, desiredName)) continue;
            if (!StringComparer.Ordinal.Equals(existingName, desiredName))
                throw new CaseInsensitiveCollisionException($"Case-insensitive destination collision: {existingName}");
            if (File.Exists(entry) && WindowsNative.Identity(entry) == WindowsNative.Identity(sourcePath))
                throw new SameFileException("Source and destination identify the same file.");
            throw new DestinationExistsException($"Destination already exists: {destinationPath}");
        }

        return new ValidatedPathPlan(sourcePath, destinationPath, WindowsNative.Identity(sourcePath));
    }

    public SourceIdentity Revalidate(FileOperationRecord record)
    {
        var validated = ValidatePlan(record.Source, record.Destination, record.OperationType);
        var expected = new SourceIdentity(
            record.SourceSize ?? throw new SourceChangedException("Journal lacks source size."),
            record.SourceMTimeNs ?? throw new SourceChangedException("Journal lacks source timestamp."),
            record.SourceDev ?? throw new SourceChangedException("Journal lacks source volume identity."),
            record.SourceIno ?? throw new SourceChangedException("Journal lacks source file identity."));
        if (validated.Identity != expected) throw new SourceChangedException("Source identity changed after planning.");
        return validated.Identity;
    }

    public string ValidateExistingRecoveryPath(string path)
    {
        var canonical = Canonical(path);
        AssertNoReparseComponents(canonical);
        AssertApproved(canonical);
        AssertNotProtectedDatabaseFile(canonical);
        if (!File.Exists(canonical)) throw new UnsafePathException($"Recovery path is unavailable: {canonical}");
        return canonical;
    }

    private static readonly HashSet<string> ProtectedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "library.db", "library.db-wal", "library.db-shm", "library.db-journal",
        "operations.db", "operations.db-wal", "operations.db-shm", "operations.db-journal"
    };

    private static void AssertNotProtectedDatabaseFile(string path)
    {
        // Win32 strips trailing dots/spaces, so "library.db." is the protected file.
        var fileName = Path.GetFileName(path).TrimEnd('.', ' ');
        if (ProtectedFileNames.Contains(fileName) || IsShortNameDatabaseAlias(fileName))
            throw new UnsafePathException($"Operation cannot target protected database file: {fileName}");
    }

    // 8.3 short-name alias of a protected database (LIBRAR~1.DB, OPERAT~1.DB-WAL):
    // Path.GetFullPath does not expand short names, so the name check above is
    // bypassed by the alias spelling. Any "~<digits>" stem with a .db* suffix is
    // refused — no legitimate media file is named that way. (Final-path-by-handle
    // expansion remains the stronger fix; this closes the lexical bypass.)
    private static bool IsShortNameDatabaseAlias(string fileName)
    {
        var dot = fileName.IndexOf('.');
        if (dot <= 0) return false;
        var extension = fileName[dot..];
        if (!extension.StartsWith(".db", StringComparison.OrdinalIgnoreCase)) return false;
        var stem = fileName[..dot];
        var tilde = stem.IndexOf('~');
        if (tilde <= 0 || tilde == stem.Length - 1) return false;
        for (var i = tilde + 1; i < stem.Length; i++)
        {
            if (!char.IsAsciiDigit(stem[i])) return false;
        }

        return true;
    }

    public static SourceIdentity Identity(string path) => WindowsNative.Identity(Canonical(path));

    internal static void AssertNoReparseComponents(string path)
    {
        var full = Canonical(path);
        var root = Path.GetPathRoot(full)!;
        var current = root;
        foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if (!File.Exists(current) && !Directory.Exists(current)) break;
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new LinkTraversalException($"Link/reparse traversal is not allowed: {current}");
        }
    }

    private void AssertApproved(string candidate)
    {
        var contained = false;
        string? unavailableRoot = null;
        foreach (var root in _approvedRoots)
        {
            var relative = Path.GetRelativePath(root, candidate);
            if (relative != "." &&
                (relative.Equals("..", StringComparison.Ordinal) ||
                 relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
                 Path.IsPathRooted(relative)))
                continue;

            contained = true;
            // Only a root that contains this candidate is probed (H2): an
            // unavailable/reparse root elsewhere in the list is irrelevant, and
            // if another containing root is healthy the path is approved.
            try
            {
                AssertNoReparseComponents(root);
                if (Directory.Exists(root)) return;
                unavailableRoot ??= root;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                unavailableRoot ??= root;
            }
        }

        if (contained)
            throw new UnsafePathException($"Approved root is unavailable: {unavailableRoot}");
        throw new UnsafePathException($"Path is outside approved roots: {candidate}");
    }

    private static readonly HashSet<string> ReservedDosDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "COM¹", "COM²", "COM³", "LPT¹", "LPT²", "LPT³",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    internal static bool HasAlternateDataStream(string path) => PathSafetyGuards.HasAlternateDataStream(path);

    private static bool IsDosDeviceName(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment)) return false;

        var trimmed = segment.TrimEnd(' ', '.');
        if (ReservedDosDeviceNames.Contains(trimmed))
            return true;

        var dotIndex = trimmed.IndexOf('.');
        if (dotIndex > 0)
        {
            var baseName = trimmed[..dotIndex];
            if (ReservedDosDeviceNames.Contains(baseName))
                return true;
        }

        return false;
    }

    private static void AssertNoDosDeviceNames(string path)
    {
        var segments = path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            if (IsDosDeviceName(segment))
            {
                throw new UnsafePathException($"DOS reserved device name is not allowed: {segment}");
            }
        }
    }

    private static string Canonical(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new UnsafePathException("Path must be absolute.");

        if (HasAlternateDataStream(path))
            throw new UnsafePathException($"NTFS alternate data streams are not allowed: {path}");

        AssertNoDosDeviceNames(path);

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is not UnsafePathException)
        {
            throw new UnsafePathException($"Invalid path: {path}");
        }

        if (HasAlternateDataStream(fullPath))
            throw new UnsafePathException($"NTFS alternate data streams are not allowed: {fullPath}");

        AssertNoDosDeviceNames(fullPath);

        return fullPath;
    }
}
