using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TBDMovies.Application.Trakt;
using TBDMovies.UI.Services;

namespace TBDMovies.UI.Controls;

public sealed partial class TraktSyncCapsule : UserControl
{
    private ITraktUiActions? _subscribedTrakt;
    private TraktSyncProgress? _lastProgress;
    private int _manualSyncGeneration;
    private bool _isManualSyncing;

    public TraktSyncCapsule()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        AppServices.TraktSyncCompleted -= OnTraktSyncCompleted;
        AppServices.TraktSyncCompleted += OnTraktSyncCompleted;
        AppServices.TraktSyncStateChanged -= OnTraktSyncStateChanged;
        AppServices.TraktSyncStateChanged += OnTraktSyncStateChanged;
        EnsureTraktSubscription();
        ApplyLocalization();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        AppServices.TraktSyncCompleted -= OnTraktSyncCompleted;
        AppServices.TraktSyncStateChanged -= OnTraktSyncStateChanged;
        if (_subscribedTrakt is not null)
        {
            _subscribedTrakt.SyncProgressChanged -= OnSyncProgressChanged;
            _subscribedTrakt = null;
        }
        // Invalidate any in-flight manual sync so its completion cannot clear a newer
        // sync's state after a reload, and so the button state stays truthful.
        unchecked { _manualSyncGeneration++; }
        _isManualSyncing = false;
        _lastProgress = null;
    }

    private void EnsureTraktSubscription()
    {
        if (!IsLoaded) return;
        var current = AppServices.Trakt;
        if (ReferenceEquals(_subscribedTrakt, current)) return;

        if (_subscribedTrakt is not null)
        {
            _subscribedTrakt.SyncProgressChanged -= OnSyncProgressChanged;
            _subscribedTrakt = null;
        }

        if (current is not null)
        {
            _subscribedTrakt = current;
            _subscribedTrakt.SyncProgressChanged += OnSyncProgressChanged;
        }
    }

    public void ApplyLocalization()
    {
        TraktBrandText.Text = LocalizationService.Text("TraktLabel");
        var syncLabel = LocalizationService.Text("TraktSyncNow");
        ToolTipService.SetToolTip(SyncNowButton, syncLabel);
        AutomationProperties.SetName(SyncNowButton, syncLabel);

        if (_lastProgress is not null)
        {
            var total = Math.Max(1, _lastProgress.TotalSteps);
            var cur = Math.Clamp(_lastProgress.CurrentStep, 0, total);
            SyncProgressCounter.Text = $"{LocalizationService.Number(cur)}/{LocalizationService.Number(total)}";
        }
        else
        {
            UpdateSyncStatus();
        }
    }

    public void UpdateSyncStatus()
    {
        EnsureTraktSubscription();
        var trakt = AppServices.Trakt;
        if (trakt is null)
        {
            _lastProgress = null;
            Visibility = Visibility.Collapsed;
            return;
        }

        TraktSyncState state;
        try
        {
            state = trakt.GetSyncState();
        }
        catch
        {
            _lastProgress = null;
            Visibility = Visibility.Collapsed;
            return;
        }

        if (!state.AuthState.IsConnected)
        {
            _lastProgress = null;
            Visibility = Visibility.Collapsed;
            return;
        }

        Visibility = Visibility.Visible;
        var isSyncing = state.IsSyncing || _isManualSyncing;
        SyncNowButton.IsEnabled = !isSyncing;

        if (isSyncing)
        {
            SyncStatusDot.Visibility = Visibility.Collapsed;
            ToolTipService.SetToolTip(CapsuleBorder, null);

            if (_lastProgress is not null)
            {
                // State 3: Determinate Syncing (Strict mutual exclusivity: StatusText Collapsed)
                var total = Math.Max(1, _lastProgress.TotalSteps);
                var cur = Math.Clamp(_lastProgress.CurrentStep, 0, total);
                SyncProgressBar.Maximum = total;
                SyncProgressBar.Value = cur;
                SyncProgressCounter.Text = $"{LocalizationService.Number(cur)}/{LocalizationService.Number(total)}";
                SyncProgressContainer.Visibility = Visibility.Visible;
                SyncStatusText.Visibility = Visibility.Collapsed;
            }
            else
            {
                // State 2: Indeterminate Syncing (Strict mutual exclusivity: ProgressContainer Collapsed)
                SyncProgressContainer.Visibility = Visibility.Collapsed;
                SyncStatusText.Visibility = Visibility.Visible;
                SyncStatusText.Text = LocalizationService.Text("TraktStatusSyncing");
            }
        }
        else
        {
            // State 1: Idle (Strict mutual exclusivity: ProgressContainer Collapsed)
            _lastProgress = null;
            SyncProgressBar.Value = 0;
            SyncProgressCounter.Text = string.Empty;
            SyncProgressContainer.Visibility = Visibility.Collapsed;

            SyncStatusDot.Visibility = Visibility.Visible;

            var hasError = !string.IsNullOrWhiteSpace(state.LastSyncError);
            if (ResolveStatusDotBrush(hasError) is { } dotBrush)
            {
                SyncStatusDot.Fill = dotBrush;
            }
            ToolTipService.SetToolTip(CapsuleBorder, hasError ? state.LastSyncError : null);

            if (state.LastSyncSuccessAt.HasValue)
            {
                var timeStr = LocalizationService.Digits(
                    state.LastSyncSuccessAt.Value.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture));
                SyncStatusText.Text = $"{LocalizationService.Text("TraktLastSynced")}: {timeStr}";
                SyncStatusText.Visibility = Visibility.Visible;
            }
            else
            {
                SyncStatusText.Text = string.Empty;
                SyncStatusText.Visibility = Visibility.Collapsed; // No phantom spacing
            }

            if (hasError)
            {
                SyncStatusText.Text = LocalizationService.Text("TraktSyncOfflineError");
                SyncStatusText.Visibility = Visibility.Visible;
            }
        }
    }

    private static Microsoft.UI.Xaml.Media.Brush? ResolveStatusDotBrush(bool hasError)
    {
        var key = hasError ? "SystemFillColorCautionBrush" : "SystemFillColorSuccessBrush";
        return Microsoft.UI.Xaml.Application.Current.Resources.TryGetValue(key, out var value)
            && value is Microsoft.UI.Xaml.Media.Brush brush
            ? brush
            : null;
    }

    private void OnSyncProgressChanged(object? sender, TraktSyncProgress progress)
    {
        DispatcherQueue?.TryEnqueue(() =>
        {
            if (!IsLoaded || !ReferenceEquals(sender, _subscribedTrakt)) return;
            // A progress event queued before the sync finished can land after
            // the idle state was applied; resurrecting the progress UI then
            // would leave the capsule stuck "syncing" with a disabled button.
            if (!_isManualSyncing)
            {
                try
                {
                    if (_subscribedTrakt is null || !_subscribedTrakt.GetSyncState().IsSyncing)
                    {
                        UpdateSyncStatus();
                        return;
                    }
                }
                catch
                {
                    UpdateSyncStatus();
                    return;
                }
            }
            _lastProgress = progress;
            var totalSteps = Math.Max(1, progress.TotalSteps);
            var currentStep = Math.Clamp(progress.CurrentStep, 0, totalSteps);

            // State 3: Determinate Syncing (Strict mutual exclusivity: StatusText Collapsed)
            SyncStatusDot.Visibility = Visibility.Collapsed;
            SyncStatusText.Visibility = Visibility.Collapsed;
            SyncProgressContainer.Visibility = Visibility.Visible;

            SyncProgressBar.Maximum = totalSteps;
            SyncProgressBar.Value = currentStep;
            SyncProgressCounter.Text = $"{LocalizationService.Number(currentStep)}/{LocalizationService.Number(totalSteps)}";
            SyncNowButton.IsEnabled = false;
        });
    }

    private void OnTraktSyncCompleted(object? sender, EventArgs e)
    {
        DispatcherQueue?.TryEnqueue(() =>
        {
            if (!IsLoaded) return;
            UpdateSyncStatus();
        });
    }

    private void OnTraktSyncStateChanged(object? sender, EventArgs e)
    {
        DispatcherQueue?.TryEnqueue(() =>
        {
            if (!IsLoaded) return;
            UpdateSyncStatus();
        });
    }

    private async void SyncNowButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isManualSyncing) return;
        var trakt = AppServices.Trakt;
        if (trakt is null) return;

        var generation = unchecked(++_manualSyncGeneration);
        _isManualSyncing = true;
        _lastProgress = null;

        // State 2: Immediate Indeterminate Syncing
        SyncNowButton.IsEnabled = false;
        SyncStatusDot.Visibility = Visibility.Collapsed;
        SyncProgressContainer.Visibility = Visibility.Collapsed;
        SyncProgressBar.Value = 0;
        SyncProgressCounter.Text = string.Empty;
        SyncStatusText.Text = LocalizationService.Text("TraktStatusSyncing");
        SyncStatusText.Visibility = Visibility.Visible;

        try
        {
            var result = await Task.Run(async () => await trakt.SyncAsync(CancellationToken.None));
            if (result is not null && !result.Success && result.FailureKind != TraktSyncFailureKind.Busy
                && generation == _manualSyncGeneration && IsLoaded)
            {
                AppToastService.Show(
                    LocalizationService.Text(result.FailureKind == TraktSyncFailureKind.NetworkError
                        ? "TraktSyncOfflineError"
                        : "TraktSyncFailedToast"),
                    InfoBarSeverity.Warning);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[TraktSyncCapsule] Manual sync failed: {ex.Message}");
            if (generation == _manualSyncGeneration && IsLoaded)
            {
                AppToastService.Show(LocalizationService.Text("TraktSyncFailedToast"), InfoBarSeverity.Warning);
            }
        }
        finally
        {
            if (generation == _manualSyncGeneration)
            {
                _isManualSyncing = false;
            }

            if (DispatcherQueue?.HasThreadAccess == true)
            {
                if (IsLoaded)
                {
                    UpdateSyncStatus();
                }
            }
            else
            {
                DispatcherQueue?.TryEnqueue(() =>
                {
                    if (!IsLoaded) return;
                    UpdateSyncStatus();
                });
            }
        }
    }
}
