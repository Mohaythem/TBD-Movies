using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using TBDMovies.Domain.Core.Safety;

namespace TBDMovies.FileSystem.Safety;

internal static class WindowsNative
{
    private const uint GenericRead = 0x80000000;
    private const uint Delete = 0x00010000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint FileReadAttributes = 0x00000080;
    private const uint FileWriteAttributes = 0x00000100;
    private const int ErrorAccessDenied = 5;
    private const uint FileAttributeReparsePoint = 0x00000400;
    private const uint DuplicateSameAccess = 0x00000002;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileFlagSequentialScan = 0x08000000;
    private const int FileBasicInfo = 0;
    private const int FileDispositionInfo = 4;
    private const uint FileAttributeReadonly = 0x00000001;
    private const uint FileAttributeNormal = 0x00000080;

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct FileDispositionInformation
    {
        public byte DeleteFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInformation
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle handle,
        out ByHandleFileInformation information);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(
        SafeFileHandle handle,
        int fileInformationClass,
        ref FileDispositionInformation information,
        uint bufferSize);

    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileBasicInformationByHandle(
        SafeFileHandle handle,
        int fileInformationClass,
        ref FileBasicInformation information,
        uint bufferSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(
        IntPtr sourceProcessHandle,
        SafeFileHandle sourceHandle,
        IntPtr targetProcessHandle,
        out SafeFileHandle targetHandle,
        uint desiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
        uint options);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkWInternal(
        string newFileName,
        string existingFileName,
        IntPtr securityAttributes);

    internal static bool CreateHardLinkW(
        string newFileName,
        string existingFileName,
        IntPtr securityAttributes) =>
        CreateHardLinkWInternal(EnsureExtendedPath(newFileName), EnsureExtendedPath(existingFileName), securityAttributes);

    internal static string EnsureExtendedPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            return path;
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
            return @"\\?\UNC\" + path[2..];
        return @"\\?\" + path;
    }

    internal static SafeFileHandle OpenLockedSource(string path)
    {
        // FILE_WRITE_ATTRIBUTES is required by MarkDeleteOnClose's
        // attribute clear (SetFileInformationByHandle FileBasicInfo);
        // GENERIC_READ does not include it, so without it clearing the
        // read-only bit on the held handle could never succeed. Opening a
        // read-only file with it is permitted. If the ACL grants read+delete
        // but not write-attributes, fall back to the old access mask so
        // moves that work today (non-read-only sources) do not regress.
        var handle = CreateFileW(
            EnsureExtendedPath(path),
            GenericRead | Delete | FileWriteAttributes,
            FileShareRead,
            IntPtr.Zero,
            OpenExisting,
            FileFlagOpenReparsePoint | FileFlagSequentialScan,
            IntPtr.Zero);
        if (handle.IsInvalid && Marshal.GetLastWin32Error() == ErrorAccessDenied)
        {
            handle.Dispose();
            handle = CreateFileW(
                EnsureExtendedPath(path),
                GenericRead | Delete,
                FileShareRead,
                IntPtr.Zero,
                OpenExisting,
                FileFlagOpenReparsePoint | FileFlagSequentialScan,
                IntPtr.Zero);
        }
        ThrowIfInvalid(handle, path);
        AssertNotReparse(handle, path);
        return handle;
    }

    /// <summary>
    /// Opens the just-created destination and holds it until source removal is finalized, so the
    /// verified file cannot be deleted, renamed, or written in between. Delete sharing is only
    /// allowed for the hard-link strategy, where the destination is the same file as the locked
    /// source (whose handle carries DELETE access, so a stricter share would be refused); there
    /// the caller re-verifies the destination name still identifies the held file before removing
    /// the source.
    /// </summary>
    internal static SafeFileHandle OpenDestinationHold(string path, bool allowDeleteShare)
    {
        var handle = CreateFileW(
            EnsureExtendedPath(path),
            GenericRead,
            allowDeleteShare ? FileShareRead | FileShareDelete : FileShareRead,
            IntPtr.Zero,
            OpenExisting,
            FileFlagOpenReparsePoint | FileFlagSequentialScan,
            IntPtr.Zero);
        ThrowIfInvalid(handle, path);
        AssertNotReparse(handle, path);
        return handle;
    }

