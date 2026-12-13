using System.Diagnostics;
using TBDMovies.Application.Contracts;
using TBDMovies.Application.Dto;
using TBDMovies.Domain.Core.Safety;
using TBDMovies.Domain.Media.Discovery;
using TBDMovies.Domain.Media.Matcher;
using TBDMovies.FileSystem.Inspection;

namespace TBDMovies.UI.Services;

public sealed record InboundScanResult(
    bool Scanned,
    int ImportedCount,
    int LockedSkippedCount,
    int NeedsReviewCount,
    string? ErrorMessage = null);

/// <summary>
/// Watches the configured inbound downloads folder in the background, defers files that are still
/// downloading or write-locked, and auto-imports confident TMDB matches in the background.
/// </summary>
public sealed class InboundMonitorService : IDisposable
{
    private readonly IImportUiActions _import;
    private readonly Func<string, bool> _isIncomplete;
    private readonly Func<IReadOnlySet<string>> _getIgnoredPaths;
    private readonly Func<string, bool> _directoryExists;
    private readonly TimeSpan _debounceDelay;
    private readonly TimeSpan _retryDelay;
    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _scanGate = new(1, 1);

    private readonly List<FileSystemWatcher> _watchers = [];
    private CancellationTokenSource? _lifecycleCts;
    private CancellationTokenSource? _pendingScanCts;
    private string? _watchedFolder;
    private List<string> _watchedFolders = [];
    private bool _enabled;
    private bool _disposed;

    public event EventHandler<InboundScanResult>? ScanCompleted;

    public InboundMonitorService(
        IImportUiActions import,
        Func<string, bool>? isIncomplete = null,
        Func<IReadOnlySet<string>>? getIgnoredPaths = null,
        Func<string, bool>? directoryExists = null,
        TimeSpan? debounceDelay = null,
        TimeSpan? retryDelay = null)
    {
        _import = import ?? throw new ArgumentNullException(nameof(import));
        _isIncomplete = isIncomplete ?? (path => FileLockGuard.Shared.IsIncomplete(path));
        _getIgnoredPaths = getIgnoredPaths ?? (() => new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        _directoryExists = directoryExists ?? (path => NetworkReadGuard.Shared.Execute(
            path,
            () => Directory.Exists(path),
            unavailable: () => false));
        _debounceDelay = debounceDelay ?? TimeSpan.FromSeconds(3);
        _retryDelay = retryDelay ?? TimeSpan.FromSeconds(15);
    }

    public bool IsWatching
    {
        get
        {
            lock (_stateLock)
            {
                return !_disposed && _enabled && _watchers.Count > 0;
            }
        }
    }

    public string? WatchedFolder
    {
        get
        {
            lock (_stateLock)
            {
                return _watchedFolder;
            }
        }
    }

    public void Configure(
        string? folderPath,
        bool enabled,
        bool triggerInitialScan = true,
        IReadOnlyList<string>? additionalFolders = null)
    {
        var normalizedFolder = string.IsNullOrWhiteSpace(folderPath) ? null : folderPath.Trim();
        var nextFolders = BuildWatchedFolderList(normalizedFolder, additionalFolders);

        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            if (_enabled == enabled
                && string.Equals(_watchedFolder, normalizedFolder, StringComparison.OrdinalIgnoreCase)
                && FolderListsEqual(_watchedFolders, nextFolders)
                && (!enabled || _watchers.Count > 0 || nextFolders.Count == 0))
            {
                return;
            }

            StopWatcherLocked();
            _enabled = enabled;
            _watchedFolder = normalizedFolder;
            _watchedFolders = nextFolders;

            if (!enabled || nextFolders.Count == 0)
            {
                return;
            }

            _lifecycleCts = new CancellationTokenSource();
            foreach (var folder in nextFolders)
            {
                TryStartWatcherLocked(folder);
            }

            if (_watchers.Count == 0)
            {
                StopWatcherLocked();
                return;
            }

            if (triggerInitialScan)
            {
                ScheduleScanLocked(TimeSpan.FromMilliseconds(250));
            }
        }
    }

    public Task<InboundScanResult> TriggerScanAsync(CancellationToken cancellationToken = default) =>
        TriggerScanAsync(cancellationToken, raiseEvent: true);

