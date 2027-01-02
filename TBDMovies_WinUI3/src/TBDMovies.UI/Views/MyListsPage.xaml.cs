using System.Collections.ObjectModel;
using System.Globalization;
using TBDMovies.Application.Dto;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Services;
using TBDMovies.Application.Trakt;
using TBDMovies.Domain.Library.Personal;
using TBDMovies.Domain.Playback;
using TBDMovies.UI.Controls;
using TBDMovies.UI.Models;
using TBDMovies.UI.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace TBDMovies.UI.Views;

/// <summary>
/// My Lists.
/// <para>
/// System lists include Watch Later, Favorites, active viewings and completed viewing history.
/// Every further tab is a user-created custom list. A custom list is a real catalog row
/// (custom_lists) with a stable id; its display name is
/// only a label, so a rename keeps the list's movies. Membership (custom_list_members) is keyed on that
/// id, so a movie can belong to any number of lists and appears here right after it is added.
/// </para>
/// </summary>
public sealed partial class MyListsPage : Page, ILocalizableView, IActivatableView, IDeactivatableView
{
    private string _selectedKey = "watch-later";
    private string? _notifiedFavoritesLimitAccountId;
    private string _query = string.Empty;

    /// <summary>The user's custom lists for this visit. Reloaded on arrival and after every mutation.</summary>
    private IReadOnlyList<CustomList> _customLists = [];

    /// <summary>The members of the selected list for this visit, so search filters in memory.</summary>
    private IReadOnlyList<ListMediaItem>? _sectionItems;
    private ObservableCollection<ListMediaItem> _displayedItems = new();
    private string? _sectionKey;
    private IReadOnlyList<HomeActivityCard>? _continueItems;
    private IReadOnlyList<WatchHistoryCardRecord>? _historyItems;
    private Exception? _activityReadError;

    /// <summary>Last list-members read failure, rendered as an error state instead of "empty" (B3-M6).</summary>
    private Exception? _listReadError;

    /// <summary>Last custom-lists read failure; the previous tabs/selection are kept while it is set.</summary>
    private Exception? _customListsReadError;

    /// <summary>
    /// True while the header InfoBar shows the custom-lists first-load failure
    /// (review 2026-12-27 #23), so Refresh can hide exactly that bar again and
    /// never clobber an unrelated feedback message.
    /// </summary>
    private bool _customListsErrorBarShown;

    /// <summary>The failure instance the user dismissed; a new failure re-shows the bar.</summary>
    private Exception? _customListsErrorDismissed;

    private Button? _customListsRetryButton;

    /// <summary>
    /// First-load custom-lists failure: the read failed and no previous tabs were
    /// retained, so the custom tabs simply vanish. That state must render as an
    /// error with a retry, not as "no custom lists" (B3-M6, review #23). With
    /// retained tabs the previous selection keeps working and stays silent.
    /// </summary>
    private bool CustomListsFirstLoadFailed =>
        _customListsReadError is not null && _customLists.Count == 0;

    /// <summary>List dialogs currently open, so a double-click cannot queue a second one (B3-M4).</summary>
    private readonly HashSet<string> _listDialogsInFlight = new();

    /// <summary>
    /// Serializes this page's Trakt pushes in click order (B3-M5): each push chains onto the previous
    /// one instead of racing on the thread pool, so a rapid add→remove cannot land reversed.
    /// </summary>
    private Task _traktPushChain = Task.CompletedTask;

    /// <summary>
    /// Registers the push's pending Trakt action synchronously, in click order,
    /// before the push waits its turn in the chain (review 2026-12-27 M2):
    /// exiting while an earlier push is still on the network must not lose the
    /// last click's pending row and resurrect the removed state on next sync.
    /// Custom-list items pass null — the repository already registers their
    /// pending ADD/REMOVE at add/remove time.
    /// </summary>
    private static Action RegisterPending(ITraktUiActions trakt, Action<TraktSyncService> register) =>
        () =>
        {
            if (trakt is TraktSyncService service)
            {
                register(service);
            }
        };

    private void EnqueueTraktPush(Action? registerPending, Func<Task> push)
    {
        // Called on the UI thread in click order; chaining preserves that order end to end.
        try
        {
            registerPending?.Invoke();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MyListsPage] Trakt pending registration failed: {ex.Message}");
        }

        _traktPushChain = _traktPushChain.ContinueWith(
            async _ =>
            {
                try { await push().ConfigureAwait(false); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[MyListsPage] Trakt push failed: {ex.Message}"); }
            },
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default).Unwrap();
    }

    /// <summary>The custom-list tabs created in code, so a rebuild can remove exactly its own tabs.</summary>
    private readonly List<(RadioButton Tab, TextBlock Label, int ListId)> _dynamicTabs = [];
    private readonly Dictionary<string, double> _scrollOffsetsByKey = new();

    /// <summary>The system tabs raise Checked during XAML parse; the constructor applies the first list.</summary>
    private readonly bool _isReady;
    private bool _isActivated;
    private LibrarySnapshotToken? _lastLoadedSnapshot = null;

    /// <summary>Guards so rebuilding tabs and syncing the selection do not re-enter the Checked handler.</summary>
    private bool _rebuilding;
    private bool _syncing;
    private bool _unwatchedOnly;
    private string _sort = "order";
    private bool _sortDescending = true;
    private long _traktLoadingVisibilityToken;

    private GridView? _currentHeaderOwner;
    private readonly HashSet<ScrollViewer> _hookedScrollViewers = new();

    public MyListsPage()
    {
        this.InitializeComponent();
        _currentHeaderOwner = ListGrid;
        ListGrid.ContainerContentChanging += (_, e) => OnCardContainerContentChanging(e);
        ContinueGrid.ContainerContentChanging += (_, e) => OnCardContainerContentChanging(e);
        HistoryGrid.ContainerContentChanging += (_, e) => OnCardContainerContentChanging(e);
        _isReady = true;
        Invalidate();
        ApplyLocalization();
        Loaded += OnMyListsPageLoaded;
        Unloaded += OnMyListsPageUnloaded;
    }

    private static void OnCardContainerContentChanging(ContainerContentChangingEventArgs e)
    {
        if (e.InRecycleQueue)
        {
            // A recycled container must not keep the previous item's hover lift.
            TBDMovies.UI.Helpers.MotionHelper.ResetHoverLift(e.ItemContainer);
        }
        else
        {
            TBDMovies.UI.Helpers.MotionHelper.AttachHoverLift(e.ItemContainer);
        }
    }

