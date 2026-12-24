using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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
            var raw = v.Revision > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}")
                : string.Create(CultureInfo.InvariantCulture, $"{v.Major}.{v.Minor}.{v.Build}");
            return raw;
        }

        return "1.1.0";
    }

    public static async Task ShowUpdateDialogAsync(
        XamlRoot xamlRoot,
        AppUpdateReleaseInfo release,
        Action? prepareWindowForExit)
    {
        if (xamlRoot is null || release is null) return;
        if (Interlocked.CompareExchange(ref _dialogActive, 1, 0) != 0) return;

        using var downloadCts = new CancellationTokenSource();
        var isDownloading = false;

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
                CloseButtonText = LocalizationService.Text("Cancel"),
                DefaultButton = ContentDialogButton.Primary,
            };

            dialog.PrimaryButtonClick += async (sender, args) =>
            {
                if (!hasInstaller)
                {
                    if (Uri.TryCreate(release.HtmlUrl, UriKind.Absolute, out var releaseUri))
                    {
                        _ = Windows.System.Launcher.LaunchUriAsync(releaseUri);
                    }
                    return;
                }

                if (isDownloading)
                {
                    args.Cancel = true;
                    return;
                }

                args.Cancel = true;
                isDownloading = true;
                dialog.IsPrimaryButtonEnabled = false;
                progressBar.Visibility = Visibility.Visible;
                progressBar.IsIndeterminate = true;
                statusText.Visibility = Visibility.Visible;
                statusText.Text = LocalizationService.Format("UpdateDownloadingUnknown", "0 MB");

                var updatesDir = Path.Combine(AppServices.DataFolder, "updates");
                var progress = new Progress<UpdateDownloadProgress>(p =>
                {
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

                UpdateDownloadResult result;
                try
                {
                    result = await Service.DownloadInstallerAsync(release, updatesDir, progress, downloadCts.Token);
                }
                catch (OperationCanceledException)
                {
                    isDownloading = false;
                    return;
                }

                if (!result.Success || string.IsNullOrWhiteSpace(result.InstallerFilePath))
                {
                    isDownloading = false;
                    progressBar.Visibility = Visibility.Collapsed;
                    dialog.IsPrimaryButtonEnabled = true;
                    statusText.Text = result.ErrorCode == "sha256_mismatch"
                        ? LocalizationService.Text("UpdateHashMismatch")
                        : LocalizationService.Text("UpdateDownloadFailed");
                    return;
                }

                progressBar.IsIndeterminate = true;
                statusText.Text = LocalizationService.Text("UpdateVerifyingAndInstalling");
                dialog.CloseButtonText = string.Empty;

                // Small yield so the status text renders before shutdown
                await Task.Delay(120);

                LaunchInstallerAndExit(result.InstallerFilePath, prepareWindowForExit);
            };

            dialog.CloseButtonClick += (_, _) =>
            {
                try { downloadCts.Cancel(); } catch { }
            };

            await ContentDialogCoordinator.ShowAsync(dialog);
        }
        finally
        {
            Interlocked.Exchange(ref _dialogActive, 0);
        }
    }

    private static void LaunchInstallerAndExit(string installerPath, Action? prepareWindowForExit)
    {
        try
        {
            if (!File.Exists(installerPath))
            {
                AppDiagnosticsLog.Record("AppUpdateFlow.Launch", "Downloaded installer missing before launch.");
                return;
            }

            // 1. Save window bounds & suppress double shutdown in MainWindow.OnWindowClosed
            try { prepareWindowForExit?.Invoke(); } catch { }

            // 2. Dispose single-instance mutex so Inno Setup's AppMutex check succeeds immediately
            App.ReleaseSingleInstanceMutexForUpdate();

            // 3. Cleanly checkpoint SQLite WAL and close DB pools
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

            Process.Start(psi);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Record("AppUpdateFlow.Launch", ex.ToString());
        }
        finally
        {
            // Exit immediately so no dead UI shell remains after AppServices.Shutdown()
            Environment.Exit(0);
        }
    }

    private static string FormatMegabytes(long bytes)
    {
        var mb = bytes / (1024.0 * 1024.0);
        return string.Create(CultureInfo.InvariantCulture, $"{mb:F1} MB");
    }
}
