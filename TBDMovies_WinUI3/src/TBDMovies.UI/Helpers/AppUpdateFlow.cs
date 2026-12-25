using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TBDMovies.Application.Configuration;
using TBDMovies.Application.Diagnostics;
using TBDMovies.Application.Updates;
using TBDMovies.UI;
using TBDMovies.UI.Services;

namespace TBDMovies.UI.Helpers;

/// <summary>
/// Shared UI coordinator for checking GitHub Releases, presenting the download/progress dialog,
/// and handing off cleanly to the Inno Setup silent updater.
/// </summary>
internal static class AppUpdateFlow
{
    public static AppUpdateService Service { get; } = new();

    /// <summary>
    /// Preserves the discovered release across <see cref="App.RestartShellWindow"/> (e.g. language switch).
    /// Cleared on banner dismiss, skip, and up-to-date so a stale release cannot resurrect as a banner.
    /// </summary>
    public static AppUpdateReleaseInfo? PendingRelease { get; set; }

    private static int _dialogActive;

    internal enum UpdateDialogOutcome
    {
        /// <summary>Dialog showed and closed without skipping (cancel, download failure, release page, …).</summary>
        Dismissed,

        /// <summary>User chose "Skip this version".</summary>
        Skipped,

        /// <summary>Dialog could not be shown (e.g. stale XamlRoot); caller should restore the banner.</summary>
        FailedToShow,

        /// <summary>Another update dialog is already active; this call did nothing.</summary>
        AlreadyActive,
    }

    // New user-facing strings that have no LocalizationService key yet (that file is owned by
    // another slice this run). Pick by flow direction so Arabic users still get Arabic text;
    // move these into LocalizationService (en+ar) when it is next touched.
    internal static string DbMaintenanceBusyMessage =>
        LocalizationService.FlowDirection == FlowDirection.RightToLeft
            ? "جارٍ تنفيذ عملية صيانة لقاعدة البيانات حالياً. انتظر حتى تنتهي ثم حاول التحديث مرة أخرى."
            : "A database maintenance operation is in progress. Wait for it to finish, then try updating again.";

    private static string LaunchFailedMessage =>
        LocalizationService.FlowDirection == FlowDirection.RightToLeft
            ? "تعذّر تشغيل مثبّت التحديث. لم يتم إغلاق التطبيق؛ يمكنك المحاولة مرة أخرى أو فتح صفحة الإصدار."
            : "Couldn't start the update installer. The app was not closed; you can try again or open the release page.";