    private void MyListsGrid_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is GridView grid)
        {
            HookGridScrollViewer(grid);
            ApplyMyListsLayout(grid);
        }
    }

    private void MyListsGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is GridView grid)
        {
            ApplyMyListsLayout(grid);
        }
    }

    private void MyListsPanel_EffectiveViewportChanged(FrameworkElement sender, EffectiveViewportChangedEventArgs args)
    {
        // All three panels are wired; only the current owner's panel may drive its
        // layout, or a collapsing panel's stale width shrinks the active grid.
        if (_currentHeaderOwner is null
            || !ReferenceEquals(sender, _currentHeaderOwner.ItemsPanelRoot))
        {
            return;
        }
        if (double.IsFinite(args.EffectiveViewport.Width) && args.EffectiveViewport.Width > 0)
        {
            ApplyMyListsLayout(_currentHeaderOwner, args.EffectiveViewport.Width);
        }
    }

    private void ApplyMyListsLayout(GridView grid, double viewportWidth = double.NaN)
    {
        if (grid.Visibility != Visibility.Visible || grid.ActualWidth <= 0
            || grid.ItemsPanelRoot is not ItemsWrapGrid panel)
        {
            return;
        }

        var available = grid.ActualWidth - grid.Padding.Left - grid.Padding.Right;
        if (double.IsFinite(viewportWidth) && viewportWidth > 0)
        {
            available = Math.Min(available, viewportWidth);
        }

        var metrics = LibraryPosterLayout.Calculate(available);
        var cellWidth = metrics.CellWidth;
        var cellHeight = ReferenceEquals(grid, HistoryGrid)
            ? metrics.ShowCellHeight + 20.0
            : metrics.ShowCellHeight;

        if (!double.IsFinite(panel.ItemWidth) || Math.Abs(panel.ItemWidth - cellWidth) > 0.5)
        {
            panel.ItemWidth = cellWidth;
        }
        if (!double.IsFinite(panel.ItemHeight) || Math.Abs(panel.ItemHeight - cellHeight) > 0.5)
        {
            panel.ItemHeight = cellHeight;
        }
    }

    private ScrollViewer? _activeScrollViewer;

    private void HookGridScrollViewer(GridView grid)
    {
        var sv = FindDescendantScrollViewer(grid);
        if (sv is null) return;
        if (_hookedScrollViewers.Add(sv))
        {
            sv.ViewChanged += ActiveGridScrollViewer_ViewChanged;
        }
        if (grid == _currentHeaderOwner)
        {
            _activeScrollViewer = sv;
            UpdateScrollToTopVisibility(sv.VerticalOffset);
        }
    }

    private void ActiveGridScrollViewer_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (sender is not ScrollViewer sv || !ReferenceEquals(sv, _activeScrollViewer)) return;
        UpdateScrollToTopVisibility(sv.VerticalOffset);
    }

    private void AttachHeaderToGrid(GridView target)
    {
        if (_currentHeaderOwner != target)
        {
            if (_currentHeaderOwner is not null)
            {
                _currentHeaderOwner.Header = null;
                _currentHeaderOwner.Footer = null;
            }
            target.Header = PageHeaderPanel;
            target.Footer = PageFooterPanel;
            _currentHeaderOwner = target;
        }
        target.Visibility = Visibility.Visible;
        HookGridScrollViewer(target);
        ApplyMyListsLayout(target);
        _activeScrollViewer = FindDescendantScrollViewer(target);
        UpdateScrollToTopVisibility(_activeScrollViewer?.VerticalOffset ?? 0.0);
    }

    private void UpdateScrollToTopVisibility(double verticalOffset)
    {
        var target = verticalOffset > 320.0 ? Visibility.Visible : Visibility.Collapsed;
        if (ScrollToTopButton.Visibility != target)
        {
            ScrollToTopButton.Visibility = target;
        }
    }

    private void ScrollActiveGridToTop(bool disableAnimation = false)
    {
        if (_currentHeaderOwner is null) return;
        FindDescendantScrollViewer(_currentHeaderOwner)?.ChangeView(
            horizontalOffset: null,
            verticalOffset: 0.0,
            zoomFactor: null,
            disableAnimation: disableAnimation);
        if (disableAnimation)
        {
            UpdateScrollToTopVisibility(0.0);
        }
    }

    private void ScrollToTopButton_Click(object sender, RoutedEventArgs e)
    {
        ScrollActiveGridToTop();
    }

    private void OnMyListsPageLoaded(object sender, RoutedEventArgs e)
    {
        if (_traktLoadingVisibilityToken == 0)
        {
            _traktLoadingVisibilityToken = TraktLoadingRing.RegisterPropertyChangedCallback(
                UIElement.VisibilityProperty,
                OnTraktLoadingVisibilityChanged);
        }

        SyncLoadingSkeletonVisibility();
    }

    private void OnMyListsPageUnloaded(object sender, RoutedEventArgs e)
    {
        if (_traktLoadingVisibilityToken != 0)
        {
            TraktLoadingRing.UnregisterPropertyChangedCallback(
                UIElement.VisibilityProperty,
                _traktLoadingVisibilityToken);
            _traktLoadingVisibilityToken = 0;
        }

        foreach (var sv in _hookedScrollViewers)
        {
            sv.ViewChanged -= ActiveGridScrollViewer_ViewChanged;
        }
        _hookedScrollViewers.Clear();
        _activeScrollViewer = null;

        SetSkeletonCardsAnimating(false);
        Deactivate();
    }

    private void OnTraktLoadingVisibilityChanged(DependencyObject sender, DependencyProperty dp)
    {
        SyncLoadingSkeletonVisibility();
    }

    private void SyncLoadingSkeletonVisibility()
    {
        var isLoading = TraktLoadingRing.Visibility == Visibility.Visible;
        LoadingSkeletonOverlay.Visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;
        SetSkeletonCardsAnimating(isLoading);
    }

    private void SetSkeletonCardsAnimating(bool isAnimating)
    {
        foreach (var child in LoadingSkeletonPanel.Children)
        {
            if (child is SkeletonCard card)
            {
                card.IsAnimating = isAnimating;
            }
        }
    }

    public event EventHandler<MovieRecord>? MovieSelected;

    public event EventHandler<TVShowRecord>? ShowSelected;

    protected override void OnNavigatedFrom(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        SaveCurrentScrollOffset();
        base.OnNavigatedFrom(e);
    }

    private ScrollViewer? FindDescendantScrollViewer(DependencyObject element) => UiVisualTreeHelper.FindDescendantScrollViewer(element);

    private GridView GetActiveGridForKey(string key) => key switch
    {
        "continue-watching" => ContinueGrid,
        "recently-watched" => HistoryGrid,
        _ => ListGrid,
    };

    private void SaveCurrentScrollOffset()
    {
        var grid = GetActiveGridForKey(_selectedKey);
        if (grid is null || grid.Visibility != Visibility.Visible) return;
        var sv = FindDescendantScrollViewer(grid);
        if (sv is not null)
        {
            _scrollOffsetsByKey[_selectedKey] = sv.VerticalOffset;
        }
    }

    private void RestoreScrollOffset(string key, GridView grid)
    {
        if (!_scrollOffsetsByKey.TryGetValue(key, out var offset) || offset <= 0)
        {
            return;
        }

        DispatcherQueue?.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (_selectedKey != key || grid.Visibility != Visibility.Visible) return;
            var sv = FindDescendantScrollViewer(grid);
            sv?.ChangeView(horizontalOffset: null, verticalOffset: offset, zoomFactor: null, disableAnimation: true);
        });
    }

    /// <summary>Every arrival re-reads the custom lists and the selected section from the catalog.</summary>
    public void Activate()
    {
        _isActivated = true;
        AppServices.TraktSyncCompleted -= OnTraktSyncCompleted;
        AppServices.TraktSyncCompleted += OnTraktSyncCompleted;

        var currentSnapshot = AppServices.LibrarySnapshot;
        if (_lastLoadedSnapshot.HasValue && _lastLoadedSnapshot.Value == currentSnapshot)
        {
            UpdateSyncStatus();
            RestoreScrollOffset(_selectedKey, GetActiveGridForKey(_selectedKey));
            return;
        }

        Invalidate();
        RebuildTabs();
        Refresh();
        UpdateSyncStatus();
        _lastLoadedSnapshot = currentSnapshot;
    }

    public void UpdateSyncStatus()
    {
        TraktSync.UpdateSyncStatus();
        var state = AppServices.IsAvailable ? AppServices.Trakt?.GetSyncState() : null;
        var isTraktConnected = state?.AuthState.IsConnected == true;
        ConnectTraktButton.Visibility = isTraktConnected ? Visibility.Collapsed : Visibility.Visible;
        if (state is { FavoritesLimitReached: true } && state.AuthState.IsConnected)
        {
            var accountId = state.CurrentAccountId ?? string.Empty;
            TraktFavoritesLimitInfoBar.Message = LocalizationService.Text("TraktFavoritesLimitReached");
            if (!string.Equals(_notifiedFavoritesLimitAccountId, accountId, StringComparison.Ordinal))
            {
                _notifiedFavoritesLimitAccountId = accountId;
                TraktFavoritesLimitInfoBar.Visibility = Visibility.Visible;
                TraktFavoritesLimitInfoBar.IsOpen = true;
            }
        }
        else
        {
            _notifiedFavoritesLimitAccountId = null;
            TraktFavoritesLimitInfoBar.IsOpen = false;
            TraktFavoritesLimitInfoBar.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>Drops the per-visit caches: the custom lists and the loaded section.</summary>
    private void Invalidate()
    {
        _customLists = _isActivated ? LoadCustomLists() : Array.Empty<CustomList>();
        _sectionItems = null;
        _sectionKey = null;
        _continueItems = null;
        _historyItems = null;
        _activityReadError = null;
        _listReadError = null;
    }

    private static bool CustomListsChanged(IReadOnlyList<CustomList> previous, IReadOnlyList<CustomList> next)
    {
        if (previous.Count != next.Count) return true;
        for (int i = 0; i < previous.Count; i++)
        {
            var p = previous[i];
            var n = next[i];
            if (p.Id != n.Id || !string.Equals(p.Name, n.Name, StringComparison.Ordinal) || p.TraktListId != n.TraktListId)
                return true;
        }
        return false;
    }

    private static MyListsDiffService.ListMediaItemDiffState ToDiffState(ListMediaItem item) => new(
        item.IsShow,
        item.Movie?.Id,
        item.Show?.Id,
        item.TmdbId,
        item.IsLocal,
        item.ShowLocalBadge,
        item.Year,
        item.Title,
        item.LocalBadgeText);

    internal static bool ItemsMatch(ListMediaItem a, ListMediaItem b) =>
        MyListsDiffService.ItemsMatch(ToDiffState(a), ToDiffState(b));

    internal static bool AreItemsMatchingInOrder(IReadOnlyList<ListMediaItem> fresh, IList<ListMediaItem> current)
    {
        if (fresh.Count != current.Count) return false;
        var freshStates = new MyListsDiffService.ListMediaItemDiffState[fresh.Count];
        var currentStates = new MyListsDiffService.ListMediaItemDiffState[current.Count];
        for (int i = 0; i < fresh.Count; i++) freshStates[i] = ToDiffState(fresh[i]);
        for (int i = 0; i < current.Count; i++) currentStates[i] = ToDiffState(current[i]);
        return MyListsDiffService.AreItemsMatchingInOrder(freshStates, currentStates);
    }

    private void ReloadAfterSync()
    {
        var previousLists = _customLists;
        _customLists = _isActivated ? LoadCustomLists() : Array.Empty<CustomList>();
        if (CustomListsChanged(previousLists, _customLists))
        {
            // The list set changed, so cached section items may miss new members of the open
            // list (B3-M1): drop the section cache before refreshing, like the unchanged path.
            _sectionItems = null;
            _sectionKey = null;
            RebuildTabs();
            Refresh();
            return;
        }

        // F8: Suppress ItemsSource reassignment if active list items match displayed items in exact order
        if (_selectedKey is not ("continue-watching" or "recently-watched"))
        {
            var definitions = Definitions;
            var definition = definitions.FirstOrDefault(list => list.Key == _selectedKey) ?? definitions[0];
            if (definition.Key == _selectedKey && LoadItems(definition) is { } freshItems)
            {
                var queryItems = _query.Length == 0
                    ? freshItems
                    : freshItems.Where(item => MediaTitleSearch.Matches(item.Title, item.CanonicalTitle, item.Year, _query)).ToArray();

                // The diff state does not carry watched/rating, so a sync that only flips those
                // must not be suppressed either (B3-M3).
                if (_displayedItems is not null && AreItemsMatchingInOrder(queryItems, _displayedItems)
                    && queryItems.Count == _displayedItems.Count
                    && queryItems.Zip(_displayedItems).All(pair =>
                        IsListItemWatched(pair.First) == IsListItemWatched(pair.Second)
                        && GetListItemRating(pair.First) == GetListItemRating(pair.Second)))
                {
                    _sectionItems = freshItems;
                    _sectionKey = definition.Key;
                    return;
                }
            }
        }

        Invalidate();
        Refresh();
    }

    private IReadOnlyList<CustomList> LoadCustomLists()
    {
        try
        {
            var lists = AppServices.Personal.ListCustomLists();
            _customListsReadError = null;
            return lists;
        }
        catch (Exception error)
        {
            // A failed read is not "no lists" (B3-M6): keep the previous tabs and selection
            // instead of vanishing every custom list and resetting to watch-later.
            _customListsReadError = error;
            return _customLists;
        }
    }

    public void ApplyLocalization()
    {
        Invalidate();
        FlowDirection = LocalizationService.FlowDirection;
        PageTitleText.Text = LocalizationService.Text("MyLists");
        NewListButtonText.Text = LocalizationService.Text("NewList");
        var importCsvLabel = LocalizationService.Text("ImportCsv");
        ImportCsvButtonText.Text = importCsvLabel;
        ToolTipService.SetToolTip(ImportCsvButton, importCsvLabel);
        ImportCsvButton.SetValue(Microsoft.UI.Xaml.Automation.AutomationProperties.NameProperty, importCsvLabel);
        TraktSync.ApplyLocalization();
        ConnectTraktButtonText.Text = LocalizationService.Text("ConnectTraktAction");
        AddMoviesButtonText.Text = LocalizationService.Text("AddMedia");
        RenameListMenuItem.Text = LocalizationService.Text("Rename") ?? "Rename";
        DeleteListMenuItem.Text = LocalizationService.Text("Delete") ?? "Delete";
        var moreOptionsLabel = LocalizationService.Text("MoreOptions");
        ToolTipService.SetToolTip(ListMoreOptionsButton, moreOptionsLabel);
        AutomationProperties.SetName(ListMoreOptionsButton, moreOptionsLabel);
        ListMoreOptionsButton.SetValue(Microsoft.UI.Xaml.Automation.AutomationProperties.NameProperty, moreOptionsLabel);
        ListMoreOptionsMenuFlyout.Placement = LocalizationService.FlowDirection == FlowDirection.RightToLeft
            ? FlyoutPlacementMode.BottomEdgeAlignedLeft
            : FlyoutPlacementMode.BottomEdgeAlignedRight;
        SortMenuFlyout.Placement = ListMoreOptionsMenuFlyout.Placement;
        UnwatchedOnlyToggleText.Text = LocalizationService.Text("UnwatchedOnly");
        var randomLabel = LocalizationService.Text("PickRandomUnwatched");
        ToolTipService.SetToolTip(RandomPickerButton, randomLabel);
        AutomationProperties.SetName(RandomPickerButton, randomLabel);
        RandomPickerButton.SetValue(Microsoft.UI.Xaml.Automation.AutomationProperties.NameProperty, randomLabel);
        var backToTopLabel = LocalizationService.Text("BackToTop");
        ToolTipService.SetToolTip(ScrollToTopButton, backToTopLabel);
        AutomationProperties.SetName(ScrollToTopButton, backToTopLabel);
        ScrollToTopButton.SetValue(Microsoft.UI.Xaml.Automation.AutomationProperties.NameProperty, backToTopLabel);
        SortOrderItem.Text = LocalizationService.Text("SortListOrder");
        SortTitleItem.Text = LocalizationService.Text("Title");
        SortYearItem.Text = LocalizationService.Text("Year");
        SortRatingItem.Text = LocalizationService.Text("Rating");
        SortAscendingItem.Text = LocalizationService.Text("SortAscending");
        SortDescendingItem.Text = LocalizationService.Text("SortDescending");
        UpdateSortSelectionUI();
        UpdateSortButtonText();
        SearchBox.PlaceholderText = $"{LocalizationService.Text("SearchLists")} (Ctrl+F)";
        LocalizeSystemTabs();
        RebuildTabs();
        Refresh();
    }

    /// <summary>The built-in sections, then one per user-created custom list.</summary>
    private IReadOnlyList<MediaListDefinition> Definitions
    {
        get
        {
            List<MediaListDefinition> definitions =
            [
                new("watch-later", "WatchLater", true),
                new("favorites", "Favorites", true),
                new("continue-watching", "ContinueWatching", true),
                new("recently-watched", "RecentlyWatched", true),
            ];

            foreach (var list in _customLists)
            {
                definitions.Add(new(CustomKey(list.Id), list.Name, false));
            }

            return definitions;
        }
    }

    private static string CustomKey(int id) => "custom:" + id.ToString(CultureInfo.InvariantCulture);

    private static int? ParseCustomKey(string key) =>
        key.StartsWith("custom:", StringComparison.Ordinal) && int.TryParse(key.AsSpan(7), out var id)
            ? id
            : null;

    private (RadioButton Tab, TextBlock Label, string Key)[] SystemTabs =>
    [
        (WatchLaterItem, WatchLaterLabel, "watch-later"),
        (FavoritesItem, FavoritesLabel, "favorites"),
        (ContinueWatchingItem, ContinueWatchingLabel, "continue-watching"),
        (RecentlyWatchedItem, RecentlyWatchedLabel, "recently-watched"),
    ];

    private void LocalizeSystemTabs()
    {
        FavoritesLabel.Text = LocalizationService.Text("Favorites");
        WatchLaterLabel.Text = LocalizationService.Text("WatchLater");
        ContinueWatchingLabel.Text = LocalizationService.Text("ContinueWatching");
        RecentlyWatchedLabel.Text = LocalizationService.Text("RecentlyWatched");
    }

    /// <summary>
    /// Rebuilds the custom-list tabs from <see cref="_customLists" />. Each rebuild removes only the tabs
    /// it added last time and attaches fresh handlers, so no tab or subscription is duplicated.
    /// </summary>
    private void ConnectTraktButton_Click(object sender, RoutedEventArgs e) =>
        AppToastService.Navigate("settings:trakt");

    private void RebuildTabs()
    {
        if (_dynamicTabs.Count == _customLists.Count)
        {
            var unchanged = true;
            for (var i = 0; i < _customLists.Count; i++)
            {
                if (_dynamicTabs[i].ListId != _customLists[i].Id)
                {
                    unchanged = false;
                    break;
                }
            }

            if (unchanged)
            {
                for (var i = 0; i < _customLists.Count; i++)
                {
                    if (!string.Equals(_dynamicTabs[i].Label.Text, _customLists[i].Name, StringComparison.Ordinal))
                    {
                        _dynamicTabs[i].Label.Text = _customLists[i].Name;
                    }
                }
                TabsSeparator.Visibility = _customLists.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                return;
            }
        }

        _rebuilding = true;
        foreach (var (tab, _, _) in _dynamicTabs)
        {
            ListSelector.Children.Remove(tab);
        }

        _dynamicTabs.Clear();
        ListSelector.Children.Remove(NewListButton);
        ListSelector.Children.Remove(ImportCsvButton);

        foreach (var list in _customLists)
        {
            var label = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Text = list.Name };

            var tab = new RadioButton
            {
                GroupName = "MyListsSelector",
                Style = (Style)App.Current.Resources["TabPillItemStyle"],
                Tag = CustomKey(list.Id),
                Content = label,
            };
            tab.Checked += ListTab_Checked;
            ListSelector.Children.Add(tab);
            _dynamicTabs.Add((tab, label, list.Id));
        }

        ListSelector.Children.Add(NewListButton);
        ListSelector.Children.Add(ImportCsvButton);
        TabsSeparator.Visibility = _customLists.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        _rebuilding = false;
    }

    private void Refresh()
    {
        TraktLoadingRing.IsActive = false;
        TraktLoadingRing.Visibility = Visibility.Collapsed;
        SyncLoadingSkeletonVisibility();
        UpdateSyncStatus();
        AddMoviesButtonText.Text = LocalizationService.Text("AddMedia");
        AddMoviesButton.IsEnabled = true;
        var definitions = Definitions;
        var definition = definitions.FirstOrDefault(list => list.Key == _selectedKey) ?? definitions[0];
        _selectedKey = definition.Key;
        SyncSelectedTab();

        _activityReadError = null;
        var isActivity = definition.Key is "continue-watching" or "recently-watched";
        var isCustom = !definition.IsSystem;
        AddMoviesButton.Visibility = isActivity ? Visibility.Collapsed : Visibility.Visible;
        var listToolsVisibility = isActivity ? Visibility.Collapsed : Visibility.Visible;
        UnwatchedOnlyToggle.Visibility = listToolsVisibility;
        SortButton.Visibility = listToolsVisibility;
        RandomPickerButton.Visibility = listToolsVisibility;
        ListMoreOptionsButton.Visibility = isCustom ? Visibility.Visible : Visibility.Collapsed;

        if (!_isActivated)
        {
            AttachHeaderToGrid(ListGrid);
            ListGrid.ItemsSource = Array.Empty<ListMediaItem>();
            ListGrid.Visibility = Visibility.Visible;
            ContinueGrid.Visibility = Visibility.Collapsed;
            HistoryGrid.Visibility = Visibility.Collapsed;
            EmptyState.Visibility = Visibility.Collapsed;
            ListCountText.Visibility = Visibility.Collapsed;
            return;
        }

        UpdateCustomListsErrorBar();

        if (isActivity)
        {
            if (definition.Key == "continue-watching")
            {
                AttachHeaderToGrid(ContinueGrid);
                ListGrid.Visibility = Visibility.Collapsed;
                HistoryGrid.Visibility = Visibility.Collapsed;
                var activity = BuildContinueItems();
                var filtered = FilterActivity(activity).ToArray();
                ContinueGrid.ItemsSource = filtered;
                var filteredCount = filtered.Length;
                ListCountText.Text = FormatCount(filteredCount);
                ListCountText.Visibility = filteredCount == 0 ? Visibility.Collapsed : Visibility.Visible;
                EmptyState.Visibility = filteredCount == 0 ? Visibility.Visible : Visibility.Collapsed;
                SetActivityEmptyState(filteredCount);
                if (filteredCount > 0) RestoreScrollOffset(definition.Key, ContinueGrid);
                else ScrollActiveGridToTop(disableAnimation: true);
            }
            else
            {
                AttachHeaderToGrid(HistoryGrid);
                ListGrid.Visibility = Visibility.Collapsed;
                ContinueGrid.Visibility = Visibility.Collapsed;
                var history = BuildHistoryItems();
                var filtered = FilterActivity(history).ToArray();
                HistoryGrid.ItemsSource = filtered;
                var filteredCount = filtered.Length;
                ListCountText.Text = FormatCount(filteredCount);
                ListCountText.Visibility = filteredCount == 0 ? Visibility.Collapsed : Visibility.Visible;
                EmptyState.Visibility = filteredCount == 0 ? Visibility.Visible : Visibility.Collapsed;
                SetActivityEmptyState(filteredCount);
                if (filteredCount > 0) RestoreScrollOffset(definition.Key, HistoryGrid);
                else ScrollActiveGridToTop(disableAnimation: true);
            }
            return;
        }

        AttachHeaderToGrid(ListGrid);
        ContinueGrid.Visibility = Visibility.Collapsed;
        HistoryGrid.Visibility = Visibility.Collapsed;
        var items = BuildItems(definition);
        _displayedItems = new ObservableCollection<ListMediaItem>(items);
        ListGrid.ItemsSource = _displayedItems;
        ListCountText.Text = FormatCount(items.Count);
        ListCountText.Visibility = items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

        var isEmpty = items.Count == 0;
        EmptyState.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;

        if (!isEmpty)
        {
            RestoreScrollOffset(definition.Key, ListGrid);
            _ = HydrateCloudPostersAsync(_displayedItems);
            return;
        }

        // A failed read must not look like an empty list (B3-M6): the user could delete a
        // list that only appears empty. Show the error with a retry, like the activity path.
        // The custom-lists first-load failure takes precedence: its tabs are missing
        // entirely, which "ListEmpty / AddMovies" would misrepresent (review #23).
        if (CustomListsFirstLoadFailed)
        {
            SetEmptyStateError(_customListsReadError!);
            ScrollActiveGridToTop(disableAnimation: true);
            return;
        }

        if (_listReadError is { } readError)
        {
            SetEmptyStateError(readError);
            ScrollActiveGridToTop(disableAnimation: true);
            return;
        }

        var isFiltered = _query.Length > 0 || _unwatchedOnly;
        EmptyState.Kind = isFiltered ? Controls.EmptyStateKind.NoResults : Controls.EmptyStateKind.EmptyLists;
        EmptyState.Title = LocalizationService.Text(isFiltered ? "NoResults" : "ListEmpty");
        EmptyState.Message = LocalizationService.Text(
            isFiltered ? "NoResultsHelp" : isCustom ? "CustomListEmptyHelp" : "ListEmptyHelp");

        // The empty-state action clears active search/filters while filtered, and otherwise opens the picker for
        // every list type.
        if (isFiltered)
        {
            EmptyState.ActionText = LocalizationService.Text(_unwatchedOnly ? "ClearFilters" : "ClearSearch");
            EmptyState.IsActionVisible = true;
        }
        else
        {
            EmptyState.ActionText = LocalizationService.Text("AddMovies");
            EmptyState.IsActionVisible = true;
        }

        // Header + EmptyState live inside the grid; a retained deep offset would
        // leave both scrolled off-screen.
        ScrollActiveGridToTop(disableAnimation: true);
    }

    /// <summary>Checks the tab that matches the selected key without re-entering the Checked handler.</summary>
    private void SyncSelectedTab()
    {
        _syncing = true;
        foreach (var (tab, _, key) in SystemTabs)
        {
            if (key == _selectedKey && tab.IsChecked != true) tab.IsChecked = true;
        }

        foreach (var (tab, _, id) in _dynamicTabs)
        {
            if (CustomKey(id) == _selectedKey && tab.IsChecked != true) tab.IsChecked = true;
        }


        _syncing = false;
    }

    private IReadOnlyList<ListMediaItem> BuildItems(MediaListDefinition definition)
    {
        IEnumerable<ListMediaItem> items = SectionItems(definition);
        if (_unwatchedOnly)
        {
            items = items.Where(item => !IsListItemWatched(item));
        }

        if (_query.Length > 0)
        {
            items = items.Where(item =>
                MediaTitleSearch.Matches(item.Title, item.CanonicalTitle, item.Year, _query));
        }

        items = _sort switch
        {
            "title" => _sortDescending
                ? items.OrderByDescending(GetListItemTitle, StringComparer.CurrentCultureIgnoreCase)
                : items.OrderBy(GetListItemTitle, StringComparer.CurrentCultureIgnoreCase),
            "year" => _sortDescending
                ? items.OrderByDescending(GetListItemYear).ThenBy(GetListItemTitle, StringComparer.CurrentCultureIgnoreCase)
                : items.OrderBy(GetListItemYear).ThenBy(GetListItemTitle, StringComparer.CurrentCultureIgnoreCase),
            "rating" => _sortDescending
                ? items.OrderByDescending(GetListItemRating).ThenBy(GetListItemTitle, StringComparer.CurrentCultureIgnoreCase)
                : items.OrderBy(GetListItemRating).ThenBy(GetListItemTitle, StringComparer.CurrentCultureIgnoreCase),
            _ => items,
        };

        return items.ToArray();
    }

    private static bool IsListItemWatched(ListMediaItem item) =>
        item.Movie?.Watched ?? item.Show?.Watched ?? false;

    private static string GetListItemTitle(ListMediaItem item) =>
        item.Movie?.Title ?? item.Show?.Title ?? string.Empty;

    private static int GetListItemYear(ListMediaItem item) =>
        item.Movie?.Year ?? item.Show?.Year ?? 0;

    private static double GetListItemRating(ListMediaItem item) =>
        item.Movie?.Rating ?? item.Show?.Rating ?? 0;

    private string FormatCount(int count) => count == 1
        ? $"{LocalizationService.Number(count)} {LocalizationService.Text("ItemSingular")}"
        : $"{LocalizationService.Number(count)} {LocalizationService.Text("Items")}";

    private void SetActivityEmptyState(int count)
    {
        if (count != 0) return;
        if (_activityReadError is { } error)
        {
            SetEmptyStateError(error);
            return;
        }
        if (CustomListsFirstLoadFailed)
        {
            SetEmptyStateError(_customListsReadError!);
            return;
        }
        var searching = _query.Length > 0;
        EmptyState.Kind = searching ? Controls.EmptyStateKind.NoResults : Controls.EmptyStateKind.EmptyLists;
        EmptyState.Title = LocalizationService.Text(searching ? "NoResults" : "NothingWatched");
        EmptyState.Message = LocalizationService.Text(searching ? "NoResultsHelp" : "NothingWatchedHelp");
        EmptyState.ActionText = searching ? LocalizationService.Text("ClearSearch") : string.Empty;
        EmptyState.IsActionVisible = searching;
    }

    public void SelectSystemList(string key)
    {
        if (key is not ("watch-later" or "favorites" or "continue-watching" or "recently-watched")) return;
        _selectedKey = key;
        _query = string.Empty;
        SearchBox.Text = string.Empty;
        Refresh();
    }

    public void SelectCustomList(int listId)
    {
        if (listId <= 0) return;
        _selectedKey = CustomKey(listId);
        _query = string.Empty;
        SearchBox.Text = string.Empty;
        Refresh();
    }

    private IReadOnlyList<HomeActivityCard> BuildContinueItems()
    {
        if (_continueItems is not null) return _continueItems;
        try { return _continueItems = AppServices.ViewingActivity.ListActive(100).Select(item => new HomeActivityCard(item)).ToArray(); }
        catch (Exception error) { _activityReadError = error; return Array.Empty<HomeActivityCard>(); }
    }

    private IReadOnlyList<WatchHistoryCardRecord> BuildHistoryItems()
    {
        if (_historyItems is not null) return _historyItems;
        try { return _historyItems = AppServices.ViewingActivity.ListRecentCompleted(100).Select(ToHistoryCard).ToArray(); }
        catch (Exception error) { _activityReadError = error; return Array.Empty<WatchHistoryCardRecord>(); }
    }

    private IEnumerable<object> FilterActivity<T>(IReadOnlyList<T> source) where T : class
    {
        if (_query.Length == 0) return source.Cast<object>();
        return source.Where(item => item switch
        {
            HomeActivityCard card => card.Title.Contains(_query, StringComparison.CurrentCultureIgnoreCase) || card.SecondaryLine.Contains(_query, StringComparison.CurrentCultureIgnoreCase),
            WatchHistoryCardRecord card => card.Title.Contains(_query, StringComparison.CurrentCultureIgnoreCase) || card.Context.Contains(_query, StringComparison.CurrentCultureIgnoreCase),
            _ => false,
        }).Cast<object>();
    }

    private static WatchHistoryCardRecord ToHistoryCard(WatchHistoryItem item) => new(
        item.Id, item.MediaKind, item.MovieId, item.ShowId,
        item.MediaKind == WatchEventMediaKind.Episode && !string.IsNullOrWhiteSpace(item.ShowTitle) ? item.ShowTitle : item.Title,
        item.MediaKind == WatchEventMediaKind.Episode && item.SeasonNumber is int season && item.EpisodeNumber is int episode
            ? LocalizationService.Digits(LocalizationService.Format("HomeContinueEpisodeFormat", season, episode, item.Title))
            : item.Year is int year ? LocalizationService.Digits(year.ToString(CultureInfo.InvariantCulture)) : string.Empty,
        LocalizationService.Digits(item.WatchedAt.ToLocalTime().ToString("d", LocalizationService.Culture)), item.IsAvailable,
        item.IsAvailable ? string.Empty : LocalizationService.Text("Unavailable"),
        new[] { item.PosterReference, item.ArtworkReference, item.BackdropReference },
        item.Year);

    private void ActivityGrid_ItemClick(object sender, ItemClickEventArgs e)
    {
        try
        {
            if (e.ClickedItem is not (HomeActivityCard or WatchHistoryCardRecord)) return;
            (int? MovieId, int? ShowId) identity = e.ClickedItem switch
            {
                HomeActivityCard activity => (activity.MovieId, activity.ShowId),
                WatchHistoryCardRecord history => (
                    history.MediaKind == WatchEventMediaKind.Movie ? history.MovieId : null,
                    history.MediaKind == WatchEventMediaKind.Episode ? history.ShowId : null),
                _ => (null, null),
            };
            if (identity.MovieId is int movieId)
            {
                MovieRecord card;
                try
                {
                    var movie = AppServices.Library.GetMovieItem(movieId);
                    card = LibraryProjection.ToCard(movie);
                }
                catch
                {
                    var fallbackTitle = e.ClickedItem is WatchHistoryCardRecord h ? h.Title
                        : e.ClickedItem is HomeActivityCard a ? a.Title
                        : string.Empty;
                    card = new MovieRecord(movieId, fallbackTitle, 0, string.Empty, 0, [], string.Empty);
                }
                MovieSelected?.Invoke(this, card);
                return;
            }
            if (identity.ShowId is int showId)
            {
                TVShowRecord card;
                try
                {
                    var show = AppServices.Tv.GetShowDetails(showId);
                    card = TvProjection.ToDetails(show);
                }
                catch
                {
                    var fallbackTitle = e.ClickedItem is WatchHistoryCardRecord h ? h.Title
                        : e.ClickedItem is HomeActivityCard a ? a.Title
                        : string.Empty;
                    card = new TVShowRecord(showId, fallbackTitle, 0, [], string.Empty, []);
                }
                ShowSelected?.Invoke(this, card);
                return;
            }
            if (e.ClickedItem is WatchHistoryCardRecord deletedHistory)
            {
                // Orphaned history (title deleted from the library): navigating with id 0
                // would be treated as a cloud title matched by name and could open the wrong
                // remake (B1-M2). Say it is unavailable instead.
                _ = ShowMessageAsync(LocalizationService.Text("Unavailable"), deletedHistory.Title);
            }
        }
        catch (Exception error)
        {
            _ = ReportAsync(error);
        }
    }

    /// <summary>The members of the selected list, read on first use for this visit and reused afterwards.</summary>
    private IReadOnlyList<ListMediaItem> SectionItems(MediaListDefinition definition)
    {
        if (_sectionKey == definition.Key && _sectionItems is not null)
        {
            _listReadError = null;
            return _sectionItems;
        }

        // A read that failed is not cached: the next refresh tries again instead of showing empty.
        if (LoadItems(definition) is not { } items)
        {
            return [];
        }

        _sectionKey = definition.Key;
        _sectionItems = items;
        return items;
    }

    /// <summary>
    /// Reads a list's members. System lists contain movies and TV shows; a custom list holds both kinds
    /// together. Returns null when the catalog could not be read.
    /// </summary>
    private IReadOnlyList<ListMediaItem>? LoadItems(MediaListDefinition definition)
    {
        try
        {
            if (definition.IsSystem)
            {
                var section = definition.Key switch
                {
                    "favorites" => PersonalLibrarySection.Liked,
                    "watch-later" => PersonalLibrarySection.Watchlist,
                    _ => (PersonalLibrarySection?)null,
                };
                if (section is null) return Array.Empty<ListMediaItem>();
                var movies = AppServices.Personal.ListPersonalMovies(section.Value)
                    .Select(LibraryProjection.ToCard)
                    .Select(movie => new ListMediaItem(
                        movie,
                        true,
                        movie.HasLocalFile,
                        LocalizationService.Text(movie.HasLocalFile ? "Local" : "Unavailable"),
                        int.TryParse(movie.ExternalId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var mTmdb) && mTmdb > 0 ? mTmdb : null));
                var shows = AppServices.ShowPersonal.ListShows(section.Value)
                    .Select(TvProjection.ToCard)
                    .Select(show => new ListMediaItem(
                        show,
                        true,
                        show.LocalEpisodeCount > 0,
                        LocalizationService.Text(show.LocalEpisodeCount > 0 ? "Local" : "Unavailable"),
                        int.TryParse(show.ExternalId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sTmdb) && sTmdb > 0 ? sTmdb : null));
                _listReadError = null;
                return movies.Concat(shows).ToArray();
            }

            if (ParseCustomKey(definition.Key) is int id)
            {
                var members = AppServices.Personal.ListCustomListItems(id);
                _listReadError = null;
                return EnrichCustomListItems(members);
            }

            _listReadError = null;
            return Array.Empty<ListMediaItem>();
        }
        catch (Exception error)
        {
            // Surfaced by Refresh as an error state, never as an empty list (B3-M6).
            _listReadError = error;
            return null;
        }
    }

    /// <summary>
    /// Custom-list members must carry the same watched/rating state as system-list cards, or
    /// Unwatched-only, Tonight's Pick and rating sort silently do nothing (B3-H1). The
    /// ListCustomListItems query does not select those fields yet (its SQL lives in
    /// PersonalLibraryRepository), so until it does, enrich here from the catalog projections
    /// the system lists already use. Members whose DTO already carries the state are left alone.
    /// </summary>
    private static IReadOnlyList<ListMediaItem> EnrichCustomListItems(IReadOnlyList<CustomListItem> members)
    {
        Dictionary<int, MovieListItem>? moviesById = null;
        Dictionary<int, MovieListItem>? moviesByTmdb = null;
        Dictionary<int, TvShowListItem>? showsById = null;
        Dictionary<int, TvShowListItem>? showsByTmdb = null;

        if (members.Any(m => m.Kind == CustomListMediaKind.Movie && m.Watched is null))
        {
            var movies = AppServices.Library.ListMoviesIncludingCloud();
            moviesById = movies.GroupBy(m => m.Id).ToDictionary(g => g.Key, g => g.First());
            moviesByTmdb = movies
                .Where(m => int.TryParse(m.ExternalId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var tmdb) && tmdb > 0)
                .GroupBy(m => int.Parse(m.ExternalId!, NumberStyles.Integer, CultureInfo.InvariantCulture))
                .ToDictionary(g => g.Key, g => g.First());
        }

        if (members.Any(m => m.Kind == CustomListMediaKind.Show && m.Watched is null))
        {
            var shows = AppServices.Tv.ListShowsIncludingCloud();
            showsById = shows.GroupBy(s => s.Id).ToDictionary(g => g.Key, g => g.First());
            showsByTmdb = shows
                .Where(s => int.TryParse(s.ExternalId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var tmdb) && tmdb > 0)
                .GroupBy(s => int.Parse(s.ExternalId!, NumberStyles.Integer, CultureInfo.InvariantCulture))
                .ToDictionary(g => g.Key, g => g.First());
        }

        return members.Select(member =>
        {
            MovieListItem? movie = null;
            TvShowListItem? show = null;
            if (member.Kind == CustomListMediaKind.Movie)
            {
                if (member.Id > 0) moviesById?.TryGetValue(member.Id, out movie);
                if (movie is null && member.TmdbId is > 0) moviesByTmdb?.TryGetValue(member.TmdbId.Value, out movie);
            }
            else
            {
                if (member.Id > 0) showsById?.TryGetValue(member.Id, out show);
                if (show is null && member.TmdbId is > 0) showsByTmdb?.TryGetValue(member.TmdbId.Value, out show);
            }

            return ToListItem(member, movie, show);
        }).ToArray();
    }

    private CancellationTokenSource? _cloudPosterCts;

    /// <summary>
    /// Projects a mixed custom-list member (movie or TV show) onto a card item, carrying the
    /// watched/rating state (from the DTO when populated, else the enriched catalog row) so
    /// filtering, picking and rating sort see the truth (B3-H1).
    /// </summary>
    private static ListMediaItem ToListItem(CustomListItem item, MovieListItem? catalogMovie = null, TvShowListItem? catalogShow = null)
    {
        var isCloud = item.IsCloudOnly;
        var badgeText = isCloud ? LocalizationService.Text("CloudItem") : LocalizationService.Text(!item.IsMissing ? "Local" : "OnlineOnly");
        var posterRef = item.PosterReference;
        if (isCloud && string.IsNullOrWhiteSpace(posterRef) && item.TmdbId is int tmdbId && tmdbId > 0)
        {
            posterRef = AppSettingsStore.GetCloudPosterReference(item.Kind == CustomListMediaKind.Show, tmdbId);
        }

        if (item.Kind == CustomListMediaKind.Show)
        {
            // Watched for a show is WatchedEpisodeCount > 0 (same semantics as system lists),
            // so the counts must be real, not the empty-season default.
            var counts = catalogShow is not null
                ? new ShowCounts(catalogShow.SeasonCount, catalogShow.EpisodeCount,
                    catalogShow.EpisodesWithLocalFile, catalogShow.MissingEpisodeCount,
                    catalogShow.WatchedEpisodeCount)
                : item.WatchedEpisodeCount is int watchedEpisodes
                    ? new ShowCounts(0, item.EpisodeCount ?? watchedEpisodes, 0, 0, watchedEpisodes)
                    : item.Watched == true ? new ShowCounts(0, 1, 0, 0, 1) : null;
            var show = new TVShowRecord(
                item.Id, item.Title, item.Year ?? 0, [], string.Empty, [], counts,
                PosterReference: posterRef,
                CustomDisplayTitle: item.CustomDisplayTitle, CanonicalTitle: item.CanonicalTitle,
                ExternalId: item.TmdbId?.ToString(CultureInfo.InvariantCulture),
                Rating: item.Rating ?? catalogShow?.Rating);
            return new ListMediaItem(show, isCloud, !item.IsMissing && !isCloud, badgeText, item.TmdbId);
        }

        var movie = new MovieRecord(
            item.Id, item.Title, item.Year ?? 0, string.Empty,
            item.Rating ?? catalogMovie?.Rating ?? 0, [], string.Empty,
            HasLocalFile: !item.IsMissing && !isCloud, PosterReference: posterRef,
            CustomDisplayTitle: item.CustomDisplayTitle, CanonicalTitle: item.CanonicalTitle,
            Watched: item.Watched ?? catalogMovie?.Watched ?? false,
            ExternalId: item.TmdbId?.ToString(CultureInfo.InvariantCulture));
        return new ListMediaItem(movie, isCloud, !item.IsMissing && !isCloud, badgeText, item.TmdbId);
    }

    private async Task HydrateCloudPostersAsync(IReadOnlyList<ListMediaItem> items)
    {
        _cloudPosterCts?.Cancel();
        _cloudPosterCts?.Dispose();
        var cts = _cloudPosterCts = new CancellationTokenSource();
        var token = cts.Token;

        var missing = items
            .Where(i => i.ShowLocalBadge && i.IsPosterMissing && i.TmdbId is > 0)
            .ToArray();
        if (missing.Length == 0 || !AppServices.IsAvailable || AppServices.Metadata is not { IsConfigured: true })
        {
            return;
        }

        var updates = new Dictionary<(bool IsShow, int TmdbId), string>();
        try
        {
            await Task.Run(async () =>
            {
                foreach (var item in missing)
                {
                    if (token.IsCancellationRequested || item.TmdbId is not int tmdbId || tmdbId <= 0)
                    {
                        break;
                    }

                    var key = (item.IsShow, tmdbId);
                    var posterRef = AppSettingsStore.GetCloudPosterReference(item.IsShow, tmdbId);
                    if (string.IsNullOrWhiteSpace(posterRef))
                    {
                        try
                        {
                            var externalId = tmdbId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                            posterRef = item.IsShow
                                ? (await AppServices.Metadata.GetTvShowAsync(externalId, token).ConfigureAwait(false))?.PosterReference
                                : (await AppServices.Metadata.GetMovieAsync(externalId, token).ConfigureAwait(false))?.PosterReference;
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                        catch
                        {
                            posterRef = null;
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(posterRef))
                    {
                        updates[key] = posterRef!;
                        await AppServices.Poster.EnsurePosterCachedAsync("TMDB", posterRef!, token).ConfigureAwait(false);
                        DispatcherQueue?.TryEnqueue(() =>
                        {
                            if (!token.IsCancellationRequested)
                            {
                                item.UpdatePosterReference(posterRef!);
                            }
                        });
                    }
                }

                if (updates.Count > 0)
                {
                    AppSettingsStore.SaveCloudPosterReferences(updates);
                }
            }, token);
        }
        catch (OperationCanceledException)
        {
            // Expected on navigation away or list switch.
        }
    }

    private int? SelectedListId() => ParseCustomKey(_selectedKey);

    private CustomList? SelectedList() =>
        SelectedListId() is int id ? _customLists.FirstOrDefault(list => list.Id == id) : null;

    private void ListTab_Checked(object sender, RoutedEventArgs e)
    {
        if (!_isReady || _rebuilding || _syncing)
        {
            return;
        }

        if (sender is not RadioButton { Tag: string rawKey })
        {
            return;
        }

        var key = rawKey;
        if (key == _selectedKey)
        {
            return;
        }

        SaveCurrentScrollOffset();
        _selectedKey = key;
        Refresh();
    }

    private DispatcherQueueTimer? _searchDebounceTimer;

    private void EnsureSearchDebounceTimer()
    {
        if (_searchDebounceTimer is not null) return;
        _searchDebounceTimer = DispatcherQueue.CreateTimer();
        _searchDebounceTimer.Interval = TimeSpan.FromMilliseconds(200);
        _searchDebounceTimer.IsRepeating = false;
        _searchDebounceTimer.Tick += (_, _) =>
        {
            _searchDebounceTimer?.Stop();
            if (!_isActivated || !IsLoaded) return;
            _query = SearchBox.Text?.Trim() ?? string.Empty;
            Refresh();
        };
    }

    private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        var text = sender.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(text))
        {
            _searchDebounceTimer?.Stop();
            _query = string.Empty;
            Refresh();
            return;
        }

        EnsureSearchDebounceTimer();
        _searchDebounceTimer?.Stop();
        _searchDebounceTimer?.Start();
    }

    private void EmptyStateAction_Click(object sender, RoutedEventArgs e)
    {
        if (_activityReadError is not null || _listReadError is not null || _customListsReadError is not null)
        {
            Invalidate();
            Refresh();
            return;
        }
        if (_query.Length > 0 || _unwatchedOnly)
        {
            _unwatchedOnly = false;
            UnwatchedOnlyToggle.IsChecked = false;
            _query = string.Empty;
            SearchBox.Text = string.Empty;
            Refresh();
            return;
        }

        if (_selectedKey is "continue-watching" or "recently-watched") return;
        // Membership lists accept explicit movie/show membership through the same picker.
        _ = RunListDialogAsync("add", ShowAddMediaAsync);
    }

    private void ListGrid_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not ListMediaItem item)
        {
            return;
        }

        NavigateToListItem(item);
    }

    private void NavigateToListItem(ListMediaItem item)
    {

        if (item.Show is { } show)
        {
            if (show.Id > 0)
            {
                ShowSelected?.Invoke(this, show);
            }
            else if (item.TmdbId is > 0)
            {
                var localShowId = AppServices.FindShowIdByTmdb(item.TmdbId.Value);
                if (localShowId.HasValue && localShowId.Value > 0)
                {
                    ShowSelected?.Invoke(this, show with { Id = localShowId.Value });
                }
                else
                {
                    var externalId = show.ExternalId ?? item.TmdbId.Value.ToString(CultureInfo.InvariantCulture);
                    ShowSelected?.Invoke(this, show with { ExternalId = externalId });
                }
            }
            else
            {
                ShowSelected?.Invoke(this, show);
            }
        }
        else if (item.Movie is { } movie)
        {
            if (movie.Id > 0)
            {
                MovieSelected?.Invoke(this, movie);
            }
            else if (item.TmdbId is > 0)
            {
                var localMovieId = AppServices.FindMovieIdByTmdb(item.TmdbId.Value);
                if (localMovieId.HasValue && localMovieId.Value > 0)
                {
                    MovieSelected?.Invoke(this, movie with { Id = localMovieId.Value });
                }
                else
                {
                    var externalId = movie.ExternalId ?? item.TmdbId.Value.ToString(CultureInfo.InvariantCulture);
                    MovieSelected?.Invoke(this, movie with { ExternalId = externalId });
                }
            }
            else
            {
                MovieSelected?.Invoke(this, movie);
            }
        }
    }

    private void MediaGrid_ContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (sender is not FrameworkElement grid) return;
        var destinationKey = _selectedKey;
        var resolved = ResolveCard(e, grid);
        var remove = resolved is not null && (destinationKey is "watch-later" or "favorites" || destinationKey.StartsWith("custom:", StringComparison.Ordinal))
            ? new Action(() => RemoveFromSelectedList(resolved, destinationKey))
            : null;
        MediaCardContextMenu.ShowForContext(grid, e, horizontalMovies: false,
            onChanged: () =>
            {
                if (resolved is not null)
                {
                    bool stillInList = true;
                    if (ParseCustomKey(destinationKey) is int listId)
                    {
                        if (resolved.Show is { Id: > 0 } s)
                        {
                            stillInList = AppServices.Personal.GetCustomListIdsForShow(s.Id).Contains(listId);
                        }
                        else if (resolved.Movie is { Id: > 0 } m)
                        {
                            stillInList = AppServices.Personal.GetCustomListIdsForMovie(m.Id).Contains(listId);
                        }
                        else if (resolved.TmdbId is int tmdbId && tmdbId > 0)
                        {
                            var kind = resolved.Show is not null ? CustomListMediaKind.Show : CustomListMediaKind.Movie;
                            stillInList = AppServices.Personal.ListCustomListItems(listId)
                                .Any(item => item.Kind == kind && item.TmdbId == tmdbId);
                        }
                    }
                    else if (destinationKey == "watch-later")
                    {
                        stillInList = resolved.Show is { Id: > 0 } s ? AppServices.ShowPersonal.GetState(s.Id).WatchLater
                                    : resolved.Movie is { Id: > 0 } m ? AppServices.Personal.GetPersonalSnapshot(m.Id).Watchlisted
                                    : true;
                    }
                    else if (destinationKey == "favorites")
                    {
                        stillInList = resolved.Show is { Id: > 0 } s ? AppServices.ShowPersonal.GetState(s.Id).IsFavorite
                                    : resolved.Movie is { Id: > 0 } m ? AppServices.Personal.GetPersonalSnapshot(m.Id).Preference == PersonalPreference.Liked
                                    : true;
                    }

                    if (!stillInList)
                    {
                        RemoveItemInPlace(resolved, destinationKey);
                    }
                }
            },
            removeFromList: remove,
            onOpenMovie: movie => MovieSelected?.Invoke(this, movie),
            onOpenShow: show => ShowSelected?.Invoke(this, show));
    }

    private static ListMediaItem? ResolveCard(ContextRequestedEventArgs e, FrameworkElement owner)
    {
        var element = e.OriginalSource as DependencyObject;
        while (element is not null)
        {
            if (element is FrameworkElement fe && fe.DataContext is ListMediaItem item)
                return item;
            element = VisualTreeHelper.GetParent(element);
        }
        if (!e.TryGetPosition(owner, out _) && FocusManager.GetFocusedElement(owner.XamlRoot) is FrameworkElement focused)
        {
            for (DependencyObject? current = focused; current is not null; current = VisualTreeHelper.GetParent(current))
                if (current is FrameworkElement item && item.DataContext is ListMediaItem listMedia) return listMedia;
        }
        return null;
    }

    private void RemoveFromSelectedList(ListMediaItem item, string destinationKey)
    {
        try
        {
            if (ParseCustomKey(destinationKey) is int listId)
            {
                if (item.Show is { } show)
                {
                    if (show.Id > 0)
                    {
                        AppServices.Personal.RemoveShowFromCustomList(listId, show.Id);
                        var tmdbId = AppServices.GetShowTmdbId(show.Id) ?? item.TmdbId;
                        if (tmdbId is > 0 && AppServices.Trakt is { } trakt)
                        {
                            EnqueueTraktPush(null, () => trakt.PushCustomListItemAsync(listId, TraktMediaKind.Show, tmdbId.Value, false));
                        }
                    }
                    else if (item.TmdbId is > 0)
                    {
                        AppServices.Personal.RemoveCloudMediaFromCustomList(listId, CustomListMediaKind.Show, item.TmdbId.Value);
                        if (AppServices.Trakt is { } trakt)
                        {
                            EnqueueTraktPush(null, () => trakt.PushCustomListItemAsync(listId, TraktMediaKind.Show, item.TmdbId.Value, false));
                        }
                    }
                }
                else if (item.Movie is { } movie)
                {
                    if (movie.Id > 0)
                    {
                        AppServices.Personal.RemoveMovieFromCustomList(listId, movie.Id);
                        var tmdbId = AppServices.GetMovieTmdbId(movie.Id) ?? item.TmdbId;
                        if (tmdbId is > 0 && AppServices.Trakt is { } trakt)
                        {
                            EnqueueTraktPush(null, () => trakt.PushCustomListItemAsync(listId, TraktMediaKind.Movie, tmdbId.Value, false));
                        }
                    }
                    else if (item.TmdbId is > 0)
                    {
                        AppServices.Personal.RemoveCloudMediaFromCustomList(listId, CustomListMediaKind.Movie, item.TmdbId.Value);
                        if (AppServices.Trakt is { } trakt)
                        {
                            EnqueueTraktPush(null, () => trakt.PushCustomListItemAsync(listId, TraktMediaKind.Movie, item.TmdbId.Value, false));
                        }
                    }
                }
            }
            else if (destinationKey == "watch-later")
            {
                if (item.Show is { } show)
                {
                    AppServices.ShowPersonal.SetWatchLater(show.Id, false);
                    int? showTmdbId = (int.TryParse(show.ExternalId, out var parsedId) && parsedId > 0 ? (int?)parsedId : null) ?? AppServices.GetShowTmdbId(show.Id);
                    if (showTmdbId is > 0 && AppServices.Trakt is { } trakt)
                    {
                        EnqueueTraktPush(RegisterPending(trakt, service => service.RegisterPendingShowWatchlist(showTmdbId.Value, false)), () => trakt.PushShowWatchlistAsync(showTmdbId.Value, false));
                    }
                }
                else if (item.Movie is { } movie)
                {
                    AppServices.Personal.RemoveFromWatchlist(movie.Id);
                    var tmdbId = AppServices.GetMovieTmdbId(movie.Id);
                    if (tmdbId is > 0 && AppServices.Trakt is { } trakt)
                    {
                        EnqueueTraktPush(RegisterPending(trakt, service => service.RegisterPendingMovieWatchlist(tmdbId.Value, false)), () => trakt.PushMovieWatchlistAsync(tmdbId.Value, false));
                    }
                }
            }
            else if (destinationKey == "favorites")
            {
                if (item.Show is { } show)
                {
                    AppServices.ShowPersonal.SetFavorite(show.Id, false);
                    int? showTmdbId = (int.TryParse(show.ExternalId, out var parsedId) && parsedId > 0 ? (int?)parsedId : null) ?? AppServices.GetShowTmdbId(show.Id);
                    if (showTmdbId is > 0 && AppServices.Trakt is { } trakt)
                    {
                        EnqueueTraktPush(RegisterPending(trakt, service => service.RegisterPendingShowFavorite(showTmdbId.Value, false)), () => trakt.PushShowFavoriteAsync(showTmdbId.Value, false));
                    }
                }
                else if (item.Movie is { } movie)
                {
                    AppServices.Personal.ClearPersonalPreference(movie.Id);
                    var tmdbId = AppServices.GetMovieTmdbId(movie.Id);
                    if (tmdbId is > 0 && AppServices.Trakt is { } trakt)
                    {
                        EnqueueTraktPush(RegisterPending(trakt, service => service.RegisterPendingMovieFavorite(tmdbId.Value, false)), () => trakt.PushMovieFavoriteAsync(tmdbId.Value, false));
                    }
                }
            }
        }
        catch (Exception error)
        {
            _ = ReportAsync(error);
            return;
        }

        RemoveItemInPlace(item, destinationKey);
    }

    private void RemoveItemInPlace(ListMediaItem item, string destinationKey)
    {
        // Context-menu callbacks fire after awaits; if the user switched lists meanwhile,
        // the current grid belongs to another list and must not lose the item (B3-M2).
        if (!string.Equals(_selectedKey, destinationKey, StringComparison.Ordinal))
        {
            _sectionItems = null;
            _sectionKey = null;
            return;
        }

        if (_sectionItems is not null)
        {
            bool Matches(ListMediaItem x)
            {
                if (ReferenceEquals(x, item)) return true;
                if (item.Show is { } s && x.Show is { } xs)
                {
                    if (s.Id > 0 && xs.Id > 0) return s.Id == xs.Id;
                    if (s.Id <= 0 && xs.Id <= 0 && item.TmdbId is > 0 && x.TmdbId is > 0)
                        return item.TmdbId == x.TmdbId;
                    return false;
                }
                if (item.Movie is { } m && x.Movie is { } xm)
                {
                    if (m.Id > 0 && xm.Id > 0) return m.Id == xm.Id;
                    if (m.Id <= 0 && xm.Id <= 0 && item.TmdbId is > 0 && x.TmdbId is > 0)
                        return item.TmdbId == x.TmdbId;
                    return false;
                }
                return false;
            }

            _sectionItems = _sectionItems.Where(x => !Matches(x)).ToList();
            var targetItem = _displayedItems.FirstOrDefault(Matches);
            if (targetItem is not null)
            {
                _displayedItems.Remove(targetItem);
                targetItem.Dispose();
            }

            var count = _displayedItems.Count;
            ListCountText.Text = FormatCount(count);
            ListCountText.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;

            var isEmpty = count == 0;
            if (isEmpty)
            {
                ListCountText.Visibility = Visibility.Collapsed;
                _ = Task.Run(async () =>
                {
                    await Task.Delay(200);
                    DispatcherQueue?.TryEnqueue(() =>
                    {
                        if (!_isActivated || !IsLoaded || _displayedItems.Count > 0) return;
                        EmptyState.Visibility = Visibility.Visible;
                        ScrollActiveGridToTop(disableAnimation: true);

                        if (CustomListsFirstLoadFailed)
                        {
                            SetEmptyStateError(_customListsReadError!);
                            return;
                        }

                        var isCustom = _selectedKey.StartsWith("custom:", StringComparison.Ordinal);
                        var filtered = _query.Length > 0 || _unwatchedOnly;
                        EmptyState.Kind = filtered ? Controls.EmptyStateKind.NoResults : Controls.EmptyStateKind.EmptyLists;
                        EmptyState.Title = LocalizationService.Text(filtered ? "NoResults" : "ListEmpty");
                        EmptyState.Message = LocalizationService.Text(
                            filtered ? "NoResultsHelp" : isCustom ? "CustomListEmptyHelp" : "ListEmptyHelp");
                        if (filtered)
                        {
                            EmptyState.ActionText = LocalizationService.Text(_unwatchedOnly ? "ClearFilters" : "ClearSearch");
                            EmptyState.IsActionVisible = true;
                        }
                        else
                        {
                            EmptyState.ActionText = LocalizationService.Text("AddMovies");
                            EmptyState.IsActionVisible = true;
                        }
                    });
                });
            }
        }
        else
        {
            Invalidate();
            Refresh();
        }
    }

    /// <summary>
    /// Claims a list dialog before it is shown (B3-M4): a double-click used to queue a second
    /// dialog in the coordinator, replaying stale captures after the first one finished
    /// (second delete confirm, second add picker re-adding the same picks).
    /// </summary>
    private async Task RunListDialogAsync(string key, Func<Task> action)
    {
        if (!_listDialogsInFlight.Add(key))
        {
            return;
        }

        try
        {
            await action();
        }
        finally
        {
            _listDialogsInFlight.Remove(key);
        }
    }

    private void NewListButton_Click(object sender, RoutedEventArgs e) =>
        _ = RunListDialogAsync("create", ShowCreateListDialogAsync);

    private void ImportCsvButton_Click(object sender, RoutedEventArgs e) =>
        _ = RunListDialogAsync("import", ImportCsvAsync);

    private void RenameListButton_Click(object sender, RoutedEventArgs e) =>
        _ = RunListDialogAsync("rename", ShowRenameListDialogAsync);

    private void DeleteListButton_Click(object sender, RoutedEventArgs e) =>
        _ = RunListDialogAsync("delete", ShowDeleteListDialogAsync);

    private void AddMoviesButton_Click(object sender, RoutedEventArgs e) =>
        _ = RunListDialogAsync("add", ShowAddMediaAsync);

    /// <summary>Creates a new custom list and selects it. It never replaces an existing list.</summary>
    private async Task ShowCreateListDialogAsync()
    {
        var name = await PromptListNameAsync(LocalizationService.Text("NewList"), string.Empty);
        if (name is null)
        {
            return;
        }

        try
        {
            var created = AppServices.Personal.CreateCustomList(name);
            _selectedKey = CustomKey(created.Id);
        }
        catch (TBDMovies.Application.DuplicateCustomListNameException)
        {
            AppToastService.Show(LocalizationService.Text("DuplicateListName"), InfoBarSeverity.Warning);
            return;
        }
        catch (Exception error)
        {
            await ReportAsync(error);
            return;
        }

        Invalidate();
        RebuildTabs();
        Refresh();
    }

    private async Task ImportCsvAsync()
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            picker.FileTypeFilter.Add(".csv");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, MainWindow.WindowHandle);
            var file = await picker.PickSingleFileAsync();
            if (file is null)
            {
                return;
            }

            var defaultListName = Path.GetFileNameWithoutExtension(file.Name)?.Trim() ?? string.Empty;
            var importRatingsBox = new CheckBox
            {
                Content = LocalizationService.Text("ImportCsvIncludeRatings"),
                IsChecked = true,
            };
            var addToWatchlistBox = new CheckBox
            {
                Content = LocalizationService.Text("ImportCsvAddToWatchlist"),
                IsChecked = false,
            };
            var createCloudCardsBox = new CheckBox
            {
                Content = LocalizationService.Text("ImportCsvCreateCloudCards"),
                IsChecked = true,
            };

            var content = new StackPanel { Spacing = 12 };
            content.Children.Add(importRatingsBox);
            content.Children.Add(addToWatchlistBox);
            content.Children.Add(createCloudCardsBox);

            var optionsDialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                FlowDirection = LocalizationService.FlowDirection,
                RequestedTheme = ThemeService.ElementTheme,
                Title = LocalizationService.Text("ImportCsvDialogTitle"),
                Content = content,
                PrimaryButtonText = LocalizationService.Text("ImportCsvAction"),
                CloseButtonText = LocalizationService.Text("Cancel"),
                DefaultButton = ContentDialogButton.Primary,
            };

            if (await ContentDialogCoordinator.ShowAsync(optionsDialog) != ContentDialogResult.Primary)
            {
                return;
            }

            var targetListName = string.IsNullOrWhiteSpace(defaultListName) ? null : defaultListName;
            var options = new ExternalCsvImportOptions(
                TargetListName: targetListName,
                CreateListIfMissing: targetListName is not null,
                AddToWatchlist: addToWatchlistBox.IsChecked == true,
                ImportRatings: importRatingsBox.IsChecked != false,
                CreateCloudCardsForUnmatched: createCloudCardsBox.IsChecked == true);

            ImportCsvButton.IsEnabled = false;
            try
            {
                var csvText = await Windows.Storage.FileIO.ReadTextAsync(file);
                var summary = await Task.Run(() => AppServices.CsvImport.ImportFromTextAsync(csvText, options));

                if (summary.TargetListId is { } createdListId)
                {
                    _selectedKey = CustomKey(createdListId);
                }

                Invalidate();
                RebuildTabs();
                Refresh();

                await ShowImportCsvSummaryAsync(summary);
            }
            finally
            {
                ImportCsvButton.IsEnabled = true;
            }
        }
        catch (Exception error)
        {
            await ReportAsync(error);
        }
    }

    private async Task ShowImportCsvSummaryAsync(ExternalCsvImportSummary summary)
    {
        var body = new StackPanel { Spacing = 10 };
        var summaryText = string.Format(
            CultureInfo.CurrentCulture,
            LocalizationService.Text("ImportCsvSummaryFormat"),
            summary.DetectedSource,
            summary.Matched,
            summary.TotalRows,
            summary.Imported,
            summary.Unmatched,
            summary.Skipped);

        body.Children.Add(new TextBlock
        {
            Text = summaryText,
            TextWrapping = TextWrapping.Wrap,
        });

        if (summary.UnmatchedTitles.Count > 0)
        {
            body.Children.Add(new TextBlock
            {
                Text = LocalizationService.Text("ImportCsvUnmatchedHeader"),
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            });
            body.Children.Add(new ListView
            {
                MaxHeight = 160,
                SelectionMode = ListViewSelectionMode.None,
                ItemsSource = summary.UnmatchedTitles.Take(25).ToArray(),
            });
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            FlowDirection = LocalizationService.FlowDirection,
            RequestedTheme = ThemeService.ElementTheme,
            Title = LocalizationService.Text("ImportCsvSummaryTitle"),
            Content = body,
            CloseButtonText = LocalizationService.Text("Close"),
        };

        await ContentDialogCoordinator.ShowAsync(dialog);
    }

    /// <summary>Renames the selected custom list. Its id and its members are unchanged.</summary>
    private async Task ShowRenameListDialogAsync()
    {
        if (SelectedList() is not { } list)
        {
            return;
        }

        var name = await PromptListNameAsync(LocalizationService.Text("RenameList"), list.Name);
        if (name is null)
        {
            return;
        }

        try
        {
            AppServices.Personal.RenameCustomList(list.Id, name);
        }
        catch (TBDMovies.Application.DuplicateCustomListNameException)
        {
            AppToastService.Show(LocalizationService.Text("DuplicateListName"), InfoBarSeverity.Warning);
            return;
        }
        catch (Exception error)
        {
            await ReportAsync(error);
            return;
        }

        // The selection key is the id, so it survives the rename.
        _customLists = _customLists.Select(c => c.Id == list.Id ? c with { Name = name } : c).ToList();
        var tab = _dynamicTabs.FirstOrDefault(t => t.ListId == list.Id);
        if (tab.Label is not null)
        {
            tab.Label.Text = name;
        }
    }

    /// <summary>Deletes the selected custom list and its membership rows. No movie or file is touched.</summary>
    private async Task ShowDeleteListDialogAsync()
    {
        if (SelectedList() is not { } list)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            FlowDirection = LocalizationService.FlowDirection,
            RequestedTheme = ThemeService.ElementTheme,
            Title = LocalizationService.Text("DeleteList"),
            Content = list.Name,
            PrimaryButtonText = LocalizationService.Text("Delete"),
            CloseButtonText = LocalizationService.Text("Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };

        // Destructive confirm: if it cannot show promptly its captured list is stale, so
        // drop it instead of popping up later in another context (B3-M4).
        if (await ContentDialogCoordinator.ShowAsync(dialog, TimeSpan.FromSeconds(5)) != ContentDialogResult.Primary)
        {
            return;
        }

        var keyToDelete = CustomKey(list.Id);
        var predecessorKey = MyListsSelectionPolicy.ResolvePredecessorKey(
            Definitions.Select(d => d.Key).ToList(),
            keyToDelete,
            defaultFallbackKey: "watch-later");

        try
        {
            AppServices.Personal.DeleteCustomList(list.Id);
        }
        catch (Exception error)
        {
            await ReportAsync(error);
            return;
        }

        _selectedKey = predecessorKey;
        Invalidate();
        RebuildTabs();
        Refresh();
    }

    /// <summary>
    /// Adds existing library items - movies and TV shows - to the selected list. The picker lists
    /// items already registered in TBDMovies; it never imports files, scans folders or fetches metadata.
    /// Items already in the list are shown disabled.
    /// </summary>
    private async Task ShowAddMediaAsync()
    {
        if (_selectedKey is "continue-watching" or "recently-watched") return;
        var destinationKey = _selectedKey;
        var destinationListId = ParseCustomKey(destinationKey);
        var definition = Definitions.FirstOrDefault(item => item.Key == destinationKey);
        if (definition is null) return;
        List<MediaPickerEntry> entries;
        try
        {
            var members = LoadItems(definition)
                ?? throw new InvalidOperationException(LocalizationService.Text("Failed"));
            var movieMembers = members.Where(item => item.Movie is not null).Select(item => item.Movie!.Id).ToHashSet();
            var showMembers = members.Where(item => item.Show is not null).Select(item => item.Show!.Id).ToHashSet();

            entries =
            [
                .. AppServices.Library.ListMovies().Select(movie => new MediaPickerEntry(
                    CustomListMediaKind.Movie, movie.Id, movie.Title, movie.Year, movieMembers.Contains(movie.Id))),
                .. AppServices.Tv.ListShows().Select(show => new MediaPickerEntry(
                    CustomListMediaKind.Show, show.Id, show.Title, show.Year, showMembers.Contains(show.Id))),
            ];
        }
        catch (Exception error)
        {
            await ReportAsync(error);
            return;
        }

        var picks = await AddMediaToListDialog.ShowAsync(XamlRoot, entries);
        if (picks.Count == 0)
        {
            return;
        }

        try
        {
            foreach (var pick in picks)
            {
                if (destinationListId is int listId)
                {
                    if (pick.Kind == CustomListMediaKind.Show)
                    {
                        AppServices.Personal.AddShowToCustomList(listId, pick.Id);
                        var showTmdbId = AppServices.GetShowTmdbId(pick.Id);
                        if (showTmdbId is > 0 && AppServices.Trakt is { } trakt)
                        {
                            EnqueueTraktPush(null, () => trakt.PushCustomListItemAsync(listId, TraktMediaKind.Show, showTmdbId.Value, true));
                        }
                    }
                    else
                    {
                        AppServices.Personal.AddMovieToCustomList(listId, pick.Id);
                        var movieTmdbId = AppServices.GetMovieTmdbId(pick.Id);
                        if (movieTmdbId is > 0 && AppServices.Trakt is { } trakt)
                        {
                            EnqueueTraktPush(null, () => trakt.PushCustomListItemAsync(listId, TraktMediaKind.Movie, movieTmdbId.Value, true));
                        }
                    }
                }
                else if (destinationKey == "watch-later")
                {
                    if (pick.Kind == CustomListMediaKind.Show)
                    {
                        AppServices.ShowPersonal.SetWatchLater(pick.Id, true);
                        int? showTmdbId = AppServices.GetShowTmdbId(pick.Id);
                        if (showTmdbId is > 0 && AppServices.Trakt is { } trakt)
                        {
                            EnqueueTraktPush(RegisterPending(trakt, service => service.RegisterPendingShowWatchlist(showTmdbId.Value, true)), () => trakt.PushShowWatchlistAsync(showTmdbId.Value, true));
                        }
                    }
                    else
                    {
                        AppServices.Personal.AddToWatchlist(pick.Id);
                        var tmdbId = AppServices.GetMovieTmdbId(pick.Id);
                        if (tmdbId is > 0 && AppServices.Trakt is { } trakt)
                        {
                            EnqueueTraktPush(RegisterPending(trakt, service => service.RegisterPendingMovieWatchlist(tmdbId.Value, true)), () => trakt.PushMovieWatchlistAsync(tmdbId.Value, true));
                        }
                    }
                }
                else if (destinationKey == "favorites")
                {
                    if (pick.Kind == CustomListMediaKind.Show)
                    {
                        AppServices.ShowPersonal.SetFavorite(pick.Id, true);
                        int? showTmdbId = AppServices.GetShowTmdbId(pick.Id);
                        if (showTmdbId is > 0 && AppServices.Trakt is { } trakt)
                        {
                            EnqueueTraktPush(RegisterPending(trakt, service => service.RegisterPendingShowFavorite(showTmdbId.Value, true)), () => trakt.PushShowFavoriteAsync(showTmdbId.Value, true));
                        }
                    }
                    else
                    {
                        AppServices.Personal.SetPersonalPreference(pick.Id, PersonalPreference.Liked);
                        var tmdbId = AppServices.GetMovieTmdbId(pick.Id);
                        if (tmdbId is > 0 && AppServices.Trakt is { } trakt)
                        {
                            EnqueueTraktPush(RegisterPending(trakt, service => service.RegisterPendingMovieFavorite(tmdbId.Value, true)), () => trakt.PushMovieFavoriteAsync(tmdbId.Value, true));
                        }
                    }
                }
            }
        }
        catch (Exception error)
        {
            await ReportAsync(error);
        }

        Invalidate();
        Refresh();
    }

    /// <summary>
    /// Prompts for a list name and returns the trimmed value, or null when cancelled or left empty. An
    /// empty name is rejected rather than silently creating an unnamed list.
    /// </summary>
    private async Task<string?> PromptListNameAsync(string title, string value)
    {
        var input = new TextBox
        {
            Text = value,
            PlaceholderText = LocalizationService.Text("ListNamePlaceholder"),
            Style = (Style)App.Current.Resources["FormInputTextBoxStyle"],
        };

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            FlowDirection = LocalizationService.FlowDirection,
            RequestedTheme = ThemeService.ElementTheme,
            Title = title,
            Content = input,
            PrimaryButtonText = LocalizationService.Text("Save"),
            CloseButtonText = LocalizationService.Text("Cancel"),
            DefaultButton = ContentDialogButton.Primary,
        };

        if (await ContentDialogCoordinator.ShowAsync(dialog) != ContentDialogResult.Primary)
        {
            return null;
        }

        var name = input.Text?.Trim();
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    private Task ReportAsync(Exception error) =>
        ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));

    private async Task ShowMessageAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ThemeService.ElementTheme,
            FlowDirection = LocalizationService.FlowDirection,
            Title = title,
            Content = message,
            CloseButtonText = LocalizationService.Text("Close"),
        };

        await ContentDialogCoordinator.ShowAsync(dialog);
    }

    private void UnwatchedOnlyToggle_Click(object sender, RoutedEventArgs e)
    {
        _unwatchedOnly = UnwatchedOnlyToggle.IsChecked == true;
        Refresh();
    }

    private void SortItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleMenuFlyoutItem { Tag: string sort })
        {
            _sort = sort;
            _sortDescending = sort is "year" or "rating";
            UpdateSortSelectionUI();
            UpdateSortButtonText();
            Refresh();
        }
    }

    private void SortDirectionItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleMenuFlyoutItem { Tag: string dir })
        {
            _sortDescending = dir == "desc";
            UpdateSortSelectionUI();
            UpdateSortButtonText();
            Refresh();
        }
    }

    private void UpdateSortSelectionUI()
    {
        if (SortOrderItem is not null) SortOrderItem.IsChecked = _sort == "order";
        if (SortTitleItem is not null) SortTitleItem.IsChecked = _sort == "title";
        if (SortYearItem is not null) SortYearItem.IsChecked = _sort == "year";
        if (SortRatingItem is not null) SortRatingItem.IsChecked = _sort == "rating";
        if (SortAscendingItem is not null) SortAscendingItem.IsChecked = !_sortDescending;
        if (SortDescendingItem is not null) SortDescendingItem.IsChecked = _sortDescending;
        if (SortDirectionIcon is not null) SortDirectionIcon.Glyph = _sortDescending ? "\uE74B" : "\uE74A";
    }

    private void UpdateSortButtonText()
    {
        if (SortButtonText is null) return;
        SortButtonText.Text = _sort switch
        {
            "title" => LocalizationService.Text("Title"),
            "year" => LocalizationService.Text("Year"),
            "rating" => LocalizationService.Text("Rating"),
            _ => LocalizationService.Text("SortListOrder"),
        };
    }

    private async void RandomPickerButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_selectedKey is "continue-watching" or "recently-watched")
            {
                return;
            }

            var definition = Definitions.FirstOrDefault(list => list.Key == _selectedKey);
            if (definition is null)
            {
                return;
            }

            var filteredItems = SectionItems(definition)
                .Where(item => _query.Length == 0 || MediaTitleSearch.Matches(item.Title, item.CanonicalTitle, item.Year, _query))
                .ToArray();

            var selectedPool = RandomPickCandidates.SelectForList(filteredItems, IsListItemWatched);
            if (selectedPool.Count == 0)
            {
                ShowListFeedback(LocalizationService.Text("NoUnwatchedInList"), InfoBarSeverity.Informational);
                return;
            }

            if (XamlRoot is null)
            {
                return;
            }

            var candidates = selectedPool
                .Select(TonightsPickCandidate.FromListItem)
                .ToArray();

            var result = await TonightsPickDialog.ShowAsync(XamlRoot, candidates);
            if (result.Candidate is null)
            {
                return;
            }

            if (result.Action == TonightsPickAction.PlayNow)
            {
                await TonightsPickDialog.PlayCandidateAsync(result.Candidate, XamlRoot);
            }
            else if (result.Action == TonightsPickAction.OpenDetails && result.Candidate.ListItem is { } chosen)
            {
                NavigateToListItem(chosen);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MyListsPage] RandomPickerButton_Click failed: {ex.Message}");
        }
    }

    private void TraktFavoritesLimitInfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        sender.Visibility = Visibility.Collapsed;
    }

    private void ListFeedbackInfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        if (_customListsErrorBarShown)
        {
            _customListsErrorBarShown = false;
            _customListsErrorDismissed = _customListsReadError;
        }
        sender.Visibility = Visibility.Collapsed;
    }

    private void ShowListFeedback(string message, InfoBarSeverity severity)
    {
        if (ListFeedbackInfoBar is null) return;
        _customListsErrorBarShown = false;
        ListFeedbackInfoBar.Title = string.Empty;
        ListFeedbackInfoBar.ActionButton = null;
        ListFeedbackInfoBar.Severity = severity;
        ListFeedbackInfoBar.Message = message;
        ListFeedbackInfoBar.Visibility = Visibility.Visible;
        ListFeedbackInfoBar.IsOpen = true;
    }

    /// <summary>Renders a read failure as the EmptyState error + Retry (B3-M6).</summary>
    private void SetEmptyStateError(Exception error)
    {
        EmptyState.Kind = Controls.EmptyStateKind.Default;
        EmptyState.Title = LocalizationService.Text("Failed");
        EmptyState.Message = MetadataErrorText.For(error);
        EmptyState.ActionText = LocalizationService.Text("Retry");
        EmptyState.IsActionVisible = true;
    }

    /// <summary>
    /// Header error + Retry for the custom-lists first-load failure (review
    /// 2026-12-27 #23): the EmptyState only renders when the selected list is
    /// empty, but the vanished custom tabs are wrong on every tab, including a
    /// populated Watch Later. Dismissing hides it for that failure instance;
    /// the next failed read (a new instance) shows it again.
    /// </summary>
    private void UpdateCustomListsErrorBar()
    {
        if (ListFeedbackInfoBar is null) return;

        if (!CustomListsFirstLoadFailed
            || ReferenceEquals(_customListsReadError, _customListsErrorDismissed))
        {
            if (_customListsErrorBarShown)
            {
                _customListsErrorBarShown = false;
                ListFeedbackInfoBar.IsOpen = false;
                ListFeedbackInfoBar.Visibility = Visibility.Collapsed;
            }
            return;
        }

        _customListsRetryButton ??= CreateCustomListsRetryButton();
        _customListsRetryButton.Content = LocalizationService.Text("Retry");
        ListFeedbackInfoBar.Title = LocalizationService.Text("Failed");
        ListFeedbackInfoBar.Message = MetadataErrorText.For(_customListsReadError!);
        ListFeedbackInfoBar.Severity = InfoBarSeverity.Error;
        ListFeedbackInfoBar.ActionButton = _customListsRetryButton;
        ListFeedbackInfoBar.Visibility = Visibility.Visible;
        ListFeedbackInfoBar.IsOpen = true;
        _customListsErrorBarShown = true;
    }

    private Button CreateCustomListsRetryButton()
    {
        var button = new Button();
        button.Click += (_, _) =>
        {
            Invalidate();
            Refresh();
        };
        return button;
    }

    private void PosterSurface_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is FrameworkElement surface && double.IsFinite(e.NewSize.Width) && e.NewSize.Width > 0)
        {
            var targetHeight = e.NewSize.Width * LibraryPosterLayout.AspectRatio;
            if (double.IsFinite(surface.Height) && Math.Abs(surface.Height - targetHeight) < 0.5)
            {
                return;
            }

            surface.Height = targetHeight;
        }
    }

    public static Visibility MissingPosterVisibility(ImageSource? source) =>
        source is null ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility BoolToVisibility(bool value) =>
        value ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility InverseBoolToVisibility(bool value) =>
        value ? Visibility.Collapsed : Visibility.Visible;

    public static string ContinueAvailabilityText(bool canPlay) =>
        LocalizationService.Text(canPlay ? "Local" : "Unavailable");
}
