using System;
using TBDMovies.UI.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace TBDMovies.UI.Views;

public sealed partial class MyListsPage
{
    public void FocusSearchBox()
    {
        ScrollActiveGridToTop();
        SearchBox?.Focus(FocusState.Programmatic);
    }

    private DispatcherQueueTimer? _syncRefreshDebounceTimer;

    private void EnsureSyncDebounceTimer()
    {
        if (_syncRefreshDebounceTimer is not null) return;
        _syncRefreshDebounceTimer = DispatcherQueue.CreateTimer();
        _syncRefreshDebounceTimer.Interval = TimeSpan.FromMilliseconds(250);
        _syncRefreshDebounceTimer.IsRepeating = false;
        _syncRefreshDebounceTimer.Tick += (_, _) =>
        {
            _syncRefreshDebounceTimer?.Stop();
            if (!_isActivated || !IsLoaded) return;
            ReloadAfterSync();
        };
    }

    private void ScheduleDebouncedSyncReload()
    {
        EnsureSyncDebounceTimer();
        _syncRefreshDebounceTimer?.Stop();
        _syncRefreshDebounceTimer?.Start();
    }

    public void Deactivate()
    {
        SaveCurrentScrollOffset();
        TraktLoadingRing.IsActive = false;
        TraktLoadingRing.Visibility = Visibility.Collapsed;
        _searchDebounceTimer?.Stop();
        _syncRefreshDebounceTimer?.Stop();
        _syncRefreshDebounceTimer = null;
        AppServices.TraktSyncCompleted -= OnTraktSyncCompleted;
        _isActivated = false;
        _cloudPosterCts?.Cancel();
    }

    private void OnTraktSyncCompleted(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_isActivated || !IsLoaded) return;
            UpdateSyncStatus();
            ScheduleDebouncedSyncReload();
        });
    }
}