    public async Task<InboundScanResult> TriggerScanAsync(CancellationToken cancellationToken, bool raiseEvent)
    {
        List<string> folders;
        bool enabled;
        CancellationToken lifecycleToken;

        lock (_stateLock)
        {
            if (_disposed)
            {
                return new InboundScanResult(false, 0, 0, 0);
            }

            folders = _watchedFolders.ToList();
            enabled = _enabled;
            CancelPendingScanLocked();
            lifecycleToken = _lifecycleCts?.Token ?? CancellationToken.None;
        }

        if (!enabled || folders.Count == 0)
        {
            return new InboundScanResult(false, 0, 0, 0);
        }

        CancellationTokenSource? linkedCts = null;
        var gateEntered = false;
        try
        {
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifecycleToken);
            var token = linkedCts.Token;

            await _scanGate.WaitAsync(token).ConfigureAwait(false);
            gateEntered = true;

            var existingFolders = folders.Where(f => !token.IsCancellationRequested && _directoryExists(f)).ToList();
            if (token.IsCancellationRequested || existingFolders.Count == 0)
            {
                return new InboundScanResult(false, 0, 0, 0);
            }

            var ignoredPaths = _getIgnoredPaths();
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var eligible = new List<DiscoveredMedia>();
            var lockedSkipped = 0;

            foreach (var folder in existingFolders)
            {
                if (token.IsCancellationRequested)
                {
                    return new InboundScanResult(false, 0, lockedSkipped, 0);
                }

                var session = await Task.Run(() => _import.PrepareImportReview(
                    folder,
                    recursive: true,
                    progress: null,
                    isCancelled: () => token.IsCancellationRequested), token).ConfigureAwait(false);

                foreach (var item in session.Items)
                {
                    if (token.IsCancellationRequested)
                    {
                        return new InboundScanResult(false, 0, lockedSkipped, 0);
                    }

                    if (item.Classification == DiscoveryClassification.Error)
                    {
                        continue;
                    }

                    var normalizedPath = NormalizePathSafe(item.Path);
                    if (!seenPaths.Add(normalizedPath))
                    {
                        continue;
                    }

                    if (_isIncomplete(item.Path))
                    {
                        lockedSkipped++;
                        continue;
                    }

                    if (ignoredPaths.Contains(normalizedPath) || _import.IsMediaFileRegistered(item.Path))
                    {
                        continue;
                    }

                    eligible.Add(item);
                }
            }

            var confidentSelections = new List<ImportSelection>();
            var needsReviewCount = 0;

            foreach (var item in eligible)
            {
                if (token.IsCancellationRequested)
                {
                    break;
                }

                var preview = await _import.PreviewMetadataAsync(item, token).ConfigureAwait(false);
                if (preview.Status == ImportItemStatus.AlreadyInLibrary)
                {
                    continue;
                }

                if (preview.Status == ImportItemStatus.Matched && preview.MatchStatus == MatchStatus.Matched)
                {
                    confidentSelections.Add(new ImportSelection(
                        item,
                        preview,
                        ExistingShowId: null,
                        OriginalLocalTitle: null,
                        IsExcluded: false,
                        LocalOnly: false));
                }
                else
                {
                    needsReviewCount++;
                }
            }

            var importedCount = 0;
            if (confidentSelections.Count > 0 && !token.IsCancellationRequested)
            {
                var batchResult = await _import.ImportSelectedAsync(confidentSelections, token).ConfigureAwait(false);
                importedCount = batchResult.AddedCount;
            }

            if (lockedSkipped > 0 && !token.IsCancellationRequested)
            {
                lock (_stateLock)
                {
                    if (!_disposed && _enabled && _watchers.Count > 0)
                    {
                        ScheduleScanLocked(_retryDelay);
                    }
                }
            }

            var result = new InboundScanResult(
                Scanned: true,
                ImportedCount: importedCount,
                LockedSkippedCount: lockedSkipped,
                NeedsReviewCount: needsReviewCount);

            if (raiseEvent && (importedCount > 0 || lockedSkipped > 0 || needsReviewCount > 0))
            {
                try
                {
                    ScanCompleted?.Invoke(this, result);
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"[InboundWatcher] ScanCompleted handler failed: {ex.Message}");
                }
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            return new InboundScanResult(false, 0, 0, 0);
        }
        catch (ObjectDisposedException)
        {
            return new InboundScanResult(false, 0, 0, 0);
        }
        catch (Exception ex)
        {
            var result = new InboundScanResult(false, 0, 0, 0, ex.Message);
            Trace.WriteLine($"[InboundWatcher] Scan failed: {ex.Message}");
            return result;
        }
        finally
        {
            if (gateEntered)
            {
                try
                {
                    _scanGate.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            linkedCts?.Dispose();
        }
    }

    private void OnFileSystemChanged(object sender, FileSystemEventArgs e)
    {
        lock (_stateLock)
        {
            if (_disposed || !_enabled)
            {
                return;
            }

            ScheduleScanLocked(_debounceDelay);
        }
    }

    private void OnFileSystemRenamed(object sender, RenamedEventArgs e)
    {
        lock (_stateLock)
        {
            if (_disposed || !_enabled)
            {
                return;
            }

            ScheduleScanLocked(_debounceDelay);
        }
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        Trace.WriteLine($"[InboundWatcher] Watcher error: {e.GetException().Message}");
    }

    private void ScheduleScanLocked(TimeSpan delay)
    {
        CancelPendingScanLocked();
        if (_lifecycleCts is null || _lifecycleCts.IsCancellationRequested)
        {
            return;
        }

        var pendingCts = CancellationTokenSource.CreateLinkedTokenSource(_lifecycleCts.Token);
        _pendingScanCts = pendingCts;
        var delayToken = pendingCts.Token;
        var lifecycleToken = _lifecycleCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, delayToken).ConfigureAwait(false);
                lock (_stateLock)
                {
                    if (_disposed || delayToken.IsCancellationRequested)
                    {
                        return;
                    }

                    if (ReferenceEquals(_pendingScanCts, pendingCts))
                    {
                        _pendingScanCts = null;
                    }
                }

                pendingCts.Dispose();
                await TriggerScanAsync(lifecycleToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Replaced by newer event or stopped.
            }
            catch (ObjectDisposedException)
            {
                // Disposed while unwinding.
            }
        }, CancellationToken.None);
    }

    private void CancelPendingScanLocked()
    {
        try
        {
            _pendingScanCts?.Cancel();
        }
        catch
        {
        }
        _pendingScanCts?.Dispose();
        _pendingScanCts = null;
    }

    private static List<string> BuildWatchedFolderList(string? primaryFolder, IReadOnlyList<string>? additionalFolders)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            var trimmed = raw.Trim();
            if (!Path.IsPathFullyQualified(trimmed)) return;
            if (PathSafetyGuards.IsReparsePoint(trimmed)) return;
            if (seen.Add(trimmed))
            {
                result.Add(trimmed);
            }
        }

        TryAdd(primaryFolder);
        if (additionalFolders is not null)
        {
            foreach (var folder in additionalFolders)
            {
                TryAdd(folder);
            }
        }

        return result;
    }

    private static bool FolderListsEqual(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        if (left.Count != right.Count) return false;
        for (var i = 0; i < left.Count; i++)
        {
            if (!string.Equals(left[i], right[i], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return true;
    }

    private void TryStartWatcherLocked(string folder)
    {
        try
        {
            var watcher = new FileSystemWatcher(folder)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                EnableRaisingEvents = true,
            };
            watcher.Created += OnFileSystemChanged;
            watcher.Changed += OnFileSystemChanged;
            watcher.Renamed += OnFileSystemRenamed;
            watcher.Error += OnWatcherError;
            _watchers.Add(watcher);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[InboundWatcher] Failed to start FileSystemWatcher for '{folder}': {ex.Message}");
        }
    }

    private void StopWatcherLocked()
    {
        CancelPendingScanLocked();

        foreach (var watcher in _watchers)
        {
            watcher.EnableRaisingEvents = false;
            watcher.Created -= OnFileSystemChanged;
            watcher.Changed -= OnFileSystemChanged;
            watcher.Renamed -= OnFileSystemRenamed;
            watcher.Error -= OnWatcherError;
            watcher.Dispose();
        }
        _watchers.Clear();

        try
        {
            _lifecycleCts?.Cancel();
        }
        catch
        {
        }
        _lifecycleCts?.Dispose();
        _lifecycleCts = null;
    }

    private static string NormalizePathSafe(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
    }

    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _enabled = false;
            StopWatcherLocked();
        }
    }
}
