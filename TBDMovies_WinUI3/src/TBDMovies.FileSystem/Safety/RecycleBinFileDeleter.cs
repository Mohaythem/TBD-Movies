using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using TBDMovies.Application.Services;

namespace TBDMovies.FileSystem.Safety;

/// <summary>
/// Moves validated local files to the Windows Recycle Bin via COM <c>IFileOperation</c>
/// with <c>FOFX_RECYCLEONDELETE</c> so oversized or non-recyclable items fail closed
/// instead of being silently permanently deleted.
/// </summary>
public static class RecycleBinFileDeleter
{
    private const string ExtendedPathPrefix = @"\\?\";
    private const string ExtendedUncPrefix = @"\\?\UNC\";
    private const string DeviceUncPrefix = @"\\.\UNC\";

    private const uint ClsCtxInprocServer = 0x1;
    private const uint ClsCtxLocalServer = 0x4;
    private const uint ClsCtxServer = ClsCtxInprocServer | ClsCtxLocalServer;
    private const uint CoInitApartmentThreaded = 0x2;

    private const int SOk = 0;
    private const int SFalse = 1;
    private const int CoENotInitialized = unchecked((int)0x800401F0);
    private const int RpcEChangedMode = unchecked((int)0x80010106);

    private const uint FofSilent = 0x0004;
    private const uint FofNoConfirmation = 0x0010;
    private const uint FofNoErrorUi = 0x0400;
    private const uint FofxRecycleOnDelete = 0x00080000;
    private const uint FofxAddUndoRecord = 0x20000000;
    private const uint RecycleFlags =
        FofxRecycleOnDelete | FofxAddUndoRecord | FofNoConfirmation | FofNoErrorUi | FofSilent;

    private static readonly Guid ClsidFileOperation = new("3ad05575-8857-4850-9277-11b85bdb8e09");
    private static readonly Guid IidIFileOperation = new("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8");
    private static readonly Guid IidIShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");

