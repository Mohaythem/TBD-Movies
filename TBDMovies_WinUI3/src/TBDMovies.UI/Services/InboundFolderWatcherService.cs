using System.Diagnostics;
using TBDMovies.Application.Contracts;
using TBDMovies.Application.Dto;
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
/// downloading or write-locked, and auto-imports confident TMDB matches without requiring AddMediaPage.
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

    private FileSystemWatcher? _watcher;
    private CancellationTokenSource? _lifecycleCts;
    private CancellationTokenSource? _pendingScanCts;
    private string? _watchedFolder;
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
                return !_disposed && _enabled && _watcher is not null;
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

    public void Configure(string? folderPath, bool enabled, bool triggerInitialScan = true)
    {
        var normalizedFolder = string.IsNullOrWhiteSpace(folderPath) ? null : folderPath.Trim();

        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            if (_enabled == enabled
                && string.Equals(_watchedFolder, normalizedFolder, StringComparison.OrdinalIgnoreCase)
                && (!enabled || _watcher is not null))
            {
                return;
            }

            StopWatcherLocked();
            _enabled = enabled;
            _watchedFolder = normalizedFolder;

            if (!enabled || string.IsNullOrWhiteSpace(normalizedFolder) || !Path.IsPathRooted(normalizedFolder))
            {
                return;
            }

            _lifecycleCts = new CancellationTokenSource();
            try
            {
                var watcher = new FileSystemWatcher(normalizedFolder)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    EnableRaisingEvents = true,
                };
                watcher.Created += OnFileSystemChanged;
                watcher.Changed += OnFileSystemChanged;
                watcher.Renamed += OnFileSystemRenamed;
                watcher.Error += OnWatcherError;
                _watcher = watcher;
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[InboundWatcher] Failed to start FileSystemWatcher: {ex.Message}");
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
        string? folder;
        bool enabled;
        CancellationToken lifecycleToken;

        lock (_stateLock)
        {
            if (_disposed)
            {
                return new InboundScanResult(false, 0, 0, 0);
            }

            folder = _watchedFolder;
            enabled = _enabled;
            CancelPendingScanLocked();
            lifecycleToken = _lifecycleCts?.Token ?? CancellationToken.None;
        }

        if (!enabled || string.IsNullOrWhiteSpace(folder))
        {
            return new InboundScanResult(false, 0, 0, 0);
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifecycleToken);
        var token = linkedCts.Token;

        await _scanGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (token.IsCancellationRequested || !_directoryExists(folder))
            {
                return new InboundScanResult(false, 0, 0, 0);
            }

            var ignoredPaths = _getIgnoredPaths();
            var session = await Task.Run(() => _import.PrepareImportReview(
                folder,
                recursive: true,
                progress: null,
                isCancelled: () => token.IsCancellationRequested), token).ConfigureAwait(false);

            var eligible = new List<DiscoveredMedia>();
            var lockedSkipped = 0;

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

                if (_isIncomplete(item.Path))
                {
                    lockedSkipped++;
                    continue;
                }

                var normalizedPath = NormalizePathSafe(item.Path);
                if (ignoredPaths.Contains(normalizedPath) || _import.IsMediaFileRegistered(item.Path))
                {
                    continue;
                }

                eligible.Add(item);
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
                    if (!_disposed && _enabled && _watcher is not null)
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
                ScanCompleted?.Invoke(this, result);
            }

            return result;
        }
        catch (OperationCanceledException)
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
            _scanGate.Release();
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

    private void StopWatcherLocked()
    {
        CancelPendingScanLocked();

        if (_watcher is not null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Created -= OnFileSystemChanged;
            _watcher.Changed -= OnFileSystemChanged;
            _watcher.Renamed -= OnFileSystemRenamed;
            _watcher.Error -= OnWatcherError;
            _watcher.Dispose();
            _watcher = null;
        }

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

        _scanGate.Dispose();
    }
}