    /// <summary>
    /// Duplicates a held handle so a stream can own (and dispose) the duplicate without closing
    /// the original. Reading through the duplicate reads the verified file itself, never whatever
    /// a path happens to resolve to later.
    /// </summary>
    internal static SafeFileHandle Duplicate(SafeFileHandle handle)
    {
        var process = GetCurrentProcess();
        if (!DuplicateHandle(process, handle, process, out var duplicate, 0, false, DuplicateSameAccess))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not duplicate a held file handle.");
        return duplicate;
    }

    /// <summary>
    /// Audit 2026-12-30 D-S1: opens a file this operation created so cleanup
    /// can verify identity, clear read-only, and mark delete-on-close all
    /// through the held handle — never re-resolving the path, so a file
    /// swapped into the name after the open is not the file deleted.
    /// FILE_WRITE_ATTRIBUTES is needed for the read-only clear; if the ACL
    /// grants delete but not write-attributes, fall back to DELETE only
    /// (MarkDeleteOnClose then still works for non-read-only files).
    /// </summary>
    internal static SafeFileHandle OpenForDelete(string path)
    {
        var handle = CreateFileW(
            EnsureExtendedPath(path),
            Delete | FileWriteAttributes,
            FileShareRead | FileShareWrite | FileShareDelete,
            IntPtr.Zero,
            OpenExisting,
            FileFlagOpenReparsePoint,
            IntPtr.Zero);
        if (handle.IsInvalid && Marshal.GetLastWin32Error() == ErrorAccessDenied)
        {
            handle.Dispose();
            handle = CreateFileW(
                EnsureExtendedPath(path),
                Delete,
                FileShareRead | FileShareWrite | FileShareDelete,
                IntPtr.Zero,
                OpenExisting,
                FileFlagOpenReparsePoint,
                IntPtr.Zero);
        }
        ThrowIfInvalid(handle, path);
        AssertNotReparse(handle, path);
        return handle;
    }

    /// <summary>
    /// Audit 2026-12-30 D-S2: sets last-write time through the held handle
    /// (FileBasicInfo; zero times leave the other stamps unchanged, current
    /// attributes are passed back masked so they are preserved). Best-effort:
    /// returns false instead of throwing so a filesystem refusing the stamp
    /// cannot fail a copy whose bytes already verified.
    /// </summary>
    internal static bool TrySetLastWriteTimeUtc(SafeFileHandle handle, DateTime lastWriteTimeUtc)
    {
        if (!GetFileInformationByHandle(handle, out var info)) return false;
        var basic = new FileBasicInformation
        {
            LastWriteTime = lastWriteTimeUtc.ToFileTimeUtc(),
            FileAttributes = MaskSettableAttributes(info.FileAttributes)
        };
        return SetFileBasicInformationByHandle(
            handle,
            FileBasicInfo,
            ref basic,
            (uint)Marshal.SizeOf<FileBasicInformation>());
    }

    internal static SafeFileHandle OpenDirectoryGuard(string path)
    {
        var handle = CreateFileW(
            EnsureExtendedPath(path),
            FileReadAttributes,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            IntPtr.Zero);
        ThrowIfInvalid(handle, path);
        AssertNotReparse(handle, path);
        return handle;
    }

