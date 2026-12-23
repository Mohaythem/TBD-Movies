using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using TBDMovies.Domain.Core.Operations;
using TBDMovies.Domain.Core.Safety;
using TBDMovies.FileSystem.Safety;
using Microsoft.Win32.SafeHandles;

namespace TBDMovies.FileSystem.Engine;

/// <summary>
/// Performs only the filesystem half of a journaled operation. A locked source handle, a held
/// destination handle, and a guarded destination directory are retained between Prepare and
/// FinalizeSourceRemoval, and copy/verification read through those handles — never by path —
/// so the bytes verified are the bytes of the identified files.
/// </summary>
internal sealed class SafeTransferEngine : IDisposable
{
    private const int BufferSize = 4 * 1024 * 1024;
    private readonly ConcurrentDictionary<string, TransferSession> _sessions = new(StringComparer.Ordinal);
    private readonly bool _forceCopy;

    internal Func<SourceIdentity, SourceIdentity>? DestinationIdentityResolverForTesting { get; set; }
    internal Func<string, string>? DestinationHashResolverForTesting { get; set; }

    internal SafeTransferEngine(bool forceCopy = false) => _forceCopy = forceCopy;

    public PreparedTransfer Prepare(
        string source,
        string destination,
        SourceIdentity expected,
        string operationId)
    {
        if (string.IsNullOrWhiteSpace(operationId)) throw new ArgumentException("Operation ID is required.", nameof(operationId));
        if (_sessions.ContainsKey(operationId)) throw new InvalidOperationException("Operation already has an active transfer session.");

        if (StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(source), Path.GetFullPath(destination)))
            throw new ArgumentException("Source and destination must be distinct paths.", nameof(destination));

