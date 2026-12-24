using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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
    /// </summary>
    public static AppUpdateReleaseInfo? PendingRelease { get; set; }

    private static int _dialogActive;

    public static string GetCurrentAppVersion()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var infoVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVersion))
        {
            var normalized = AppVersionComparer.NormalizeNumeric(infoVersion);
            if (!string.IsNullOrWhiteSpace(normalized)) return normalized;
        }

        var v = assembly.GetName().Version;
        if (v is not null)
        {
            return v.Revision > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}")
                : string.Create(CultureInfo.InvariantCulture, $"{v.Major}.{v.Minor}.{v.Build}");
        }

        return "1.1.0";
    }

    public static async Task ShowUpdateDialogAsync(
        XamlRoot xamlRoot,
        AppUpdateReleaseInfo release,
        Action? prepareWindowForExit,
        Action? onSkipVersion = null)
    {
        if (xamlRoot is null || release is null) return;
        if (Interlocked.CompareExchange(ref _dialogActive, 1, 0) != 0) return;

        var downloadCts = new CancellationTokenSource();
        Task? activeDownloadTask = null;
        var isDownloading = false;
        var isLaunching = false;
        var dialogClosed = false;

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

            if (hasInstaller && onSkipVersion is not null)
            {
                var skipButton = new Button
                {
                    Content = LocalizationService.Text("UpdateSkipVersionAction"),
                    Style = Microsoft.UI.Xaml.Application.Current.Resources["TextActionButtonStyle"] as Style,
                    HorizontalAlignment = HorizontalAlignment.Left,
                };
                skipButton.Click += (_, _) =>
                {
                    if (isDownloading || isLaunching) return;
                    onSkipVersion();
                    dialog.Hide();
                };
                panel.Children.Add(skipButton);
            }

            dialog.SecondaryButtonClick += (s, args) =>
            {
                if (hasInstaller)
                {
                    if (Uri.TryCreate(release.HtmlUrl, UriKind.Absolute, out var releaseUri))
                    {
                        _ = Windows.System.Launcher.LaunchUriAsync(releaseUri);
                    }
                }
                else
                {
                    onSkipVersion?.Invoke();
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
                progressBar.Visibility = Visibility.Visible;
                progressBar.IsIndeterminate = true;
                statusText.Visibility = Visibility.Visible;
                statusText.Text = LocalizationService.Format("UpdateDownloadingUnknown", "0.0 MB");

                activeDownloadTask = RunDownloadAndLaunchAsync(
                    dialog,
                    release,
                    progressBar,
                    statusText,
                    downloadCts.Token,
                    () => dialogClosed,
                    launching => isLaunching = launching,
                    downloading => isDownloading = downloading,
                    prepareWindowForExit);
            };

            await ContentDialogCoordinator.ShowAsync(dialog);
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
        AppUpdateReleaseInfo release,
        ProgressBar progressBar,
        TextBlock statusText,
        CancellationToken ct,
        Func<bool> isDialogClosed,
        Action<bool> setLaunching,
        Action<bool> setDownloading,
        Action? prepareWindowForExit)
    {
        try
        {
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
                setDownloading(false);
                progressBar.Visibility = Visibility.Collapsed;
                dialog.IsPrimaryButtonEnabled = true;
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
                setDownloading(false);
                progressBar.Visibility = Visibility.Collapsed;
                dialog.IsPrimaryButtonEnabled = true;
                statusText.Text = LocalizationService.Text("UpdateDownloadFailed");
                return;
            }

            // Point of no return: prevent closing dialog and hand off cleanly to Inno Setup
            setLaunching(true);
            progressBar.IsIndeterminate = true;
            statusText.Text = LocalizationService.Text("UpdateVerifyingAndInstalling");
            dialog.IsSecondaryButtonEnabled = false;
            dialog.CloseButtonText = string.Empty;

            await Task.Delay(120);
            LaunchInstallerAndExit(installerPath, prepareWindowForExit);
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
                setDownloading(false);
                setLaunching(false);
                progressBar.Visibility = Visibility.Collapsed;
                dialog.IsPrimaryButtonEnabled = true;
                statusText.Text = LocalizationService.Text("UpdateDownloadFailed");
            }
        }
    }

    private static void LaunchInstallerAndExit(string installerPath, Action? prepareWindowForExit)
    {
        var shutdownStarted = false;
        try
        {
            // 1. Save window bounds & suppress double shutdown in MainWindow.OnWindowClosed
            try { prepareWindowForExit?.Invoke(); } catch { }

            // 2. Dispose single-instance mutex so Inno Setup's AppMutex check succeeds immediately
            App.ReleaseSingleInstanceMutexForUpdate();

            // 3. Cleanly checkpoint SQLite WAL and close DB pools
            shutdownStarted = true;
            AppServices.Shutdown();

            // 4. Launch Inno Setup silently with /AUTOUPDATE=1 so it relaunches TBD-Movies.exe
            var psi = new ProcessStartInfo
            {
                FileName = installerPath,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("/SP-");
            psi.ArgumentList.Add("/SILENT");
            psi.ArgumentList.Add("/CLOSEAPPLICATIONS");
            psi.ArgumentList.Add("/NORESTART");
            psi.ArgumentList.Add("/AUTOUPDATE=1");

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                AppDiagnosticsLog.Record("AppUpdateFlow.Launch", "Process.Start returned null for installer.");
            }
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Record("AppUpdateFlow.Launch", ex.ToString());
        }
        finally
        {
            if (shutdownStarted)
            {
                Environment.Exit(0);
            }
        }
    }

    private static string FormatMegabytes(long bytes)
    {
        var mb = bytes / (1024.0 * 1024.0);
        return string.Create(CultureInfo.InvariantCulture, $"{mb:F1} MB");
    }
}