    // The path-based reparse walk and the open are separate steps; a component swapped for a
    // junction/symlink in between must not be followed. Handles are opened with
    // FILE_FLAG_OPEN_REPARSE_POINT, so the attribute on the handle itself tells the truth.
    private static void AssertNotReparse(SafeFileHandle handle, string path)
    {
        if (!GetFileInformationByHandle(handle, out var info))
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error, $"Could not verify '{path}' safely.");
        }
        if ((info.FileAttributes & FileAttributeReparsePoint) != 0)
        {
            handle.Dispose();
            throw new LinkTraversalException($"Link/reparse traversal is not allowed: {path}");
        }
    }

    internal static SourceIdentity Identity(string path)
    {
        using var handle = OpenReadIdentity(path);
        return Identity(handle);
    }

    internal static SourceIdentity Identity(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        var size = ((long)info.FileSizeHigh << 32) | info.FileSizeLow;
        var fileTime = ((long)info.LastWriteTime.dwHighDateTime << 32) |
                       (uint)info.LastWriteTime.dwLowDateTime;
        var unixEpochFileTime = DateTimeOffset.UnixEpoch.ToFileTime();
        // Clamp instead of overflowing on sentinel/extreme timestamps from odd filesystems;
        // the file index still distinguishes identities.
        var delta = fileTime - unixEpochFileTime;
        var mtimeNs = delta > long.MaxValue / 100L ? long.MaxValue
            : delta < long.MinValue / 100L ? long.MinValue
            : delta * 100L;
        var index = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
        return new SourceIdentity(size, mtimeNs, info.VolumeSerialNumber, index);
    }

    internal static void MarkDeleteOnClose(SafeFileHandle handle)
    {
        if (TryMarkDeleteOnClose(handle, out var error)) return;

        // Audit 2026-12-29 D: plain FileDispositionInfo refuses read-only files
        // (ERROR_ACCESS_DENIED) — media files are commonly marked read-only
        // (torrent clients, disc rips), so every move/rename of one failed at
        // finalize, after the destination was already created and verified.
        // Clear only the read-only bit through the held handle and retry; if
        // the retry still fails, restore the original attributes best-effort
        // so a failed operation leaves the source as it was. (For the
        // hard-link strategy the destination is the same file, so its
        // read-only bit is cleared too — the name being removed is the
        // source's, and the surviving destination stays writable.)
        if (!GetFileInformationByHandle(handle, out var info) ||
            (info.FileAttributes & FileAttributeReadonly) == 0 ||
            !TrySetAttributes(handle, info.FileAttributes & ~FileAttributeReadonly))
            throw new Win32Exception(error);

        if (TryMarkDeleteOnClose(handle, out var retryError)) return;

        TrySetAttributes(handle, info.FileAttributes);
        throw new Win32Exception(retryError);
    }

    private static bool TryMarkDeleteOnClose(SafeFileHandle handle, out int error)
    {
        var disposition = new FileDispositionInformation { DeleteFile = 1 };
        if (SetFileInformationByHandle(
                handle,
                FileDispositionInfo,
                ref disposition,
                (uint)Marshal.SizeOf<FileDispositionInformation>()))
        {
            error = 0;
            return true;
        }

        error = Marshal.GetLastWin32Error();
        return false;
    }

    private static uint MaskSettableAttributes(uint attributes)
    {
        // Only the user-settable attribute bits may be passed to FileBasicInfo
        // (compressed/encrypted/sparse/reparse bits from the query would make
        // the call fail), and an attribute set of 0 is invalid;
        // FILE_ATTRIBUTE_NORMAL is empty.
        const uint settable = FileAttributeReadonly | 0x00000002 /* HIDDEN */ |
                              0x00000004 /* SYSTEM */ | 0x00000020 /* ARCHIVE */ |
                              0x00000100 /* TEMPORARY */ | 0x00001000 /* OFFLINE */ |
                              0x00002000 /* NOT_CONTENT_INDEXED */;
        var masked = attributes & settable;
        return masked == 0 ? FileAttributeNormal : masked;
    }

    private static bool TrySetAttributes(SafeFileHandle handle, uint attributes)
    {
        // Zero times mean "leave unchanged" for FileBasicInfo.
        var basic = new FileBasicInformation
        {
            FileAttributes = MaskSettableAttributes(attributes)
        };
        return SetFileBasicInformationByHandle(
            handle,
            FileBasicInfo,
            ref basic,
            (uint)Marshal.SizeOf<FileBasicInformation>());
    }

    private static SafeFileHandle OpenReadIdentity(string path)
    {
        // FileShareDelete is required: during hardlink finalize the source handle
        // (GenericRead|Delete) is still open on this same file, and opening without
        // delete sharing fails with Win32 32, wedging every same-volume move.
        var handle = CreateFileW(
            EnsureExtendedPath(path),
            GenericRead,
            FileShareRead | FileShareWrite | FileShareDelete,
            IntPtr.Zero,
            OpenExisting,
            FileFlagOpenReparsePoint,
            IntPtr.Zero);
        ThrowIfInvalid(handle, path);
        return handle;
    }

    private static void ThrowIfInvalid(SafeFileHandle handle, string path)
    {
        if (!handle.IsInvalid) return;
        var error = Marshal.GetLastWin32Error();
        handle.Dispose();
        throw new Win32Exception(error, $"Could not open '{path}' safely.");
    }
}
