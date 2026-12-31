using System.Diagnostics;
using TBDMovies.Application.Contracts;
using TBDMovies.Application.Diagnostics;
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
    // Audit 2026-12-28 H4: consecutive locked-file retries back off instead of
    // rescanning every watched root every _retryDelay forever.
    private int _lockedRetryAttempt;
    // Audit 2026-12-28 M5(a): when the current debounce chain started, so a
    // continuously-written file cannot postpone a scan indefinitely.
    private DateTimeOffset? _debounceChainStartedUtc;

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
            _lockedRetryAttempt = 0;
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

    public Task<InboundScanResult> TriggerScanAsync(CancellationToken cancellationToken, bool raiseEvent) =>
        TriggerScanAsync(cancellationToken, raiseEvent, cancelPendingScan: true);

    private async Task<InboundScanResult> TriggerScanAsync(
        CancellationToken cancellationToken,
        bool raiseEvent,
        bool cancelPendingScan)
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
            // Audit 2026-12-28 M5(b): only cancel a pending debounce/retry once
            // this trigger is known to actually scan; an early return below
            // must not silently drop the scheduled scan.
            if (cancelPendingScan && enabled && folders.Count > 0)
            {
                CancelPendingScanLocked();
            }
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

            // Audit 2026-12-31 28-S7: fail closed. If the ignored-paths read
            // throws, the scan aborts via the catch below (error result, no
            // import) instead of treating every excluded file as eligible.
            // The production delegate must therefore be a throwing read
            // (ReadOrThrow-based), never a swallow-to-empty one: with a
            // swallowing delegate this fail-closed path can never trigger
            // and a transient settings-read failure auto-imports excluded
            // files.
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

            // Audit 2026-12-28 H3: eligibility was decided from a snapshot taken
            // before the (potentially long) discovery + per-item metadata loop.
            // Re-check ignored/registered/incomplete immediately before importing
            // so a file the user excluded in the meantime is never auto-imported.
            if (confidentSelections.Count > 0)
            {
                // 28-S7: same fail-closed rule for the pre-import re-check;
                // a throw here aborts before ImportSelectedAsync runs.
                var freshIgnoredPaths = _getIgnoredPaths();
                var stillEligible = new List<ImportSelection>(confidentSelections.Count);
                foreach (var selection in confidentSelections)
                {
                    if (freshIgnoredPaths.Contains(NormalizePathSafe(selection.Item.Path))
                        || _import.IsMediaFileRegistered(selection.Item.Path))
                    {
                        continue;
                    }

                    if (_isIncomplete(selection.Item.Path))
                    {
                        lockedSkipped++;
                        continue;
                    }

                    stillEligible.Add(selection);
                }
                confidentSelections = stillEligible;
            }

            var importedCount = 0;
            if (confidentSelections.Count > 0 && !token.IsCancellationRequested)
            {
                // Audit 2026-12-28 H5: the import batch runs on the caller's token
                // only, not the watcher lifecycle token. Reconfiguring the watcher
                // (any folder/settings change) or disposing it must not abort a
                // batch mid-move and silently discard its result; discovery and
                // metadata preview above remain lifecycle-cancellable. Scheduled
                // scans pass CancellationToken.None as the caller token (see
                // ScheduleScanLocked), so their imports run to completion and the
                // ScanCompleted result below is still reported. Shutdown waits
                // for the scan gate (WaitForIdle) before tearing services down.
                var batchResult = await _import.ImportSelectedAsync(confidentSelections, cancellationToken).ConfigureAwait(false);
                importedCount = batchResult.AddedCount;
            }

            // Audit 2026-12-28 H4: exponential backoff (capped) for locked-file
            // retries; a clean scan resets the attempt count.
            lock (_stateLock)
            {
                if (lockedSkipped == 0)
                {
                    _lockedRetryAttempt = 0;
                }
                else if (!token.IsCancellationRequested && !_disposed && _enabled && _watchers.Count > 0)
                {
                    var retryDelay = ComputeLockedRetryDelay(_retryDelay, _lockedRetryAttempt);
                    _lockedRetryAttempt++;
                    ScheduleScanLocked(retryDelay);
                }
            }

            var result = new InboundScanResult(
                Scanned: true,
                ImportedCount: importedCount,
                LockedSkippedCount: lockedSkipped,
                NeedsReviewCount: needsReviewCount);

            if (raiseEvent && (importedCount > 0 || lockedSkipped > 0 || needsReviewCount > 0))
            {
                RaiseScanCompleted(result);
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
            AppDiagnosticsLog.RecordError("InboundWatcher.Scan", ex);
            // Audit 2026-12-31 B-M3: raise for failures too. The counts are
            // all zero on an error result, so the success-path gate above
            // never fired and Home's error summary was dead code for
            // background scans — auto-scan could fail every time silently.
            if (raiseEvent)
            {
                RaiseScanCompleted(result);
            }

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

    private void RaiseScanCompleted(InboundScanResult result)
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

    /// <summary>
    /// Audit 2026-12-28 H4: locked-file retry delay doubles per consecutive
    /// locked scan, capped at 10 minutes, so one permanently locked file
    /// cannot force a full recursive rescan of every root every 15 s forever.
    /// A watcher event (the file being released/changed) still scans promptly.
    /// </summary>
    internal static TimeSpan ComputeLockedRetryDelay(TimeSpan baseDelay, int attempt)
    {
        var cap = TimeSpan.FromMinutes(10);
        var shift = Math.Clamp(attempt, 0, 6);
        var scaled = TimeSpan.FromTicks(baseDelay.Ticks * (1L << shift));
        return scaled > cap ? cap : scaled;
    }

    /// <summary>
    /// Audit 2026-12-28 H1 (narrow): bounded wait for an in-flight scan/import
    /// to finish, used by shutdown before services are disposed. Returns true
    /// when idle. Never starts a scan; safe to call after Dispose.
    /// </summary>
    public bool WaitForIdle(TimeSpan timeout)
    {
        try
        {
            if (!_scanGate.Wait(timeout))
            {
                return false;
            }

            _scanGate.Release();
            return true;
        }
        catch (ObjectDisposedException)
        {
            return true;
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
        // Audit 2026-12-28 M4: a buffer overflow means events were dropped;
        // schedule a scan so the missed files are still picked up instead of
        // waiting for some unrelated future event.
        lock (_stateLock)
        {
            if (_disposed || !_enabled)
            {
                return;
            }

            ScheduleScanLocked(_debounceDelay);
        }
    }

    private void ScheduleScanLocked(TimeSpan delay)
    {
        CancelPendingScanLocked();
        if (_lifecycleCts is null || _lifecycleCts.IsCancellationRequested)
        {
            return;
        }

        // Audit 2026-12-28 M5(a): cap the total debounce chain at 15 s. Every
        // event resets the short debounce, but a file written continuously
        // must not starve scanning of already-complete files indefinitely.
        // Only debounce-length delays take part; longer locked-retry delays
        // (H4) are left alone and reset the chain.
        if (delay <= _debounceDelay)
        {
            var now = DateTimeOffset.UtcNow;
            _debounceChainStartedUtc ??= now;
            var maxWait = TimeSpan.FromSeconds(15);
            var elapsed = now - _debounceChainStartedUtc.Value;
            if (elapsed + delay > maxWait)
            {
                delay = elapsed >= maxWait ? TimeSpan.Zero : maxWait - elapsed;
            }
        }
        else
        {
            _debounceChainStartedUtc = null;
        }

        var pendingCts = CancellationTokenSource.CreateLinkedTokenSource(_lifecycleCts.Token);
        _pendingScanCts = pendingCts;
        var delayToken = pendingCts.Token;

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
                lock (_stateLock)
                {
                    _debounceChainStartedUtc = null;
                }

                // Audit 2026-12-28 H5/M5(c): pass no caller token (the scan
                // still observes the lifecycle token captured at its start for
                // discovery/preview, but an import batch is not aborted by a
                // reconfigure), and do not cancel a pending scan scheduled by
                // an event that landed after this one fired.
                await TriggerScanAsync(CancellationToken.None, raiseEvent: true, cancelPendingScan: false).ConfigureAwait(false);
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
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(folder)
            {
                IncludeSubdirectories = true,
                // Audit 2026-12-28 M4: default 8 KB overflows on a bulk copy
                // into a watched root, silently dropping events.
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            };
            // Audit 2026-12-31 A-L4/D-L4: subscribe before enabling (events
            // in the enable-then-subscribe window were lost), and dispose
            // the watcher if enabling throws (it was never added to
            // _watchers, so its OS handle leaked until finalization).
            watcher.Created += OnFileSystemChanged;
            watcher.Changed += OnFileSystemChanged;
            watcher.Deleted += OnFileSystemChanged;
            watcher.Renamed += OnFileSystemRenamed;
            watcher.Error += OnWatcherError;
            watcher.EnableRaisingEvents = true;
            _watchers.Add(watcher);
        }
        catch (Exception ex)
        {
            watcher?.Dispose();
            Trace.WriteLine($"[InboundWatcher] Failed to start FileSystemWatcher for '{folder}': {ex.Message}");
            // Audit 2026-12-31 B-M3: was Trace-only (nowhere); auto-scan
            // could be silently dead for the whole session while Settings
            // showed it enabled.
            AppDiagnosticsLog.RecordError("InboundWatcher.StartWatcher", ex);
        }
    }

    private void StopWatcherLocked()
    {
        CancelPendingScanLocked();
        _debounceChainStartedUtc = null;

        foreach (var watcher in _watchers)
        {
            watcher.EnableRaisingEvents = false;
            watcher.Created -= OnFileSystemChanged;
            watcher.Changed -= OnFileSystemChanged;
            watcher.Deleted -= OnFileSystemChanged;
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
