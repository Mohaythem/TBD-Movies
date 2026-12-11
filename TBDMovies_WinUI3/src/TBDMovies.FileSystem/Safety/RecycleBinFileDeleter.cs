using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using TBDMovies.Application.Services;

namespace TBDMovies.FileSystem.Safety;

/// <summary>
/// Moves validated local files to the Windows Recycle Bin via <c>SHFileOperationW</c>.
/// </summary>
public static class RecycleBinFileDeleter
{
    private const string ExtendedPathPrefix = @"\\?\";
    private const string ExtendedUncPrefix = @"\\?\UNC\";
    private const string DeviceUncPrefix = @"\\.\UNC\";

    private const uint FoDelete = 0x0003;
    private const ushort FofSilent = 0x0004;
    private const ushort FofNoConfirmation = 0x0010;
    private const ushort FofAllowUndo = 0x0040;
    private const ushort FofNoErrorUi = 0x0400;
    private const ushort RecycleFlags = FofAllowUndo | FofNoConfirmation | FofNoErrorUi | FofSilent;

    // On x64 Windows, SHFILEOPSTRUCTW uses default natural alignment (NO Pack = 1).
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public IntPtr pFrom;
        public IntPtr pTo;
        public ushort fFlags;

        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;

        public IntPtr hNameMappings;
        public IntPtr lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCT fileOp);

    /// <summary>
    /// Returns <see langword="true"/> only for rooted local drive paths (<c>C:\...</c> or <c>\\?\C:\...</c>);
    /// returns <see langword="false"/> for blank, relative, device, or UNC/network paths.
    /// </summary>
    public static bool IsRecycleBinSupportedPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var trimmed = path.Trim();

        if (trimmed.StartsWith(ExtendedUncPrefix, StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith(DeviceUncPrefix, StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        string candidate;
        if (trimmed.StartsWith(ExtendedPathPrefix, StringComparison.Ordinal))
        {
            candidate = trimmed[ExtendedPathPrefix.Length..];
        }
        else if (trimmed.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return false;
        }
        else
        {
            candidate = trimmed;
        }

        return candidate.Length >= 3 &&
               char.IsAsciiLetter(candidate[0]) &&
               candidate[1] == ':' &&
               (candidate[2] == '\\' || candidate[2] == '/');
    }

    /// <summary>
    /// Moves one or more local files to the Windows Recycle Bin in a single <c>SHFileOperationW</c> batch.
    /// </summary>
    public static bool TryRecycleFiles(IReadOnlyList<string> paths, out string? errorMessage)
    {
        ArgumentNullException.ThrowIfNull(paths);

        if (paths.Count == 0)
        {
            errorMessage = "No file paths were provided for Recycle Bin deletion.";
            return false;
        }

        if (!OperatingSystem.IsWindows())
        {
            errorMessage = "Recycle Bin deletion is only supported on Windows.";
            return false;
        }

        var normalizedPaths = new string[paths.Count];
        for (var i = 0; i < paths.Count; i++)
        {
            var rawPath = paths[i];
            if (!IsRecycleBinSupportedPath(rawPath))
            {
                errorMessage = $"Recycle Bin is not supported for path: {rawPath}";
                return false;
            }

            var normalized = NormalizeForShell(rawPath);
            if (normalized.IndexOf('\0') >= 0)
            {
                errorMessage = $"Path contains an invalid null character: {rawPath}";
                return false;
            }

            normalizedPaths[i] = normalized;
        }

        var doubleNullTerminated = string.Join('\0', normalizedPaths) + "\0\0";
        var bufferChars = doubleNullTerminated.ToCharArray();
        var pFromPtr = Marshal.AllocHGlobal(bufferChars.Length * sizeof(char));
        try
        {
            Marshal.Copy(bufferChars, 0, pFromPtr, bufferChars.Length);

            var fileOp = new SHFILEOPSTRUCT
            {
                hwnd = IntPtr.Zero,
                wFunc = FoDelete,
                pFrom = pFromPtr,
                pTo = IntPtr.Zero,
                fFlags = RecycleFlags,
                fAnyOperationsAborted = false,
                hNameMappings = IntPtr.Zero,
                lpszProgressTitle = IntPtr.Zero
            };

            var result = SHFileOperationW(ref fileOp);
            if (result != 0)
            {
                errorMessage = $"SHFileOperationW failed with error code 0x{result:X} ({result}).";
                return false;
            }

            if (fileOp.fAnyOperationsAborted)
            {
                errorMessage = "Recycle Bin operation was aborted before completing all files.";
                return false;
            }

            errorMessage = null;
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(pFromPtr);
        }
    }

    /// <summary>
    /// Moves canonical local paths to the Recycle Bin in a batch, rejecting unsupported/network paths
    /// cleanly in <see cref="SmartCleanupDeleteResult.Errors"/> and falling back per-file if the batch fails.
    /// </summary>
    public static SmartCleanupDeleteResult RecycleFiles(IReadOnlyList<string> canonicalPaths)
    {
        ArgumentNullException.ThrowIfNull(canonicalPaths);

        if (canonicalPaths.Count == 0)
        {
            return new SmartCleanupDeleteResult(0, Array.Empty<string>(), Array.Empty<string>());
        }

        var supportedPaths = new List<string>(canonicalPaths.Count);
        var errors = new List<string>();

        foreach (var path in canonicalPaths)
        {
            if (string.IsNullOrWhiteSpace(path) || !IsRecycleBinSupportedPath(path))
            {
                errors.Add($"Recycle Bin is not supported for path: {path}");
                continue;
            }

            supportedPaths.Add(path);
        }

        if (supportedPaths.Count == 0)
        {
            return new SmartCleanupDeleteResult(0, Array.Empty<string>(), errors.ToArray());
        }

        if (TryRecycleFiles(supportedPaths, out var batchError))
        {
            return new SmartCleanupDeleteResult(supportedPaths.Count, supportedPaths.ToArray(), errors.ToArray());
        }

        if (supportedPaths.Count == 1)
        {
            errors.Add($"{supportedPaths[0]}: {batchError ?? "Failed to move file to Recycle Bin."}");
            return new SmartCleanupDeleteResult(0, Array.Empty<string>(), errors.ToArray());
        }

        var deleted = new List<string>(supportedPaths.Count);
        var singlePath = new string[1];
        foreach (var path in supportedPaths)
        {
            singlePath[0] = path;
            if (TryRecycleFiles(singlePath, out var fileError))
            {
                deleted.Add(path);
            }
            else
            {
                errors.Add($"{path}: {fileError ?? batchError ?? "Failed to move file to Recycle Bin."}");
            }
        }

        return new SmartCleanupDeleteResult(deleted.Count, deleted.ToArray(), errors.ToArray());
    }

    private static string NormalizeForShell(string path)
    {
        var trimmed = path.Trim();
        if (trimmed.StartsWith(ExtendedPathPrefix, StringComparison.Ordinal))
        {
            trimmed = trimmed[ExtendedPathPrefix.Length..];
        }

        return trimmed.Replace('/', '\\');
    }
}