    /// <summary>
    /// Current app version, or <c>null</c> when it cannot be determined. Callers must not check
    /// for updates with an unknown version: a hardcoded fallback goes stale every release and
    /// would offer the running version as an "update" forever.
    /// </summary>
    public static string? GetCurrentAppVersion()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var infoVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVersion))
        {
            var normalized = AppVersionComparer.NormalizeNumeric(infoVersion);
            if (!string.IsNullOrWhiteSpace(normalized)) return normalized;
        }

        var v = assembly.GetName().Version;
        if (v is not null && (v.Major != 0 || v.Minor != 0 || v.Build > 0))
        {
            return v.Revision > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}")
                : string.Create(CultureInfo.InvariantCulture, $"{v.Major}.{v.Minor}.{v.Build}");
        }

        return null;
    }

    /// <summary>
    /// Persists the pending-update marker so a failed silent install re-offers the update on the
    /// next startup instead of being suppressed by the 24h auto-check throttle. Best-effort:
    /// a settings-write failure must never block showing or installing the update.
    /// </summary>
    public static void TryPersistPendingUpdateVersion(string version)
    {
        try
        {
            if (!AppServices.IsAvailable || string.IsNullOrWhiteSpace(version)) return;
            AppServices.SettingsStore.Set(SettingsKeys.PendingUpdateVersion, version, DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Record("AppUpdateFlow.PersistPending", ex.Message);
        }
    }

    /// <summary>Clears the pending-update marker (installed, skipped, dismissed, or up-to-date).</summary>
    public static void TryClearPendingUpdateVersion()
    {
        try
        {
            if (!AppServices.IsAvailable) return;
            AppServices.SettingsStore.Set(SettingsKeys.PendingUpdateVersion, string.Empty, DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Record("AppUpdateFlow.ClearPending", ex.Message);
        }
    }

    /// <summary>Stamps the last-check time as now (definitive check result). Best-effort.</summary>
    public static void TryStampUpdateCheckNow()
    {
        try
        {
            if (!AppServices.IsAvailable) return;
            AppServices.SettingsStore.Set(
                SettingsKeys.LastUpdateCheckUtc,
                Service.FormatCheckTimestampUtc(),
                DateTimeOffset.UtcNow);
            AppServices.SettingsStore.Set(
                SettingsKeys.LastUpdateCheckFailureUtc,
                string.Empty,
                DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Record("AppUpdateFlow.StampCheck", ex.Message);
        }
    }

    /// <summary>
    /// Backoff after a failed/rate-limited check: stamps last-check as 22h ago so the next
    /// auto-check is due in ~2h instead of on every startup (and instead of hammering GitHub).
    /// </summary>
    public static void TryStampUpdateCheckBackoff()
    {
        try
        {
            if (!AppServices.IsAvailable) return;
            AppServices.SettingsStore.Set(
                SettingsKeys.LastUpdateCheckUtc,
                DateTimeOffset.UtcNow.AddHours(-22).ToString("O", CultureInfo.InvariantCulture),
                DateTimeOffset.UtcNow);
            AppServices.SettingsStore.Set(
                SettingsKeys.LastUpdateCheckFailureUtc,
                DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Record("AppUpdateFlow.StampBackoff", ex.Message);
        }
    }

    /// <summary>
    /// True while the ~2h failure backoff is still running. The pending-update marker
    /// bypasses the 24h throttle, but must not bypass this: pending + offline would
    /// otherwise re-check on every startup and defeat the backoff.
    /// </summary>
    public static bool IsUpdateCheckFailureBackoffActive()
    {
        try
        {
            if (!AppServices.IsAvailable) return false;
            var raw = AppServices.SettingsStore.Get(SettingsKeys.LastUpdateCheckFailureUtc);
            if (string.IsNullOrWhiteSpace(raw)) return false;
            if (!DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out var failedAt)) return false;
            var age = DateTimeOffset.UtcNow - failedAt;
            return age >= TimeSpan.Zero && age < TimeSpan.FromHours(2);
        }
        catch
        {
            return false;
        }
    }

    public static async Task<UpdateDialogOutcome> ShowUpdateDialogAsync(
        XamlRoot xamlRoot,
        AppUpdateReleaseInfo release,
        Action? prepareWindowForExit,
        Action? onSkipVersion = null,
        Action? onDialogShown = null,
        Action? onLaunchFailedStayAlive = null)
    {
        if (xamlRoot is null || release is null) return UpdateDialogOutcome.FailedToShow;
        if (Interlocked.CompareExchange(ref _dialogActive, 1, 0) != 0) return UpdateDialogOutcome.AlreadyActive;

        var downloadCts = new CancellationTokenSource();
        Task? activeDownloadTask = null;
        var isDownloading = false;
        var isLaunching = false;
        var dialogClosed = false;
        var skipped = false;

        try
        {
            var statusText = new TextBlock
            {
                Style = Microsoft.UI.Xaml.Application.Current.Resources["SecondaryBodyTextStyle"] as Style,
                TextWrapping = TextWrapping.Wrap,
                Visibility = Visibility.Collapsed,
            };

            var progressBar = new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Value = 0,
                Height = 4,
                Visibility = Visibility.Collapsed,
            };

            var notesScroll = new ScrollViewer
            {
                MaxHeight = 220,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(release.ReleaseNotes)
                        ? release.ReleaseTitle
                        : release.ReleaseNotes,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true,
                    Style = Microsoft.UI.Xaml.Application.Current.Resources["SecondaryBodyTextStyle"] as Style,
                },
            };

            var panel = new StackPanel
            {
                Spacing = 12,
                MinWidth = 420,
                MaxWidth = 520,
            };
            panel.Children.Add(notesScroll);
            panel.Children.Add(progressBar);
            panel.Children.Add(statusText);

            var hasInstaller = !string.IsNullOrWhiteSpace(release.InstallerDownloadUrl);
            if (!hasInstaller)
            {
                statusText.Text = LocalizationService.Text("UpdateNoInstallerAsset");
                statusText.Visibility = Visibility.Visible;
            }

            var dialog = new ContentDialog
            {
                XamlRoot = xamlRoot,
                FlowDirection = LocalizationService.FlowDirection,
                Title = LocalizationService.Format("UpdateDialogTitle", release.Version),
                Content = panel,
                PrimaryButtonText = hasInstaller
                    ? LocalizationService.Text("UpdateNowAction")
                    : LocalizationService.Text("UpdateOpenReleasePageAction"),
                SecondaryButtonText = hasInstaller
                    ? LocalizationService.Text("UpdateOpenReleasePageAction")
                    : (onSkipVersion is not null ? LocalizationService.Text("UpdateSkipVersionAction") : string.Empty),
                CloseButtonText = LocalizationService.Text("Cancel"),
                DefaultButton = ContentDialogButton.Primary,
            };

            Button? skipButton = null;
            if (hasInstaller && onSkipVersion is not null)
            {
                skipButton = new Button
                {
                    Content = LocalizationService.Text("UpdateSkipVersionAction"),
                    Style = Microsoft.UI.Xaml.Application.Current.Resources["TextActionButtonStyle"] as Style,
                    HorizontalAlignment = HorizontalAlignment.Left,
                };
                skipButton.Click += (_, _) =>
                {
                    if (isDownloading || isLaunching) return;
                    skipped = true;
                    onSkipVersion();
                    dialog.Hide();
                };
                panel.Children.Add(skipButton);
            }

            dialog.SecondaryButtonClick += (s, args) =>
            {
                // Never let the secondary button abort an in-flight download/launch by
                // closing the dialog underneath it.
                if (isDownloading || isLaunching)
                {
                    args.Cancel = true;
                    return;
                }

                if (hasInstaller)
                {
                    if (Uri.TryCreate(release.HtmlUrl, UriKind.Absolute, out var releaseUri))
                    {
                        _ = Windows.System.Launcher.LaunchUriAsync(releaseUri);
                    }
                }
                else if (onSkipVersion is not null)
                {
                    skipped = true;
                    onSkipVersion();
                }
            };

            dialog.Closing += (_, args) =>
            {
                if (isLaunching)
                {
                    args.Cancel = true;
                    return;
                }

                dialogClosed = true;
                try { downloadCts.Cancel(); } catch { }
            };

            dialog.PrimaryButtonClick += (s, args) =>
            {
                if (!hasInstaller)
                {
                    if (Uri.TryCreate(release.HtmlUrl, UriKind.Absolute, out var releaseUri))
                    {
                        _ = Windows.System.Launcher.LaunchUriAsync(releaseUri);
                    }
                    return;
                }

                args.Cancel = true;
                if (isDownloading || isLaunching) return;

                isDownloading = true;
                dialog.IsPrimaryButtonEnabled = false;
                dialog.IsSecondaryButtonEnabled = false;
                if (skipButton is not null) skipButton.IsEnabled = false;
                progressBar.Visibility = Visibility.Visible;
                progressBar.IsIndeterminate = true;
                statusText.Visibility = Visibility.Visible;
                statusText.Text = LocalizationService.Format("UpdateDownloadingUnknown", "0.0 MB");

                activeDownloadTask = RunDownloadAndLaunchAsync(
                    dialog,
                    skipButton,
                    release,
                    progressBar,
                    statusText,
                    downloadCts.Token,
                    () => dialogClosed,
                    launching => isLaunching = launching,
                    downloading => isDownloading = downloading,
                    prepareWindowForExit,
                    onLaunchFailedStayAlive);
            };

            // The banner is hidden only once the dialog actually opens (it may queue behind
            // another dialog in ContentDialogCoordinator, or fail to show at all).
            dialog.Opened += (_, _) =>
            {
                // Persist the pending marker when the update is presented, unless this exact
                // version was skipped (manual Settings check) — a skipped version must not
                // re-offer itself on every startup.
                try
                {
                    var skippedRaw = AppServices.IsAvailable
                        ? AppServices.SettingsStore.Get(SettingsKeys.SkippedUpdateVersion)
                        : null;
                    if (!AppUpdateService.IsVersionSkipped(release.Version, skippedRaw))
                    {
                        TryPersistPendingUpdateVersion(release.Version);
                    }
                }
                catch (Exception ex)
                {
                    AppDiagnosticsLog.Record("AppUpdateFlow.PersistPendingOnOpen", ex.Message);
                }

                try { onDialogShown?.Invoke(); } catch { }
            };

            try
            {
                await ContentDialogCoordinator.ShowAsync(dialog);
            }
            catch (Exception ex)
            {
                // Stale XamlRoot after a shell restart, etc. The caller restores the banner.
                AppDiagnosticsLog.Record("AppUpdateFlow.ShowDialog", ex.ToString());
                return UpdateDialogOutcome.FailedToShow;
            }

            return skipped ? UpdateDialogOutcome.Skipped : UpdateDialogOutcome.Dismissed;
        }
        finally
        {
            dialogClosed = true;
            try { downloadCts.Cancel(); } catch { }

            if (activeDownloadTask is not null)
            {
                try { await activeDownloadTask; } catch { }
            }

            downloadCts.Dispose();
            Interlocked.Exchange(ref _dialogActive, 0);
        }
    }

    private static async Task RunDownloadAndLaunchAsync(
        ContentDialog dialog,
        Button? skipButton,
        AppUpdateReleaseInfo release,
        ProgressBar progressBar,
        TextBlock statusText,
        CancellationToken ct,
        Func<bool> isDialogClosed,
        Action<bool> setLaunching,
        Action<bool> setDownloading,
        Action? prepareWindowForExit,
        Action? onLaunchFailedStayAlive)
    {
        void RestoreButtons()
        {
            setDownloading(false);
            setLaunching(false);
            progressBar.Visibility = Visibility.Collapsed;
            dialog.IsPrimaryButtonEnabled = true;
            dialog.IsSecondaryButtonEnabled = true;
            dialog.CloseButtonText = LocalizationService.Text("Cancel");
            if (skipButton is not null) skipButton.IsEnabled = true;
        }

        try
        {
            // Don't start a download we would refuse to launch: a database maintenance
            // operation (restore/clear/backup) must finish before the app exits for setup.
            if (AppServices.IsDbMaintenanceBusy)
            {
                RestoreButtons();
                statusText.Text = DbMaintenanceBusyMessage;
                return;
            }

            var updatesDir = Path.Combine(AppServices.DataFolder, "updates");
            var progress = new Progress<UpdateDownloadProgress>(p =>
            {
                if (isDialogClosed() || ct.IsCancellationRequested) return;
                if (p.Percent.HasValue && p.TotalBytes.HasValue)
                {
                    progressBar.IsIndeterminate = false;
                    progressBar.Value = p.Percent.Value;
                    statusText.Text = LocalizationService.Format(
                        "UpdateDownloadProgress",
                        Math.Round(p.Percent.Value).ToString(CultureInfo.InvariantCulture),
                        FormatMegabytes(p.BytesReceived),
                        FormatMegabytes(p.TotalBytes.Value));
                }
                else
                {
                    progressBar.IsIndeterminate = true;
                    statusText.Text = LocalizationService.Format(
                        "UpdateDownloadingUnknown",
                        FormatMegabytes(p.BytesReceived));
                }
            });

            var result = await Service.DownloadInstallerAsync(release, updatesDir, progress, ct);
            if (ct.IsCancellationRequested || isDialogClosed())
            {
                return;
            }

            if (!result.Success || string.IsNullOrWhiteSpace(result.InstallerFilePath))
            {
                RestoreButtons();
                statusText.Text = result.ErrorCode == "sha256_mismatch"
                    ? LocalizationService.Text("UpdateHashMismatch")
                    : LocalizationService.Text("UpdateDownloadFailed");
                return;
            }

            // Verify installer still exists off the UI thread (guards against AV quarantine)
            var installerPath = result.InstallerFilePath;
            var exists = await Task.Run(() => File.Exists(installerPath), ct);
            if (ct.IsCancellationRequested || isDialogClosed())
            {
                return;
            }

            if (!exists)
            {
                AppDiagnosticsLog.Record("AppUpdateFlow.Launch", "Downloaded installer missing before launch.");
                RestoreButtons();
                statusText.Text = LocalizationService.Text("UpdateDownloadFailed");
                return;
            }

            // Re-verify the downloaded file right before launch: the bytes on disk now are
            // what will run, whatever happened between download completion and this moment.
            bool verified;
            try
            {
                verified = await AppUpdateService.VerifyDownloadedInstallerAsync(
                    installerPath, release.ExpectedSha256Hex, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                AppDiagnosticsLog.Record("AppUpdateFlow.VerifyInstaller", ex.ToString());
                verified = false;
            }

            if (ct.IsCancellationRequested || isDialogClosed())
            {
                return;
            }

            if (!verified)
            {
                AppDiagnosticsLog.Record("AppUpdateFlow.VerifyInstaller", "Downloaded installer failed pre-launch verification.");
                RestoreButtons();
                statusText.Text = LocalizationService.Text("UpdateHashMismatch");
                return;
            }

            // Final quiesce check: maintenance may have started during the download.
            if (AppServices.IsDbMaintenanceBusy)
            {
                RestoreButtons();
                statusText.Text = DbMaintenanceBusyMessage;
                return;
            }

            // Point of no return: prevent closing dialog and hand off cleanly to Inno Setup
            setLaunching(true);
            progressBar.IsIndeterminate = true;
            statusText.Text = LocalizationService.Text("UpdateVerifyingAndInstalling");
            dialog.IsSecondaryButtonEnabled = false;
            dialog.CloseButtonText = string.Empty;

            await Task.Delay(120);
            var outcome = LaunchInstallerAndExit(installerPath, release.Version, prepareWindowForExit);
            if (outcome == LaunchOutcome.FailedStayAlive)
            {
                // Installer never started and we are still alive: give the user their dialog
                // back with an error instead of a vanished app.
                RestoreButtons();
                statusText.Text = LaunchFailedMessage;
                try { onLaunchFailedStayAlive?.Invoke(); } catch { }
            }
            // InstallerStarted / RelaunchedSelf exit the process inside LaunchInstallerAndExit.
        }
        catch (OperationCanceledException)
        {
            // User closed or cancelled the dialog.
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Record("AppUpdateFlow.Download", ex.ToString());
            if (!isDialogClosed())
            {
                RestoreButtons();
                statusText.Text = LocalizationService.Text("UpdateDownloadFailed");
            }
        }
    }

    private enum LaunchOutcome
    {
        InstallerStarted,
        RelaunchedSelf,
        FailedStayAlive,
    }

    /// <summary>
    /// Hands off to the silent installer. Invariant: the process exits only after the installer
    /// actually started, or after this app was relaunched following a failed installer start.
    /// If neither happened, the app stays alive and the caller surfaces an error.
    /// </summary>
    private static LaunchOutcome LaunchInstallerAndExit(
        string installerPath,
        string releaseVersion,
        Action? prepareWindowForExit)
    {
        // Persist the pending marker while the DB is still up: if the silent install fails,
        // the next startup re-offers this version immediately (bypassing the 24h throttle)
        // instead of hiding it for a day. Cleared on startup once current >= pending.
        TryPersistPendingUpdateVersion(releaseVersion);

        // 1. Save window bounds & suppress double shutdown in MainWindow.OnWindowClosed
        try { prepareWindowForExit?.Invoke(); } catch { }

        // 2. Cleanly checkpoint SQLite WAL and close DB pools (bounded + guarded internally).
        //    The single-instance mutex is deliberately NOT released yet: during a slow
        //    shutdown a second instance must not start against a still-owned database.
        var shutdownCompleted = false;
        try
        {
            AppServices.Shutdown();
            shutdownCompleted = true;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Record("AppUpdateFlow.Launch.Shutdown", ex.ToString());
        }

        // 3. Release the app mutex last, immediately before starting the installer, so Inno
        //    Setup's AppMutex check succeeds without a window for a second instance.
        App.ReleaseSingleInstanceMutexForUpdate();

        // 4. Launch Inno Setup silently with /AUTOUPDATE=1 so it relaunches TBD-Movies.exe.
        //    /LOG= makes a silent-install failure diagnosable; /SUPPRESSMSGBOXES stops Inno
        //    from parking an unattended update on a message box with the app already gone.
        //    Arguments is built as one string because /LOG="path with spaces" needs the
        //    quotes around the value only; ArgumentList would quote/escape the whole token.
        //    The log path comes from DataFolder (a Windows path, so it cannot contain '"').
        Process? installer = null;
        try
        {
            var updatesDir = Path.Combine(AppServices.DataFolder, "updates");
            try { Directory.CreateDirectory(updatesDir); } catch { }
            var logPath = Path.Combine(updatesDir, "install.log");

            var psi = new ProcessStartInfo
            {
                FileName = installerPath,
                UseShellExecute = false,
                Arguments = "/SP- /SILENT /SUPPRESSMSGBOXES /CLOSEAPPLICATIONS /NORESTART /AUTOUPDATE=1 /LOG=\"" + logPath + "\"",
            };
            installer = Process.Start(psi);
            if (installer is null)
            {
                AppDiagnosticsLog.Record("AppUpdateFlow.Launch", "Process.Start returned null for installer.");
            }
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Record("AppUpdateFlow.Launch", ex.ToString());
        }

        if (installer is not null)
        {
            installer.Dispose();
            Environment.Exit(0);
            return LaunchOutcome.InstallerStarted;
        }

        // The installer never started (AV quarantine, SmartScreen/policy block, corrupt exe).
        // Never just vanish: if shutdown already happened, relaunch this app and only then exit.
        if (shutdownCompleted && TryRelaunchSelf())
        {
            Environment.Exit(0);
            return LaunchOutcome.RelaunchedSelf;
        }

        // Still alive (shutdown never completed, or relaunch also failed). Reacquire the app
        // mutex so Inno/manual launches still see a running instance, and let the caller
        // restore the dialog + window-close behavior and show an error.
        if (!App.TryReacquireSingleInstanceMutex(out var ownedByAnotherInstance)
            && ownedByAnotherInstance && shutdownCompleted)
        {
            // A healthy new instance already owns the mutex (user relaunched during the
            // failed installer start); this degraded process should not linger beside it.
            AppDiagnosticsLog.Record("AppUpdateFlow.Launch",
                "Another instance owns the single-instance mutex; exiting degraded process.");
            Environment.Exit(0);
            return LaunchOutcome.RelaunchedSelf;
        }
        return LaunchOutcome.FailedStayAlive;
    }

    private static bool TryRelaunchSelf()
    {
        try
        {
            var processPath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(processPath)) return false;
            using var relaunched = Process.Start(new ProcessStartInfo
            {
                FileName = processPath,
                UseShellExecute = false,
            });
            return relaunched is not null;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Record("AppUpdateFlow.Relaunch", ex.ToString());
            return false;
        }
    }

    private static string FormatMegabytes(long bytes)
    {
        var mb = bytes / (1024.0 * 1024.0);
        return string.Create(CultureInfo.InvariantCulture, $"{mb:F1} MB");
    }
}
