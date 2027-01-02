using System;
using System.IO;
using Xunit;

namespace TBDMovies.Tests.Application;

/// <summary>
/// Slice 2 guards for the 2026-12-28 audit (MainWindow/App/AppServices/
/// InboundWatcher/AppSettingsStore): H2 legacy-folder move race + silent
/// startup death, H3 stale ignored-paths snapshot, H4 locked-file rescan
/// backoff, H5 reconfigure cancelling an import batch, the narrow H1/H6
/// parts, and the clearly-safe Mediums M1/M3/M4/M5/M7/M8/M9/M10/M13/M15/M16
/// (+ L9/L10). The UI project cannot be referenced from the test project
/// (WinUI), so — following the Audit20261227Slice1 pattern — these pin the
/// safety properties in the UI sources, with ordering assertions where the
/// bug was an ordering bug.
/// </summary>
public sealed class Audit20261228Slice2Tests
{
    private static string UiDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "src", "TBDMovies.UI");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate src/TBDMovies.UI from the test output directory.");
    }

    // Line endings normalized to \n so multiline source pins behave the
    // same on CRLF and LF checkouts (audit 2026-12-30 M4).
    private static string UiSource(params string[] parts) =>
        File.ReadAllText(Path.Combine(UiDirectory(), Path.Combine(parts))).Replace("\r\n", "\n");

    private static string Slice(string source, string startMarker, string endMarker)
    {
        var start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Marker not found: {startMarker}");
        var end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(end > start, $"End marker not found after {startMarker}: {endMarker}");
        return source.Substring(start, end - start);
    }

    private static void AssertOrder(string slice, string first, string second)
    {
        var firstIndex = slice.IndexOf(first, StringComparison.Ordinal);
        var secondIndex = slice.IndexOf(second, StringComparison.Ordinal);
        Assert.True(firstIndex >= 0, $"Not found: {first}");
        Assert.True(secondIndex >= 0, $"Not found: {second}");
        Assert.True(firstIndex < secondIndex, $"Expected '{first}' before '{second}'.");
    }

    // H2(a): legacy move serialized cross-process, never recursive-delete.
    [Fact]
    public void Legacy_data_folder_move_is_mutex_serialized_and_never_recursive_deletes()
    {
        var appServices = UiSource("Services", "AppServices.cs");
        var resolve = Slice(appServices, "private static string ResolveDataFolder()", "public static ILibraryUiActions Library");

        Assert.Contains("TBDMovies_DataFolderMigration", resolve, StringComparison.Ordinal);
        Assert.Contains("migrationMutex.WaitOne", resolve, StringComparison.Ordinal);
        Assert.DoesNotContain("Directory.Delete(targetFolder, recursive: true)", resolve, StringComparison.Ordinal);
        Assert.Contains("Directory.Delete(targetFolder, recursive: false)", resolve, StringComparison.Ordinal);
        // Emptiness re-checked at delete time, after the mutex is taken.
        AssertOrder(resolve, "migrationMutex.WaitOne", "Directory.GetFileSystemEntries(targetFolder).Length != 0");
        AssertOrder(resolve, "Directory.GetFileSystemEntries(targetFolder).Length != 0", "Directory.Delete(targetFolder, recursive: false)");
    }

    // H2(b): claim path failures reach the startup-failure window.
    [Fact]
    public void Single_instance_claim_failure_shows_startup_failure_window()
    {
        var app = UiSource("App.xaml.cs");
        var launched = Slice(app, "protected override async void OnLaunched", "private void ShowStartupFailureWindow()");

        AssertOrder(launched, "try", "AppServices.TryClaimSingleInstance()");
        Assert.Contains("catch (Exception claimError)", launched, StringComparison.Ordinal);
        AssertOrder(launched, "catch (Exception claimError)", "ShowStartupFailureWindow()");
    }

    // H3: ignored/registered/incomplete re-checked immediately before import.
    [Fact]
    public void Inbound_import_rechecks_ignored_paths_immediately_before_importing()
    {
        var watcher = UiSource("Services", "InboundFolderWatcherService.cs");
        var scan = Slice(watcher, "private async Task<InboundScanResult> TriggerScanAsync(", "internal static TimeSpan ComputeLockedRetryDelay");

        Assert.Contains("var freshIgnoredPaths = _getIgnoredPaths();", scan, StringComparison.Ordinal);
        AssertOrder(scan, "var freshIgnoredPaths = _getIgnoredPaths();", "_import.ImportSelectedAsync");
        Assert.Contains("freshIgnoredPaths.Contains(NormalizePathSafe(selection.Item.Path))", scan, StringComparison.Ordinal);
        Assert.Contains("_import.IsMediaFileRegistered(selection.Item.Path)", scan, StringComparison.Ordinal);
    }

    // H4: locked retries back off exponentially with a cap and reset when clean.
    [Fact]
    public void Locked_file_retry_backs_off_with_cap_and_resets()
    {
        var watcher = UiSource("Services", "InboundFolderWatcherService.cs");

        var delay = Slice(watcher, "internal static TimeSpan ComputeLockedRetryDelay", "public bool WaitForIdle");
        Assert.Contains("TimeSpan.FromMinutes(10)", delay, StringComparison.Ordinal);
        Assert.Contains("Math.Clamp(attempt, 0, 6)", delay, StringComparison.Ordinal);

        var scan = Slice(watcher, "private async Task<InboundScanResult> TriggerScanAsync(", "internal static TimeSpan ComputeLockedRetryDelay");
        Assert.Contains("ComputeLockedRetryDelay(_retryDelay, _lockedRetryAttempt)", scan, StringComparison.Ordinal);
        Assert.Contains("_lockedRetryAttempt = 0;", scan, StringComparison.Ordinal);
        Assert.DoesNotContain("ScheduleScanLocked(_retryDelay)", scan, StringComparison.Ordinal);
    }

    // H5: import batch not bound to the watcher lifecycle token.
    [Fact]
    public void Import_batch_survives_watcher_reconfigure()
    {
        var watcher = UiSource("Services", "InboundFolderWatcherService.cs");
        var scan = Slice(watcher, "private async Task<InboundScanResult> TriggerScanAsync(", "internal static TimeSpan ComputeLockedRetryDelay");

        Assert.Contains("_import.ImportSelectedAsync(confidentSelections, cancellationToken)", scan, StringComparison.Ordinal);
        Assert.DoesNotContain("_import.ImportSelectedAsync(confidentSelections, token)", scan, StringComparison.Ordinal);
        // Scheduled scans pass no caller token, so their imports complete.
        Assert.Contains("TriggerScanAsync(CancellationToken.None, raiseEvent: true, cancelPendingScan: false)", watcher, StringComparison.Ordinal);
    }

    // H1 narrow: shutdown drains import + maintenance (bounded) before
    // teardown, and queued maintenance refuses to run after shutdown begins.
    [Fact]
    public void Shutdown_waits_for_import_and_maintenance_before_teardown()
    {
        var appServices = UiSource("Services", "AppServices.cs");
        var shutdown = Slice(appServices, "public static void Shutdown()", "private static void SafeDispose");

        AssertOrder(shutdown, "_closed = true;", "watcherToDrain.WaitForIdle(TimeSpan.FromSeconds(60))");
        AssertOrder(shutdown, "watcherToDrain.WaitForIdle", "DbMaintenanceGate.Wait(TimeSpan.FromSeconds(120))");
        AssertOrder(shutdown, "DbMaintenanceGate.Wait", "lock (Gate)");
        AssertOrder(shutdown, "lock (Gate)", "SafeDispose(_instanceGuard)");
        // Review must-fix: single-owner claim (concurrent callers wait for
        // teardown) and an off-UI-thread async form; waits not shortened.
        Assert.Contains("Interlocked.Exchange(ref _shutdownClaimed, 1)", shutdown, StringComparison.Ordinal);
        Assert.Contains("ShutdownCompleted.Wait();", shutdown, StringComparison.Ordinal);
        Assert.Contains("public static Task ShutdownAsync() => Task.Run(Shutdown);", shutdown, StringComparison.Ordinal);

        var gate = Slice(appServices, "private static T WithDbMaintenanceGate<T>", "public static string CreateDatabaseBackup");
        Assert.Contains("if (_closed)", gate, StringComparison.Ordinal);
    }

    // H6 narrow: Require fast path once initialized / when closed.
    [Fact]
    public void Require_does_not_reenter_initialize_once_initialized()
    {
        var appServices = UiSource("Services", "AppServices.cs");
        var require = Slice(appServices, "private static T Require<T>(ref T? service)", "\n}");

        AssertOrder(require, "if (_initialized && existing is not null)", "Initialize();");
        AssertOrder(require, "if (_closed)", "Initialize();");
    }

    // M1: configure failure isolated; _initialized reset on failure; notify guarded.
    [Fact]
    public void Initialize_failure_does_not_poison_retry()
    {
        var appServices = UiSource("Services", "AppServices.cs");
        var initialize = Slice(appServices, "public static void Initialize()", "public static void Shutdown()");

        Assert.Contains("Inbound watcher configure failed", initialize, StringComparison.Ordinal);
        AssertOrder(initialize, "Clear();", "_initialized = false;");
        Assert.Contains("TraktSyncCompleted subscriber failed", initialize, StringComparison.Ordinal);
    }

    // M3/M15: mutex ownership honored; failure window X exits.
    [Fact]
    public void App_mutex_ownership_and_failure_window_close()
    {
        var app = UiSource("App.xaml.cs");

        Assert.Contains("out var createdNew", app, StringComparison.Ordinal);
        Assert.Contains("_appMutexOwnerThreadId", app, StringComparison.Ordinal);
        var release = Slice(app, "internal static void ReleaseSingleInstanceMutexForUpdate()", "internal static bool TryReacquireSingleInstanceMutex");
        AssertOrder(release, "ownerThreadId == System.Threading.Thread.CurrentThread.ManagedThreadId", "mutex.ReleaseMutex()");
        Assert.Contains("window.Closed += (_, _) => Environment.Exit(1);", app, StringComparison.Ordinal);
    }

    // M4/M5: watcher error recovery, buffer, debounce cap, pending-scan safety.
    [Fact]
    public void Watcher_error_recovers_and_debounce_cannot_starve()
    {
        var watcher = UiSource("Services", "InboundFolderWatcherService.cs");

        Assert.Contains("InternalBufferSize = 64 * 1024", watcher, StringComparison.Ordinal);
        Assert.Contains("watcher.Deleted += OnFileSystemChanged;", watcher, StringComparison.Ordinal);
        var error = Slice(watcher, "private void OnWatcherError", "private void ScheduleScanLocked");
        Assert.Contains("ScheduleScanLocked(_debounceDelay);", error, StringComparison.Ordinal);
        Assert.Contains("_debounceChainStartedUtc", watcher, StringComparison.Ordinal);
        Assert.Contains("TimeSpan.FromSeconds(15)", watcher, StringComparison.Ordinal);
        // M5(b): pending scan cancelled only when this trigger will scan.
        Assert.Contains("if (cancelPendingScan && enabled && folders.Count > 0)", watcher, StringComparison.Ordinal);
    }

    // M7/M8: cloud-poster cache invalidation; ignored-paths RMW locked.
    [Fact]
    public void Settings_store_cache_and_ignored_paths_are_synchronized()
    {
        var settings = UiSource("Services", "AppSettingsStore.cs");
        var appServices = UiSource("Services", "AppServices.cs");

        Assert.Contains("public static void InvalidateCloudPosterCache()", settings, StringComparison.Ordinal);
        Assert.Contains("AppSettingsStore.InvalidateCloudPosterCache();", appServices, StringComparison.Ordinal);
        var add = Slice(settings, "public static bool AddInboundIgnoredPaths(", "public static bool AddInboundIgnoredPathsIfUnderInbound");
        AssertOrder(add, "lock (InboundIgnoredPathsGate)", "GetInboundIgnoredPathsOrThrow()");
    }

    // M9/M10/M13/M16/L9/L10.
    [Fact]
    public void Shell_restart_rollback_toast_delegates_and_claim_release()
    {
        var app = UiSource("App.xaml.cs");
        var main = UiSource("MainWindow.xaml.cs");
        var appServices = UiSource("Services", "AppServices.cs");

        var restart = Slice(app, "internal async void RestartShellWindow()", "private static bool TryActivateExistingInstance()");
        AssertOrder(restart, "newWindow = new MainWindow();", "oldMain.PrepareForShellRestart()");
        // Review must-fix: rollback suppresses + closes the failed new window
        // before restoring the old shell, so closing it later cannot run
        // AppServices.Shutdown() under the live old shell.
        AssertOrder(restart, "newWindow.PrepareForShellRestart();", "newWindow.Close();");
        AssertOrder(restart, "newWindow.Close();", "oldMain?.RestoreAsActiveShell();");
        Assert.Contains("oldMain?.RestoreAsActiveShell();", restart, StringComparison.Ordinal);
        Assert.Contains("internal void RestoreAsActiveShell()", main, StringComparison.Ordinal);

        Assert.Contains("AppToastService.Unregister(_toastHandler);", main, StringComparison.Ordinal);
        Assert.Contains("AppToastService.UnregisterNavigator(_navigatorHandler);", main, StringComparison.Ordinal);
        Assert.DoesNotContain("AppToastService.Unregister(ShowGlobalToast);", main, StringComparison.Ordinal);

        Assert.Contains("lock (RevisionTrackerGate)", appServices, StringComparison.Ordinal);
        Assert.DoesNotContain("}, ct);\n    }\n\n    private void ShowUpdateAvailableBanner", main, StringComparison.Ordinal);
        Assert.Contains("ReferenceEquals(_globalToastTimer, toastTimer)", main, StringComparison.Ordinal);
        Assert.Contains("IsQuickSearchVisible = false;", main, StringComparison.Ordinal);
    }
}