        PathPolicy.AssertNoReparseComponents(source);
        PathPolicy.AssertNoReparseComponents(Path.GetDirectoryName(destination)!);
        var sourceHandle = WindowsNative.OpenLockedSource(source);
        SafeFileHandle? directoryGuard = null;
        SafeFileHandle? destinationHandle = null;
        string? tempPath = null;
        SourceIdentity? createdDestinationIdentity = null;
        SourceIdentity? tempIdentity = null;
        var destinationCreated = false;
        var completed = false;
        try
        {
            if (WindowsNative.Identity(sourceHandle) != expected)
                throw new SourceChangedException("Source identity changed before execution.");
            directoryGuard = WindowsNative.OpenDirectoryGuard(Path.GetDirectoryName(destination)!);
            if (File.Exists(destination) || Directory.Exists(destination))
                throw new DestinationExistsException($"Destination already exists: {destination}");

            PreparedTransfer prepared;
            if (!_forceCopy && WindowsNative.CreateHardLinkW(destination, source, IntPtr.Zero))
            {
                destinationCreated = true;
                // Record the expected identity before opening the hold: if the hold
                // open throws, cleanup must still be able to identity-match and
                // remove the orphan hardlink instead of no-oping on null.
                createdDestinationIdentity = expected;
                destinationHandle = WindowsNative.OpenDestinationHold(destination, allowDeleteShare: true);
                var observedIdentity = WindowsNative.Identity(destinationHandle);
                createdDestinationIdentity = observedIdentity;
                var destinationIdentity = DestinationIdentityResolverForTesting?.Invoke(observedIdentity)
                    ?? observedIdentity;
                if (destinationIdentity != expected)
                    throw new IOException("Hard-link destination does not identify the locked source.");
                prepared = FromIdentity("hardlink-unlink", destinationIdentity, null);
            }
            else
            {
                var error = _forceCopy ? 17 : Marshal.GetLastWin32Error();
                if (!CanFallbackToCopy(error)) throw new Win32Exception(error, "Hard-link creation failed.");
                // Short fixed-shape temp name: embedding the destination name overflowed the
                // 255-char component limit for long movie names, and the raw operation ID is
                // journal data that must never reach a path unsanitized. The .tbdmovies-*.tmp
                // shape keeps stale-temp detection working.
                var tempTag = Convert.ToHexString(
                    SHA256.HashData(Encoding.UTF8.GetBytes(operationId)))[..32].ToLowerInvariant();
                tempPath = Path.Combine(
                    Path.GetDirectoryName(destination)!,
                    $".tbdmovies-{tempTag}.tmp");
                prepared = PrepareCopy(
                    destination, tempPath, expected, sourceHandle,
                    ref destinationCreated, ref destinationHandle,
                    ref createdDestinationIdentity, ref tempIdentity);
                tempPath = null;
            }

            var session = new TransferSession(
                source, destination, expected, prepared, sourceHandle, destinationHandle!, directoryGuard);
            if (!_sessions.TryAdd(operationId, session))
                throw new InvalidOperationException("Operation already has an active transfer session.");
            sourceHandle = null!;
            destinationHandle = null;
            directoryGuard = null!;
            completed = true;
            return prepared;
        }
        finally
        {
            // Release handles first to unlock the NTFS file locks before attempting cleanup deletes.
            sourceHandle?.Dispose();
            destinationHandle?.Dispose();
            directoryGuard?.Dispose();

            if (!completed)
            {
                // Delete only the exact file this operation created (identity recorded at
                // creation). A path whose identity is unknown or no longer matches is left
                // alone: it may be a swapped-in unrelated file, and a leftover destination/temp
                // is recoverable while deleting someone else's file is not.
                if (destinationCreated) DeleteIfIdentityMatches(destination, createdDestinationIdentity);
                if (tempPath is not null) DeleteIfIdentityMatches(tempPath, tempIdentity);
            }
        }
    }

    public void FinalizeSourceRemoval(
        string source,
        string destination,
        SourceIdentity expected,
        PreparedTransfer prepared,
        string operationId)
    {
        if (!_sessions.TryRemove(operationId, out var session))
            throw new InvalidOperationException("No active transfer session exists for this operation.");
        using (session)
        {
            if (!StringComparer.OrdinalIgnoreCase.Equals(session.Source, source) ||
                !StringComparer.OrdinalIgnoreCase.Equals(session.Destination, destination) ||
                session.Expected != expected || session.Prepared != prepared)
                throw new SourceChangedException("Transfer finalization does not match the prepared operation.");
            if (WindowsNative.Identity(session.SourceHandle) != expected)
                throw new SourceChangedException("Source identity changed during execution.");

            var verified = new SourceIdentity(
                prepared.DestinationSize,
                prepared.DestinationMTimeNs,
                prepared.DestinationDev,
                prepared.DestinationIno);
            // Verify the held destination file itself, and that the destination name still
            // identifies that same file (for the copy strategy the hold's share mode already
            // makes replacement impossible; for hard-link the name check is the guard).
            if (WindowsNative.Identity(session.DestinationHandle) != verified ||
                WindowsNative.Identity(destination) != verified)
                throw new IOException("Destination changed after durable verification.");
            if (prepared.DestinationSha256 is not null &&
                !CryptographicOperations.FixedTimeEquals(
                    Convert.FromHexString(prepared.DestinationSha256),
                    Convert.FromHexString(ComputeSha256(session.DestinationHandle))))
                throw new IOException("Destination SHA-256 verification failed before source removal.");
            if (WindowsNative.Identity(destination) != verified)
                throw new IOException("Destination changed after durable verification.");

            // A successful delete-on-close disposition is authoritative: the source name is
            // removed when the session handles close. Probing the path afterwards would
            // false-alarm on a new file created at the source path in the meantime.
            WindowsNative.MarkDeleteOnClose(session.SourceHandle);
        }
    }

    public void Abandon(string operationId)
    {
        if (_sessions.TryRemove(operationId, out var session)) session.Dispose();
    }

    public void Dispose()
    {
        foreach (var operationId in _sessions.Keys) Abandon(operationId);
    }

    private PreparedTransfer PrepareCopy(
        string destination,
        string tempPath,
        SourceIdentity expected,
        SafeFileHandle sourceHandle,
        ref bool destinationCreated,
        ref SafeFileHandle? destinationHandle,
        ref SourceIdentity? createdDestinationIdentity,
        ref SourceIdentity? tempIdentity)
    {
        string sourceHash;
        // Read through a duplicate of the locked source handle: the copied bytes are the
        // verified file's bytes even if the source path is swapped (e.g. parent directory
        // renamed and recreated) while the copy runs. The locked handle's share mode already
        // prevents the file itself from being written, renamed, or deleted.
        using (var input = new FileStream(
                   WindowsNative.Duplicate(sourceHandle), FileAccess.Read, BufferSize, isAsync: false))
        using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, FileOptions.SequentialScan))
        using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            // Record temp identity immediately so a mid-copy failure (disk full, read
            // error) still cleans up the partial temp instead of leaving gigabytes behind.
            tempIdentity = WindowsNative.Identity(output.SafeFileHandle);
            if (WindowsNative.Identity(input.SafeFileHandle) != expected || input.Length != expected.Size)
                throw new SourceChangedException("Source identity changed before cross-volume copy.");
            input.Position = 0;
            var buffer = new byte[BufferSize];
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) != 0)
            {
                output.Write(buffer, 0, read);
                hash.AppendData(buffer, 0, read);
            }
            output.Flush(flushToDisk: true);
            sourceHash = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        }
        tempIdentity = WindowsNative.Identity(tempPath);

        if (WindowsNative.Identity(sourceHandle) != expected)
            throw new SourceChangedException("Source identity changed during cross-volume copy.");
        File.Move(tempPath, destination, overwrite: false);
        destinationCreated = true;
        try
        {
            createdDestinationIdentity = WindowsNative.Identity(destination);
        }
        catch
        {
            // Same file as the temp we just moved; its recorded identity still proves
            // ownership for cleanup if a later step fails.
            createdDestinationIdentity = tempIdentity;
        }
        destinationHandle = WindowsNative.OpenDestinationHold(destination, allowDeleteShare: false);
        if (WindowsNative.Identity(destinationHandle) != createdDestinationIdentity)
            throw new IOException("Destination changed immediately after creation.");
        var observedHash = ComputeSha256(destinationHandle);
        var destinationHash = DestinationHashResolverForTesting?.Invoke(observedHash) ?? observedHash;
        if (!StringComparer.Ordinal.Equals(sourceHash, destinationHash))
            throw new IOException("Destination SHA-256 verification failed.");
        return FromIdentity(
            "copy-sha256-flush-finalize-unlink", createdDestinationIdentity!, destinationHash);
    }

    private static void DeleteIfIdentityMatches(string path, SourceIdentity? createdIdentity)
    {
        if (createdIdentity is null) return;
        try
        {
            // Compare device+inode only: size/mtime legitimately change while we write,
            // and the identity may have been recorded before the copy filled the file.
            var current = File.Exists(path) ? WindowsNative.Identity(path) : null;
            if (current is not null && current.Dev == createdIdentity.Dev && current.Ino == createdIdentity.Ino)
                File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup: prevent masking the primary failure exception. A leftover
            // file is surfaced by stale-temp/recovery handling instead.
        }
    }

    private static PreparedTransfer FromIdentity(string strategy, SourceIdentity identity, string? sha256) =>
        new(strategy, identity.Size, identity.MTimeNs, identity.Dev, identity.Ino, sha256);

    private static string ComputeSha256(SafeFileHandle handle)
    {
        using var stream = new FileStream(
            WindowsNative.Duplicate(handle), FileAccess.Read, BufferSize, isAsync: false);
        stream.Position = 0;
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static bool CanFallbackToCopy(int win32Error) => win32Error is 1 or 17 or 50;

    private sealed class TransferSession : IDisposable
    {
        public string Source { get; }
        public string Destination { get; }
        public SourceIdentity Expected { get; }
        public PreparedTransfer Prepared { get; }
        public SafeFileHandle SourceHandle { get; }
        public SafeFileHandle DestinationHandle { get; }
        private SafeFileHandle DirectoryGuard { get; }

        public TransferSession(
            string source,
            string destination,
            SourceIdentity expected,
            PreparedTransfer prepared,
            SafeFileHandle sourceHandle,
            SafeFileHandle destinationHandle,
            SafeFileHandle directoryGuard)
        {
            Source = source;
            Destination = destination;
            Expected = expected;
            Prepared = prepared;
            SourceHandle = sourceHandle;
            DestinationHandle = destinationHandle;
            DirectoryGuard = directoryGuard;
        }

        public void Dispose()
        {
            SourceHandle.Dispose();
            DestinationHandle.Dispose();
            DirectoryGuard.Dispose();
        }
    }
}