    [DllImport("ole32.dll", PreserveSig = true)]
    private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll", PreserveSig = true)]
    private static extern int CoCreateInstance(
        ref Guid rclsid,
        IntPtr pUnkOuter,
        uint dwClsContext,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IFileOperation? ppv);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
        IntPtr pbc,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem? ppv);

    [ComImport]
    [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        void GetParent(out IShellItem ppsi);
        void GetDisplayName(uint sigdnName, [MarshalAs(UnmanagedType.LPWStr)] out string ppszName);
        void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        void Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [ComImport]
    [Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperationProgressSink
    {
        void StartOperations();
        void FinishOperations(int hrResult);
        void PreRenameItem(uint dwFlags, IShellItem psiItem, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName);
        void PostRenameItem(uint dwFlags, IShellItem psiItem, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, int hrRename, IShellItem? psiNewlyCreated);
        void PreMoveItem(uint dwFlags, IShellItem psiItem, IShellItem? psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName);
        void PostMoveItem(uint dwFlags, IShellItem psiItem, IShellItem? psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, int hrMove, IShellItem? psiNewlyCreated);
        void PreCopyItem(uint dwFlags, IShellItem psiItem, IShellItem? psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName);
        void PostCopyItem(uint dwFlags, IShellItem psiItem, IShellItem? psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, int hrCopy, IShellItem? psiNewlyCreated);
        void PreDeleteItem(uint dwFlags, IShellItem psiItem);
        void PostDeleteItem(uint dwFlags, IShellItem psiItem, int hrDelete, IShellItem? psiNewlyCreated);
        void PreNewItem(uint dwFlags, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName);
        void PostNewItem(uint dwFlags, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, [MarshalAs(UnmanagedType.LPWStr)] string? pszTemplateName, uint dwFileAttributes, int hrNew, IShellItem? psiNewItem);
        void UpdateProgress(uint iWorkTotal, uint iWorkSoFar);
        void ResetTimer();
        void PauseTimer();
        void ResumeTimer();
    }

    [ComImport]
    [Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        void Advise(IFileOperationProgressSink pfops, out uint pdwCookie);
        void Unadvise(uint dwCookie);
        void SetOperationFlags(uint dwOperationFlags);
        void SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string pszMessage);
        void SetProgressDialog(IntPtr popd);
        void SetProperties(IntPtr pproparray);
        void SetOwnerWindow(IntPtr hwndOwner);
        void ApplyPropertiesToItem(IShellItem psiItem);
        void ApplyPropertiesToItems(IntPtr punkItems);
        void RenameItem(IShellItem psiItem, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, IFileOperationProgressSink? pfopsItem);
        void RenameItems(IntPtr pUnkItems, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
        void MoveItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszNewName, IFileOperationProgressSink? pfopsItem);
        void MoveItems(IntPtr punkItems, IShellItem psiDestinationFolder);
        void CopyItem(IShellItem psiItem, IShellItem psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string? pszCopyName, IFileOperationProgressSink? pfopsItem);
        void CopyItems(IntPtr punkItems, IShellItem psiDestinationFolder);
        void DeleteItem(IShellItem psiItem, IFileOperationProgressSink? pfopsItem);
        void DeleteItems(IntPtr punkItems);
        void NewItem(IShellItem psiDestinationFolder, uint dwFileAttributes, [MarshalAs(UnmanagedType.LPWStr)] string pszName, [MarshalAs(UnmanagedType.LPWStr)] string? pszTemplateName, IFileOperationProgressSink? pfopsItem);

        [PreserveSig]
        int PerformOperations();

        void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool pfAnyOperationsAborted);
    }

    private sealed class ItemDeleteProgressSink : IFileOperationProgressSink
    {
        public ItemDeleteProgressSink(string originalPath)
        {
            OriginalPath = originalPath;
        }

        public string OriginalPath { get; }
        public bool PostDeleteCalled { get; private set; }
        public int DeleteHResult { get; private set; }

        public void StartOperations() { }
        public void FinishOperations(int hrResult) { }
        public void PreRenameItem(uint dwFlags, IShellItem psiItem, string? pszNewName) { }
        public void PostRenameItem(uint dwFlags, IShellItem psiItem, string? pszNewName, int hrRename, IShellItem? psiNewlyCreated) { }
        public void PreMoveItem(uint dwFlags, IShellItem psiItem, IShellItem? psiDestinationFolder, string? pszNewName) { }
        public void PostMoveItem(uint dwFlags, IShellItem psiItem, IShellItem? psiDestinationFolder, string? pszNewName, int hrMove, IShellItem? psiNewlyCreated) { }
        public void PreCopyItem(uint dwFlags, IShellItem psiItem, IShellItem? psiDestinationFolder, string? pszNewName) { }
        public void PostCopyItem(uint dwFlags, IShellItem psiItem, IShellItem? psiDestinationFolder, string? pszNewName, int hrCopy, IShellItem? psiNewlyCreated) { }
        public void PreDeleteItem(uint dwFlags, IShellItem psiItem) { }

        public void PostDeleteItem(uint dwFlags, IShellItem psiItem, int hrDelete, IShellItem? psiNewlyCreated)
        {
            PostDeleteCalled = true;
            DeleteHResult = hrDelete;
        }

        public void PreNewItem(uint dwFlags, IShellItem psiDestinationFolder, string? pszNewName) { }
        public void PostNewItem(uint dwFlags, IShellItem psiDestinationFolder, string? pszNewName, string? pszTemplateName, uint dwFileAttributes, int hrNew, IShellItem? psiNewItem) { }
        public void UpdateProgress(uint iWorkTotal, uint iWorkSoFar) { }
        public void ResetTimer() { }
        public void PauseTimer() { }
        public void ResumeTimer() { }
    }

    private sealed record QueuedDeleteItem(
        string OriginalPath,
        IShellItem ShellItem,
        ItemDeleteProgressSink Sink);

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
    /// Moves one or more local files to the Windows Recycle Bin in a single <c>IFileOperation</c> batch.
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

        var validatedPaths = new List<string>(paths.Count);
        for (var i = 0; i < paths.Count; i++)
        {
            var rawPath = paths[i];
            if (!IsRecycleBinSupportedPath(rawPath))
            {
                errorMessage = $"Recycle Bin is not supported for path: {rawPath}";
                return false;
            }

            if (rawPath.IndexOf('\0') >= 0)
            {
                errorMessage = $"Path contains an invalid null character: {rawPath}";
                return false;
            }

            validatedPaths.Add(rawPath);
        }

        var result = ExecuteBatchOnSta(validatedPaths);
        if (result.DeletedCount == validatedPaths.Count && result.Errors.Count == 0)
        {
            errorMessage = null;
            return true;
        }

        errorMessage = result.Errors.Count > 0
            ? result.Errors[0]
            : "Recycle Bin operation did not complete for all files.";
        return false;
    }

    /// <summary>
    /// Moves canonical local paths to the Recycle Bin in a single <c>IFileOperation</c> batch,
    /// rejecting unsupported/network paths cleanly in <see cref="SmartCleanupDeleteResult.Errors"/>
    /// and tracking per-item completion accurately via <c>IFileOperationProgressSink.PostDeleteItem</c>.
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

            if (path.IndexOf('\0') >= 0)
            {
                errors.Add($"Path contains an invalid null character: {path}");
                continue;
            }

            supportedPaths.Add(path);
        }

        if (supportedPaths.Count == 0)
        {
            return new SmartCleanupDeleteResult(0, Array.Empty<string>(), errors.ToArray());
        }

        if (!OperatingSystem.IsWindows())
        {
            foreach (var path in supportedPaths)
            {
                errors.Add($"{path}: Recycle Bin deletion is only supported on Windows.");
            }

            return new SmartCleanupDeleteResult(0, Array.Empty<string>(), errors.ToArray());
        }

        var batchResult = ExecuteBatchOnSta(supportedPaths);
        if (errors.Count == 0)
        {
            return batchResult;
        }

        var combinedErrors = new List<string>(errors.Count + batchResult.Errors.Count);
        combinedErrors.AddRange(errors);
        combinedErrors.AddRange(batchResult.Errors);
        return new SmartCleanupDeleteResult(
            batchResult.DeletedCount,
            batchResult.DeletedPaths,
            combinedErrors.ToArray());
    }

    [SupportedOSPlatform("windows")]
    private static SmartCleanupDeleteResult ExecuteBatchOnSta(IReadOnlyList<string> originalPaths)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            return ExecuteBatchCore(originalPaths);
        }

        SmartCleanupDeleteResult? result = null;
        Exception? capturedException = null;

        var staThread = new Thread(() =>
        {
            try
            {
                result = ExecuteBatchCore(originalPaths);
            }
            catch (Exception ex)
            {
                capturedException = ex;
            }
        })
        {
            IsBackground = true,
            Name = "TBDMovies.RecycleBin.STA"
        };

        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        staThread.Join();

        if (capturedException is not null)
        {
            ExceptionDispatchInfo.Capture(capturedException).Throw();
        }

        return result ?? new SmartCleanupDeleteResult(0, Array.Empty<string>(), new[] { "Recycle Bin STA worker did not return a result." });
    }

    [SupportedOSPlatform("windows")]
    private static SmartCleanupDeleteResult ExecuteBatchCore(IReadOnlyList<string> originalPaths)
    {
        var coInitHr = CoInitializeEx(IntPtr.Zero, CoInitApartmentThreaded);
        var shouldUninitialize = coInitHr is SOk or SFalse;

        if (coInitHr < 0 && coInitHr != RpcEChangedMode)
        {
            var initErrors = new string[originalPaths.Count];
            for (var i = 0; i < originalPaths.Count; i++)
            {
                initErrors[i] = $"{originalPaths[i]}: CoInitializeEx failed with HRESULT 0x{coInitHr:X8}.";
            }

            return new SmartCleanupDeleteResult(0, Array.Empty<string>(), initErrors);
        }

        IFileOperation? fileOp = null;
        var queuedItems = new List<QueuedDeleteItem>(originalPaths.Count);
        var deleted = new List<string>(originalPaths.Count);
        var errors = new List<string>();

        try
        {
            var clsid = ClsidFileOperation;
            var iid = IidIFileOperation;
            var createHr = CoCreateInstance(ref clsid, IntPtr.Zero, ClsCtxServer, ref iid, out fileOp);
            if (createHr == CoENotInitialized)
            {
                coInitHr = CoInitializeEx(IntPtr.Zero, CoInitApartmentThreaded);
                shouldUninitialize = shouldUninitialize || coInitHr is SOk or SFalse;
                if (coInitHr >= 0)
                {
                    createHr = CoCreateInstance(ref clsid, IntPtr.Zero, ClsCtxServer, ref iid, out fileOp);
                }
            }

            if (createHr < 0 || fileOp is null)
            {
                foreach (var path in originalPaths)
                {
                    errors.Add($"{path}: Failed to create IFileOperation (HRESULT 0x{createHr:X8}).");
                }

                return new SmartCleanupDeleteResult(0, Array.Empty<string>(), errors.ToArray());
            }

            fileOp.SetOperationFlags(RecycleFlags);

            foreach (var originalPath in originalPaths)
            {
                var shellPath = NormalizeForShell(originalPath);
                if (!TryCreateShellItem(shellPath, out var shellItem, out var itemHr) || shellItem is null)
                {
                    errors.Add($"{originalPath}: SHCreateItemFromParsingName failed with HRESULT 0x{itemHr:X8}.");
                    continue;
                }

                var sink = new ItemDeleteProgressSink(originalPath);
                try
                {
                    fileOp.DeleteItem(shellItem, sink);
                    queuedItems.Add(new QueuedDeleteItem(originalPath, shellItem, sink));
                }
                catch (COMException ex)
                {
                    ReleaseComObjectSafe(shellItem);
                    errors.Add($"{originalPath}: IFileOperation.DeleteItem failed with HRESULT 0x{ex.HResult:X8}.");
                }
            }

            if (queuedItems.Count == 0)
            {
                return new SmartCleanupDeleteResult(0, Array.Empty<string>(), errors.ToArray());
            }

            var performHr = fileOp.PerformOperations();
            var anyAborted = false;
            try
            {
                fileOp.GetAnyOperationsAborted(out anyAborted);
            }
            catch (COMException)
            {
                // Ignore query failure; per-item PostDeleteItem results remain authoritative.
            }

            foreach (var item in queuedItems)
            {
                if (item.Sink.PostDeleteCalled)
                {
                    if (item.Sink.DeleteHResult >= 0)
                    {
                        deleted.Add(item.OriginalPath);
                    }
                    else
                    {
                        errors.Add($"{item.OriginalPath}: Recycle Bin deletion failed with HRESULT 0x{item.Sink.DeleteHResult:X8}.");
                    }
                }
                else if (performHr < 0)
                {
                    errors.Add($"{item.OriginalPath}: IFileOperation.PerformOperations failed with HRESULT 0x{performHr:X8}.");
                }
                else if (anyAborted)
                {
                    errors.Add($"{item.OriginalPath}: Recycle Bin operation was aborted before deleting this file.");
                }
                else
                {
                    errors.Add($"{item.OriginalPath}: Recycle Bin operation did not confirm deletion for this file.");
                }
            }

            return new SmartCleanupDeleteResult(deleted.Count, deleted.ToArray(), errors.ToArray());
        }
        catch (COMException ex)
        {
            foreach (var item in queuedItems)
            {
                if (item.Sink.PostDeleteCalled && item.Sink.DeleteHResult >= 0)
                {
                    if (!deleted.Contains(item.OriginalPath))
                    {
                        deleted.Add(item.OriginalPath);
                    }
                }
                else
                {
                    errors.Add($"{item.OriginalPath}: Recycle Bin COM error 0x{ex.HResult:X8} ({ex.Message}).");
                }
            }

            if (queuedItems.Count == 0 && errors.Count == 0)
            {
                foreach (var path in originalPaths)
                {
                    errors.Add($"{path}: Recycle Bin COM error 0x{ex.HResult:X8} ({ex.Message}).");
                }
            }

            return new SmartCleanupDeleteResult(deleted.Count, deleted.ToArray(), errors.ToArray());
        }
        finally
        {
            foreach (var item in queuedItems)
            {
                ReleaseComObjectSafe(item.ShellItem);
            }

            ReleaseComObjectSafe(fileOp);

            if (shouldUninitialize)
            {
                CoUninitialize();
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool TryCreateShellItem(string normalizedPath, out IShellItem? shellItem, out int hr)
    {
        var iid = IidIShellItem;
        hr = SHCreateItemFromParsingName(normalizedPath, IntPtr.Zero, ref iid, out shellItem);
        if (hr >= 0 && shellItem is not null)
        {
            return true;
        }

        // Retry with \\?\ extended-length prefix for long local paths (> MAX_PATH).
        if (!normalizedPath.StartsWith(ExtendedPathPrefix, StringComparison.Ordinal) &&
            normalizedPath.Length >= 248)
        {
            var extendedPath = ExtendedPathPrefix + normalizedPath;
            hr = SHCreateItemFromParsingName(extendedPath, IntPtr.Zero, ref iid, out shellItem);
            if (hr >= 0 && shellItem is not null)
            {
                return true;
            }
        }

        shellItem = null;
        return false;
    }

    [SupportedOSPlatform("windows")]
    private static void ReleaseComObjectSafe(object? comObject)
    {
        if (comObject is not null && Marshal.IsComObject(comObject))
        {
            try
            {
                Marshal.ReleaseComObject(comObject);
            }
            catch
            {
                // Best effort release.
            }
        }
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
