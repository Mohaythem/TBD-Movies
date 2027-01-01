using System.Diagnostics;
using System.Globalization;
using System.Threading.Tasks;
using TBDMovies.Application.Diagnostics;
using TBDMovies.Application.Dto;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Services;
using TBDMovies.Application.Trakt;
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
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using TBDMovies.Domain.Library.Personal;
using XamlApplication = Microsoft.UI.Xaml.Application;

namespace TBDMovies.UI.Views;

/// <summary>The states the library grid can be in. The shell or a future backend drives these.</summary>
public enum LibraryViewState
{
    Ready,
    Loading,
    Error,
}

public sealed partial class LibraryPage : Page, ILocalizableView, IActivatableView, IDeactivatableView
{
    private LibraryViewState _state = LibraryViewState.Ready;
    private LibraryTriFilter _filterLocal = LibraryTriFilter.All;
    private LibraryTriFilter _filterWatched = LibraryTriFilter.All;
    private LibraryTriFilter _filterExcluded = LibraryTriFilter.Exclude;
    private bool _filterRatedOnly;
    private int? _filterPersonalRating;
    private int? _filterDecade;
    private bool _filterFavoritesOnly;
    private bool _filterWatchlistOnly;
    private bool _needsRefreshOnActivate;
    private bool _reviewMatchBannerDismissed;
    private string? _filterGenre;
    private LibraryYearRange _filterYear = LibraryYearRange.All;
    private LibraryMatchFilter _filterMatch = LibraryMatchFilter.All;
    private string? _filterCollection;
    private string? _filterRuntime;
    private readonly Dictionary<int, int?> _movieRuntimeById = new();
    private readonly Dictionary<int, string?> _movieCollectionById = new();
    private bool _syncingFilterControls;
    private long _filterGenresRevision = -1;
    private long _personalStateRevision = -1;
    private HashSet<int> _blacklistedMovieIds = new();
    private HashSet<int> _favoriteMovieIds = new();
    private HashSet<int> _watchlistMovieIds = new();
    private HashSet<int> _favoriteShowIds = new();
    private HashSet<int> _watchlistShowIds = new();
    private IReadOnlyDictionary<int, int> _cachedMovieRatings = new Dictionary<int, int>();
    private IReadOnlyDictionary<int, int> _cachedShowRatings = new Dictionary<int, int>();
    private string _mediaTypeFilter = "all";
    private string _sort = "recent";

    /// <summary>
    /// The active sort direction. It is not a free-standing preference: changing the sort field resets it
    /// to that field's natural default (newest first for Recent, Date added and Year, A-Z for Title), and the
    /// direction button flips it until the field changes again.
    /// </summary>
    private bool _sortDescending = true;
    private string _query = string.Empty;
    private LibraryViewMode _viewMode;
    private int _viewSwitchGeneration;
    private bool _recentMovieOpened;
    private bool _recentShowOpened;

    /// <summary>
    /// 1 while any batch action (watched, favorites, watchlist, exclude,
    /// add-to-list) is running; a second batch click is ignored. The name
    /// predates the generalization (audit 2026-12-28 Library H1: only the
    /// watched batch was guarded, so the opposite favorites/watchlist batch
    /// could run concurrently and interleave per-item writes and pushes).
    /// </summary>
    private int _batchWatchedBusy;

    /// <summary>
    /// Serializes this page's batch Trakt pushes in click order (audit
    /// 2026-12-28 Library H2, same pattern as MyLists/MovieDetails): each
    /// push chains onto the previous one instead of racing on the thread
    /// pool, so a rapid add→remove batch cannot land reversed on Trakt.
    /// </summary>
    private Task _traktPushChain = Task.CompletedTask;

    /// <summary>
    /// Bumped on every Activate/Deactivate so a batch continuation can tell
    /// it is landing on a later visit and must not clear that visit's
    /// selection or show its toast there (slice C Library M4).
    /// </summary>
    private int _activationGeneration;
    private readonly Dictionary<int, ShowCardItem> _showCards = new();

    /// <summary>The catalog rows for this visit, or null when they still have to be read.</summary>
    private IReadOnlyList<MovieRecord>? _movies;
    private LibrarySnapshotToken? _lastSnapshot = null;

    /// <summary>
    /// The tab strip raises Checked while the XAML is still being parsed (the selected tab is
    /// declared with IsChecked="True"), at which point the elements the refresh touches do not
    /// exist yet. Everything the strip drives is applied by the constructor instead.
    /// </summary>
    private readonly bool _isReady;
    private bool _isActivated;
    private double _lastViewportWidth = double.NaN;

    public LibraryPage()
    {
        this.InitializeComponent();
        _viewMode = AppSettingsStore.ReadLibraryViewMode();
        RestorePersistedLibraryState();
        _isReady = true;
        ApplyLocalization();
        ApplyViewMode(_viewMode, persist: false);
        MoviesGrid.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnGridPointerPressed), handledEventsToo: true);
        MoviesGrid.PointerMoved += OnGridPointerMoved;
        MoviesGrid.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnGridPointerReleased), handledEventsToo: true);
        MoviesGrid.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(OnGridPointerReleased), handledEventsToo: true);
        MoviesGrid.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler(OnGridPreviewKeyDown), handledEventsToo: true);
        Loaded += OnLibraryPageLoaded;
        Unloaded += OnLibraryPageUnloaded;
    }

    public event EventHandler<MovieRecord>? MovieSelected;

    public event EventHandler<TVShowRecord>? ShowSelected;

    private ScrollViewer? FindDescendantScrollViewer(DependencyObject element) => UiVisualTreeHelper.FindDescendantScrollViewer(element);

    private double GetCurrentScrollOffset()
    {
        var sv = FindDescendantScrollViewer(MoviesGrid);
        return sv?.VerticalOffset ?? 0.0;
    }

    private void PopulateAndRestoreScroll(double savedOffset)
    {
        var count = PopulateLibrary();
        UpdateVisualCountAndEmptyState(count);
        // Error/empty scrolls to the top so the header message is in view (C1);
        // restoring the saved deep offset here would undo that.
        if (savedOffset > 0 && count > 0 && _state != LibraryViewState.Error)
        {
            DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                var sv = FindDescendantScrollViewer(MoviesGrid);
                sv?.ChangeView(horizontalOffset: null, verticalOffset: savedOffset, zoomFactor: null, disableAnimation: true);
            });
        }
    }

    private void UpdateVisualCountAndEmptyState(int count)
    {
        if (_state == LibraryViewState.Error)
        {
            ErrorState.Visibility = Visibility.Visible;
            MoviesGrid.ItemsSource = Array.Empty<LibraryCardItem>();
            EmptyState.Visibility = Visibility.Collapsed;
            CountText.Text = string.Empty;
            ScrollGridToTopImmediate();
            return;
        }

        CountText.Text = count == 0
            ? string.Empty
            : $"{LocalizationService.Number(count)} {LocalizationService.Text(count == 1 ? "ItemSingular" : "Items")}";

        var isEmpty = count == 0;
        MoviesGrid.Visibility = Visibility.Visible;
        EmptyState.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;

        if (isEmpty)
        {
            var filtered = _query.Length > 0 || HasActiveFilters() || _mediaTypeFilter != "all";
            EmptyState.Kind = filtered ? Controls.EmptyStateKind.NoResults : Controls.EmptyStateKind.EmptyLibrary;
            EmptyState.Title = LocalizationService.Text(filtered ? "NoResults" : "EmptyLibrary");
            EmptyState.Message = LocalizationService.Text(filtered ? "NoResultsHelp" : "EmptyLibraryHelp");
            EmptyState.ActionText = LocalizationService.Text(filtered ? "ClearSearch" : "OnboardingAddMedia");
            EmptyState.IsActionVisible = true;
            ScrollGridToTopImmediate();
        }
    }

    public void ReconcileCatalogChanges()
    {
        var savedOffset = GetCurrentScrollOffset();

        if (_movies is null && _shows is null) return;

        ReconcileLocalSnapshotChanges();

        _lastSnapshot = AppServices.LibrarySnapshot;
        PopulateAndRestoreScroll(savedOffset);
    }

    private void ReconcileLocalSnapshotChanges()
    {
        if (_movies is not null)
        {
            try
            {
                var listItems = AppServices.Library.ListMovies();
                _movieRuntimeById.Clear();
                _movieCollectionById.Clear();
                foreach (var listItem in listItems)
                {
                    _movieRuntimeById[listItem.Id] = listItem.RuntimeMinutes;
                    _movieCollectionById[listItem.Id] = listItem.CollectionName;
                }
                var newMovies = AppServices.LocalizeMovies(listItems.Select(LibraryProjection.ToCard).ToArray());
                var newIds = new HashSet<int>(newMovies.Select(m => m.Id));

                var removedMovieIds = _cachedMovieCards.Keys.Where(id => !newIds.Contains(id)).ToList();
                foreach (var id in removedMovieIds)
                {
                    if (_cachedMovieCards.Remove(id, out var card))
                    {
                        card.Dispose();
                    }
                }

                _movies = newMovies;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Trace.WriteLine($"[LibraryPage.ReconcileLocalSnapshotChanges] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            }
        }

        if (_shows is not null)
        {
            try
            {
                var newShows = AppServices.LocalizeShows(AppServices.Tv.ListShows().Select(TvProjection.ToCard).ToArray());
                var newIds = new HashSet<int>(newShows.Select(s => s.Id));

                var removedShowIds = _cachedShowCards.Keys.Where(id => !newIds.Contains(id)).ToList();
                foreach (var id in removedShowIds)
                {
                    if (_cachedShowCards.Remove(id, out var card))
                    {
                        card.Dispose();
                    }
                    _showCards.Remove(id);
                }

                _shows = newShows;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Trace.WriteLine($"[LibraryPage.ReconcileLocalSnapshotChanges] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            }
        }
    }

    /// <summary>
    /// Reuse catalog rows after an activity-only return; reload after another catalog commit.
    /// </summary>
    public void Activate()
    {
        _isActivated = true;
        _activationGeneration++;
        EnsureGridScrollViewerHooked();
        TraktSync.UpdateSyncStatus();
        var currentSnapshot = AppServices.LibrarySnapshot;

        // 1. Cold start: first visit
        if (_movies is null && _shows is null)
        {
            _needsRefreshOnActivate = false;
            Refresh();
            _lastSnapshot = currentSnapshot;
            HandleRecentOpenedScroll();
            return;
        }

        // 2. Exact match: nothing changed across all 3 domains
        if (_lastSnapshot.HasValue && _lastSnapshot.Value == currentSnapshot)
        {
            if (_needsRefreshOnActivate)
            {
                _needsRefreshOnActivate = false;
                Refresh();
                HandleRecentOpenedScroll();
                return;
            }

            var opened = _recentShowOpened || _recentMovieOpened;
            if (LibraryNavigationSortPolicy.ShouldReorder(opened, _sort))
            {
                PopulateLibrary();
            }
            HandleRecentOpenedScroll();
            return;
        }

        // 3. Catalog change (add/remove movie/show, or global clear handled in one pass)
        if (!_lastSnapshot.HasValue || currentSnapshot.Catalog != _lastSnapshot.Value.Catalog)
        {
            if (_needsRefreshOnActivate)
            {
                ReconcileLocalSnapshotChanges();
                _lastSnapshot = currentSnapshot;
                _needsRefreshOnActivate = false;
                Refresh();
                HandleRecentOpenedScroll();
                return;
            }

            ReconcileCatalogChanges();
            HandleRecentOpenedScroll();
            return;
        }

        // 5. Personal or Playback change (favorites, watchlist, progress, watched)
        if (currentSnapshot.Personal != _lastSnapshot.Value.Personal ||
            currentSnapshot.Playback != _lastSnapshot.Value.Playback)
        {
            var savedOffset = GetCurrentScrollOffset();
            _lastSnapshot = currentSnapshot;

            ReconcileLocalSnapshotChanges();

            if (_needsRefreshOnActivate)
            {
                _needsRefreshOnActivate = false;
                Refresh();
                HandleRecentOpenedScroll();
                return;
            }

            var opened = _recentShowOpened || _recentMovieOpened;
            if (LibraryNavigationSortPolicy.ShouldBubbleToTop(opened, _sort, _sortDescending))
            {
                PopulateLibrary();
                HandleRecentOpenedScroll();
            }
            else
            {
                PopulateAndRestoreScroll(savedOffset);
                _recentMovieOpened = false;
                _recentShowOpened = false;
            }
            return;
        }

        _lastSnapshot = currentSnapshot;
        if (_needsRefreshOnActivate)
        {
            _needsRefreshOnActivate = false;
            Refresh();
        }
        HandleRecentOpenedScroll();
    }

    private void HandleRecentOpenedScroll()
    {
        var opened = _recentShowOpened || _recentMovieOpened;
        if (LibraryNavigationSortPolicy.ShouldBubbleToTop(opened, _sort, _sortDescending))
        {
            if (MoviesGrid.Items.Count > 0)
            {
                // Scroll the grid's ScrollViewer to 0.0 (not ScrollIntoView(Items[0], Leading))
                // so MoviesGrid.Header stays visible in place while the opened card bubbles to index 0.
                GetGridScrollViewer()?.ChangeView(
                    horizontalOffset: null,
                    verticalOffset: 0.0,
                    zoomFactor: null,
                    disableAnimation: true);
            }
        }
        _recentMovieOpened = false;
        _recentShowOpened = false;
    }

    public void Deactivate()
    {
        _isActivated = false;
        _activationGeneration++;
        // Apply a pending debounced search text before stopping the timer,
        // or _query disagrees with the visible SearchBox text on return
        // (slice C Library L3).
        if (_searchDebounceTimer is { IsRunning: true })
        {
            _query = SearchBox.Text?.Trim() ?? string.Empty;
        }
        _searchDebounceTimer?.Stop();
        // Leaving mid-marquee must not return to a stuck rectangle/drag
        // state (slice C Library M12).
        _isPointerDown = false;
        _isDraggingMarquee = false;
        _justFinishedMarquee = false;
        SelectionRectangle.Visibility = Visibility.Collapsed;
        SetSkeletonCardsAnimating(false);
        ClearSelection();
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

    private readonly Dictionary<int, LibraryCardItem> _cachedMovieCards = new();
    private readonly Dictionary<int, LibraryCardItem> _cachedShowCards = new();

    public void InvalidateCatalog()
    {
        _movies = null;
        _shows = null;
        _lastSnapshot = null;
        _personalStateRevision = -1;
        _blacklistedMovieIds = new HashSet<int>();
        _favoriteMovieIds = new HashSet<int>();
        _watchlistMovieIds = new HashSet<int>();
        _favoriteShowIds = new HashSet<int>();
        _watchlistShowIds = new HashSet<int>();
        _cachedMovieRatings = new Dictionary<int, int>();
        _cachedShowRatings = new Dictionary<int, int>();
        _showCards.Clear();
        foreach (var card in _cachedMovieCards.Values) card.Dispose();
        foreach (var card in _cachedShowCards.Values) card.Dispose();
        _cachedMovieCards.Clear();
        _cachedShowCards.Clear();
    }

    public void RecordMovieOpened(int movieId)
    {
        var openedAt = AppServices.Library.RecordMovieOpened(movieId);
        var movie = _movies?.FirstOrDefault(row => row.Id == movieId);
        if (movie is not null)
        {
            movie.RecordOpened(openedAt);
            _lastSnapshot = AppServices.LibrarySnapshot;
        }
        else InvalidateCatalog();
        _recentMovieOpened = true;
    }

    public void RecordShowOpened(int showId)
    {
        var openedAt = AppServices.Tv.RecordShowOpened(showId);
        var show = _shows?.FirstOrDefault(row => row.Id == showId);
        if (show is not null)
        {
            show.RecordOpened(openedAt);
            _lastSnapshot = AppServices.LibrarySnapshot;
        }
        else InvalidateCatalog();
        _recentShowOpened = true;
    }

    public void PatchMovieFileChanged(int movieId)
    {
        if (_movies is not null && _movies.Any(m => m.Id == movieId))
        {
            try
            {
                var updatedItem = AppServices.Library.GetMovieItem(movieId);
                // Localize like every other load path, or the patched movie
                // reverts to unlocalized title/genres next to localized
                // neighbors (slice C Library M10). Keep the runtime/
                // collection filter maps in step with the patched row.
                var updatedRecord = AppServices.LocalizeMovie(LibraryProjection.ToCard(updatedItem));
                _movieRuntimeById[movieId] = updatedItem.RuntimeMinutes;
                _movieCollectionById[movieId] = updatedItem.CollectionName;
                var list = _movies.Select(m => m.Id == movieId ? updatedRecord : m).ToList();
                _movies = list;
                var wasSelected = false;
                int? userRating = null;
                if (_cachedMovieCards.TryGetValue(movieId, out var oldCard))
                {
                    wasSelected = oldCard.IsSelected;
                    userRating = oldCard.UserRating;
                    oldCard.Dispose();
                }
                _cachedMovieCards[movieId] = new LibraryCardItem(updatedRecord, userRating)
                {
                    IsSelected = wasSelected,
                };
                _lastSnapshot = AppServices.LibrarySnapshot;
                if (_isActivated && _state == LibraryViewState.Ready)
                {
                    PopulateLibrary();
                }
                else
                {
                    // Do not rewrite ItemsSource under the error UI or while
                    // deactivated; the next Activate repaints from the cache.
                    _needsRefreshOnActivate = true;
                }
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Trace.WriteLine($"[LibraryPage.PatchMovieFileChanged] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            }
        }

        InvalidateCatalog();
        if (_isActivated)
        {
            Refresh();
        }
        else
        {
            _needsRefreshOnActivate = true;
        }
    }

    /// <summary>Entry point for a future library backend to report load progress or failure.</summary>
    public void SetState(LibraryViewState state)
    {
        _state = state;
        Refresh();
    }

    public void ApplyLocalization()
    {
        FlowDirection = LocalizationService.FlowDirection;
        PageTitleText.Text = LocalizationService.Text("Library");
        TraktSync.ApplyLocalization();
        MediaTypeAllItem.Content = LocalizationService.Text("All");
        MediaTypeMoviesItem.Content = LocalizationService.Text("MoviesTab");
        MediaTypeShowsItem.Content = LocalizationService.Text("TvShowsTab");
        SyncFilterCheckBoxLabels();
        if (FilterStatusHeader is not null) FilterStatusHeader.Text = LocalizationService.Text("Status");
        if (FilterDetailsHeader is not null) FilterDetailsHeader.Text = LocalizationService.Text("Details");
        PopulateAdvancedFilterCombos();
        ClearFiltersButton.Content = LocalizationService.Text("ClearFilters");
        SortRecentItem.Text = LocalizationService.Text("SortRecent");
        SortTitleItem.Text = LocalizationService.Text("Title");
        SortAddedItem.Text = LocalizationService.Text("SortAdded");
        SortYearItem.Text = LocalizationService.Text("Year");
        SortRatingItem.Text = LocalizationService.Text("Rating");
        SortMyRatingItem.Text = LocalizationService.Text("SortMyRating");
        SortRuntimeItem.Text = LocalizationService.Text("SortRuntime");
        SortAscendingItem.Text = LocalizationService.Text("SortAscending");
        SortDescendingItem.Text = LocalizationService.Text("SortDescending");
        UpdateSortSelectionUI();
        ViewModeSelector.SetValue(Microsoft.UI.Xaml.Automation.AutomationProperties.NameProperty,
            LocalizationService.Text("LibraryViewModeLabel"));
        var backToTopLabel = LocalizationService.Text("BackToTop");
        ToolTipService.SetToolTip(ScrollToTopButton, backToTopLabel);
        ScrollToTopButton.SetValue(Microsoft.UI.Xaml.Automation.AutomationProperties.NameProperty, backToTopLabel);
        var gridLabel = LocalizationService.Text("LibraryViewGrid");
        var compactLabel = LocalizationService.Text("LibraryViewCompact");
        GridViewModeItem.Text = string.Empty;
        CompactViewModeItem.Text = string.Empty;
        GridViewModeItem.SetValue(Microsoft.UI.Xaml.Automation.AutomationProperties.NameProperty, gridLabel);
        CompactViewModeItem.SetValue(Microsoft.UI.Xaml.Automation.AutomationProperties.NameProperty, compactLabel);
        ToolTipService.SetToolTip(GridViewModeItem, gridLabel);
        ToolTipService.SetToolTip(CompactViewModeItem, compactLabel);
        LoadingText.Text = LocalizationService.Text("LoadingLibrary");
        ErrorState.Title = LocalizationService.Text("LibraryError");
        ErrorState.Message = LocalizationService.Text("LibraryErrorHelp");
        ErrorState.ActionText = LocalizationService.Text("Retry");
        SelectAllButtonText.Text = LocalizationService.Text("SelectAll");
        BatchMarkWatchedButtonText.Text = LocalizationService.Text("MarkWatched");
        AddToListButtonText.Text = LocalizationService.Text("AddToList");
        var cancelLabel = LocalizationService.Text("Cancel");
        ToolTipService.SetToolTip(ClearSelectionButton, cancelLabel);
        AutomationProperties.SetName(ClearSelectionButton, cancelLabel);
        ClearSelectionButton.SetValue(Microsoft.UI.Xaml.Automation.AutomationProperties.NameProperty, cancelLabel);
        var edgePlacement = LocalizationService.FlowDirection == FlowDirection.RightToLeft
            ? Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft
            : Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight;
        SortMenuFlyout.Placement = edgePlacement;
        FilterFlyout.Placement = edgePlacement;
        ViewModeMenuFlyout.Placement = edgePlacement;
        NeedsMatchReviewActionButton.Content = LocalizationService.Text("ReviewNowAction");
        ActiveFiltersClearButton.Content = LocalizationService.Text("FilterClearAll");
        var randomTooltip = LocalizationService.Text("PickRandomTooltip");
        ToolTipService.SetToolTip(RandomPickerButton, randomTooltip);
        AutomationProperties.SetName(RandomPickerButton, randomTooltip);
        RandomPickerButton.SetValue(Microsoft.UI.Xaml.Automation.AutomationProperties.NameProperty, randomTooltip);
        UpdateViewModeToggleButtonVisuals();
        foreach (var card in _cachedMovieCards.Values) card.Dispose();
        foreach (var card in _cachedShowCards.Values) card.Dispose();
        _cachedMovieCards.Clear();
        _cachedShowCards.Clear();
        Refresh();
    }

    private void ViewModeMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleMenuFlyoutItem { Tag: string tag })
        {
            var mode = LibraryViewModePreference.Parse(tag);
            if (mode != _viewMode)
            {
                ApplyViewMode(mode, persist: true);
            }
            else
            {
                UpdateViewModeToggleButtonVisuals();
            }
        }
    }

    internal void TriggerRandomPicker() => _ = RunRandomPickerAsync();

    private void RandomPickerButton_Click(object sender, RoutedEventArgs e) => _ = RunRandomPickerAsync();

    private async Task RunRandomPickerAsync()
    {
        try
        {
            var displayed = GetDisplayedItems().ToArray();
            var selectedPool = RandomPickCandidates.SelectForLibrary(
                displayed,
                c => c.HasLocalFile,
                c => c.Watched);

            if (selectedPool.Count == 0)
            {
                AppToastService.Show(LocalizationService.Text("NoLocalMatchesForRandom"), InfoBarSeverity.Informational);
                return;
            }

            if (XamlRoot is null)
            {
                return;
            }

            var candidates = selectedPool
                .Select(TonightsPickCandidate.FromLibraryCard)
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
            else if (result.Action == TonightsPickAction.OpenDetails)
            {
                if (result.Candidate.Movie is not null)
                {
                    MovieSelected?.Invoke(this, result.Candidate.Movie);
                }
                else if (result.Candidate.Show is not null)
                {
                    ShowSelected?.Invoke(this, result.Candidate.Show);
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LibraryPage] RunRandomPickerAsync failed: {ex.Message}");
        }
    }

    private void UpdateViewModeToggleButtonVisuals()
    {
        if (ViewModeButton is null || ViewModeButtonText is null || ViewModeButtonIcon is null) return;
        bool isCompact = _viewMode == LibraryViewMode.Compact;
        var menuLabel = LocalizationService.Text("ViewModeMenuLabel");
        var posterLabel = LocalizationService.Text("ViewModePosterGrid");
        var wideLabel = LocalizationService.Text("ViewModeWideCards");

        ViewModeButtonText.Text = menuLabel;
        ViewModeButtonIcon.Glyph = isCompact ? "\uE8A9" : "\uEA37";
        if (ViewModeGridMenuItem is not null)
        {
            ViewModeGridMenuItem.Text = posterLabel;
            ViewModeGridMenuItem.IsChecked = !isCompact;
        }
        if (ViewModeWideMenuItem is not null)
        {
            ViewModeWideMenuItem.Text = wideLabel;
            ViewModeWideMenuItem.IsChecked = isCompact;
        }

        var activeLabel = $"{menuLabel}: {(isCompact ? wideLabel : posterLabel)}";
        ToolTipService.SetToolTip(ViewModeButton, activeLabel);
        ViewModeButton.SetValue(Microsoft.UI.Xaml.Automation.AutomationProperties.NameProperty, activeLabel);
    }

    private void ViewModeSelector_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!_isReady || sender.SelectedItem is not SelectorBarItem { Tag: string tag })
        {
            return;
        }

        var mode = LibraryViewModePreference.Parse(tag);
        if (mode != _viewMode)
        {
            ApplyViewMode(mode, persist: true);
        }
    }

    private void ApplyViewMode(LibraryViewMode mode, bool persist)
    {
        _viewMode = mode;
        var selected = mode == LibraryViewMode.Compact ? CompactViewModeItem : GridViewModeItem;
        if (!ReferenceEquals(ViewModeSelector.SelectedItem, selected))
        {
            ViewModeSelector.SelectedItem = selected;
        }

        UpdateViewModeToggleButtonVisuals();

        if (persist)
        {
            AppSettingsStore.WriteLibraryViewMode(mode);
        }

        var grid = MoviesGrid;
        var anchor = CaptureFirstVisibleItem(grid);
        var previousOffset = GetCurrentScrollOffset();
        var headerHeight = (grid.Header as FrameworkElement)?.ActualHeight ?? 0.0;
        var generation = ++_viewSwitchGeneration;
        var source = grid.ItemsSource;
        var resources = XamlApplication.Current.Resources;
        MoviesGrid.ItemTemplate = mode == LibraryViewMode.Compact
            ? (DataTemplate)Resources["LibraryHorizontalCardTemplate"]
            : (DataTemplate)Resources["LibraryMovieCardTemplate"];
        // Test compatibility references: HorizontalMovieCardTemplate
        MoviesGrid.ItemContainerStyle = mode == LibraryViewMode.Compact
            ? (Style)resources["MediaHorizontalGridViewItemStyle"]
            : (Style)resources["MediaGridViewItemStyle"];
        MoviesGrid.ItemsPanel = (ItemsPanelTemplate)Resources[mode == LibraryViewMode.Compact
            ? "LibraryHorizontalItemsPanel"
            : "LibraryMoviePosterItemsPanel"];

        DispatcherQueue.TryEnqueue(() =>
        {
            if (generation == _viewSwitchGeneration
                && ReferenceEquals(grid.ItemsSource, source)
                && (grid.Visibility == Visibility.Visible || anchor is null))
            {
                grid.UpdateLayout();
                ApplyLibraryLayout(MoviesGrid);
                if (anchor is not null)
                {
                    // Only jump to offset 0 (header fully shown) when the user was already
                    // within the header; scrolled just past it, keep the first row in place.
                    if (ReferenceEquals(anchor, grid.Items.Count > 0 ? grid.Items[0] : null)
                        && previousOffset <= headerHeight)
                    {
                        GetGridScrollViewer()?.ChangeView(null, 0.0, null, disableAnimation: true);
                    }
                    else
                    {
                        grid.ScrollIntoView(anchor, ScrollIntoViewAlignment.Leading);
                    }
                }
            }
        });
    }

    private readonly HashSet<ScrollViewer> _hookedScrollViewers = new();
    private ScrollViewer? _activeScrollViewer;

    private void LibraryGrid_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is GridView grid)
        {
            ApplyLibraryLayout(grid);
            EnsureGridScrollViewerHooked();
        }
    }

    // No one-shot latch: re-checked on Loaded/Activate/SizeChanged so a ScrollViewer
    // created late (or recreated by a template re-apply) still gets hooked, mirroring
    // MyListsPage. The HashSet dedupes; _activeScrollViewer ignores stale viewers.
    private void EnsureGridScrollViewerHooked()
    {
        var sv = GetGridScrollViewer();
        if (sv is null) return;
        if (_hookedScrollViewers.Add(sv))
        {
            sv.ViewChanged += GridScrollViewer_ViewChanged;
        }
        _activeScrollViewer = sv;
        UpdateScrollToTopVisibility(sv.VerticalOffset);
    }

    private void UnhookGridScrollViewers()
    {
        foreach (var sv in _hookedScrollViewers)
        {
            sv.ViewChanged -= GridScrollViewer_ViewChanged;
        }
        _hookedScrollViewers.Clear();
        _activeScrollViewer = null;
    }

    private void ScrollGridToTopImmediate()
    {
        EnsureGridScrollViewerHooked();
        GetGridScrollViewer()?.ChangeView(
            horizontalOffset: null, verticalOffset: 0.0, zoomFactor: null, disableAnimation: true);
        UpdateScrollToTopVisibility(0.0);
    }

    private void GridScrollViewer_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (sender is ScrollViewer sv && ReferenceEquals(sv, _activeScrollViewer))
        {
            UpdateScrollToTopVisibility(sv.VerticalOffset);
        }
    }

    private void UpdateScrollToTopVisibility(double verticalOffset)
    {
        var shouldShow = verticalOffset > 320.0;
        var target = shouldShow ? Visibility.Visible : Visibility.Collapsed;
        if (ScrollToTopButton.Visibility != target)
        {
            ScrollToTopButton.Visibility = target;
        }
    }

    private void ScrollToTopButton_Click(object sender, RoutedEventArgs e)
    {
        GetGridScrollViewer()?.ChangeView(horizontalOffset: null, verticalOffset: 0.0, zoomFactor: null, disableAnimation: false);
    }

    private void LibraryGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is GridView grid)
        {
            ApplyLibraryLayout(grid);
            EnsureGridScrollViewerHooked();
        }
    }

    private void HorizontalPanel_EffectiveViewportChanged(FrameworkElement sender, EffectiveViewportChangedEventArgs args)
    {
        if (sender is ItemsWrapGrid panel && double.IsFinite(args.EffectiveViewport.Width) && args.EffectiveViewport.Width > 0)
        {
            // Only record the width when it is actually applied; recording it while the grid
            // is collapsed (or for a stale panel) would suppress the layout pass that runs
            // when the grid becomes visible again at the same width.
            if (!ReferenceEquals(MoviesGrid.ItemsPanelRoot, panel)
                || MoviesGrid.Visibility != Visibility.Visible)
            {
                return;
            }

            if (double.IsFinite(_lastViewportWidth) && Math.Abs(args.EffectiveViewport.Width - _lastViewportWidth) < 0.5)
            {
                return;
            }

            _lastViewportWidth = args.EffectiveViewport.Width;
            ApplyLibraryLayout(MoviesGrid, args.EffectiveViewport.Width);
        }
    }

    private void ApplyLibraryLayout(GridView grid, double viewportWidth = double.NaN)
    {
        if (grid.Visibility != Visibility.Visible || grid.ActualWidth <= 0
            || grid.ItemsPanelRoot is not ItemsWrapGrid panel)
        {
            return;
        }

        var available = grid.ActualWidth - grid.Padding.Left - grid.Padding.Right;
        // The effective viewport also changes when a scrollbar consumes space without resizing the grid.
        if (double.IsFinite(viewportWidth) && viewportWidth > 0)
        {
            available = Math.Min(available, viewportWidth);
        }
        double cellWidth;
        double cellHeight;
        if (_viewMode == LibraryViewMode.Compact)
        {
            cellWidth = LibraryHorizontalLayout.Calculate(available).CellWidth;
            cellHeight = LibraryHorizontalLayout.CellHeight;
        }
        else
        {
            var metrics = LibraryPosterLayout.Calculate(available);
            cellWidth = metrics.CellWidth;
            cellHeight = metrics.ShowCellHeight;
        }
        if (!double.IsFinite(panel.ItemWidth) || Math.Abs(panel.ItemWidth - cellWidth) > 0.5)
        {
            panel.ItemWidth = cellWidth;
        }
        if (!double.IsFinite(panel.ItemHeight) || Math.Abs(panel.ItemHeight - cellHeight) > 0.5)
        {
            panel.ItemHeight = cellHeight;
        }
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

    private object? CaptureFirstVisibleItem(GridView grid)
    {
        if (grid.Items.Count == 0)
        {
            return null;
        }

        if (grid.ItemsPanelRoot is ItemsWrapGrid panel && panel.FirstVisibleIndex >= 0 && panel.FirstVisibleIndex < grid.Items.Count)
        {
            return grid.Items[panel.FirstVisibleIndex];
        }

        return null;
    }

    private void Refresh()
    {
        var searchPrompt = _mediaTypeFilter switch
        {
            "shows" => LocalizationService.Text("SearchTvShows"),
            "movies" => LocalizationService.Text("SearchLibrary"),
            _ => LocalizationService.Text("SearchAllLibrary") is var allPrompt && allPrompt != "SearchAllLibrary"
                ? allPrompt
                : (LocalizationService.FlowDirection == FlowDirection.RightToLeft ? "ابحث في مكتبتك" : "Search your library"),
        };
        SearchBox.PlaceholderText = $"{searchPrompt} (Ctrl+F)";
        var removeLabel = LocalizationService.Text("Remove");
        var activeFilterPills = new List<ActiveFilterPill>();
        void AddFilterPill(string key, string label) =>
            activeFilterPills.Add(new ActiveFilterPill(key, label, $"{removeLabel}: {label}"));

        if (_filterLocal != LibraryTriFilter.All)
            AddFilterPill("local", LocalizationService.Text(_filterLocal == LibraryTriFilter.Include ? "Local" : "FilterCloudOnly"));
        if (_filterWatched != LibraryTriFilter.All)
            AddFilterPill("watched", LocalizationService.Text(_filterWatched == LibraryTriFilter.Include ? "Watched" : "Unwatched"));
        if (_filterExcluded == LibraryTriFilter.All)
            AddFilterPill("excluded", LocalizationService.Text("ShowExcluded"));
        if (_filterPersonalRating is >= 1 and <= 10)
        {
            var formattedRating = LocalizationService.Digits(
                LocalizationService.Format("PersonalRatingFormat", RatingFlyoutHelper.FormatFiveScaleValue(_filterPersonalRating.Value)));
            AddFilterPill("personalRating", LocalizationService.Format("FilterPersonalRatingFormat", formattedRating));
        }
        else if (_filterRatedOnly)
            AddFilterPill("ratedOnly", LocalizationService.Text("FilterRatedOnly"));
        if (!string.IsNullOrWhiteSpace(_filterGenre))
            AddFilterPill("genre", LocalizationService.Genre(_filterGenre));
        if (_filterDecade is int decade)
            AddFilterPill("decade", LocalizationService.Digits(LocalizationService.Format("StatsDecadeFormat", decade)));
        if (_filterYear != LibraryYearRange.All)
            AddFilterPill("year", YearRangeLabel(_filterYear));
        if (_filterFavoritesOnly)
            AddFilterPill("favorites", LocalizationService.Text("Favorites"));
        if (_filterWatchlistOnly)
            AddFilterPill("watchlist", LocalizationService.Text("Watchlist"));
        if (_filterMatch != LibraryMatchFilter.All)
            AddFilterPill("match", LocalizationService.Text(_filterMatch == LibraryMatchFilter.Matched ? "FilterMatched" : "FilterNeedsReview"));
        if (!string.IsNullOrWhiteSpace(_filterCollection))
            AddFilterPill("collection", _filterCollection);
        if (!string.IsNullOrWhiteSpace(_filterRuntime))
            AddFilterPill("runtime", RuntimeFilterLabel(_filterRuntime));
        FilterButtonText.Text = LocalizationService.Text("Filter");
        var hasActiveFilters = activeFilterPills.Count > 0;
        if (FilterCountBadge is not null && FilterCountBadgeText is not null)
        {
            if (hasActiveFilters)
            {
                FilterCountBadgeText.Text = LocalizationService.Digits(activeFilterPills.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
                FilterCountBadge.Visibility = Visibility.Visible;
            }
            else
            {
                FilterCountBadge.Visibility = Visibility.Collapsed;
            }
        }
        if (FilterButton is not null)
        {
            if (hasActiveFilters &&
                XamlApplication.Current.Resources.TryGetValue("AccentFillColorDefaultBrush", out var accentObj) &&
                accentObj is Brush accentBrush)
            {
                FilterButton.BorderBrush = accentBrush;
                if (FilterIcon is not null)
                {
                    FilterIcon.Foreground = accentBrush;
                }
            }
            else
            {
                FilterButton.ClearValue(Control.BorderBrushProperty);
                FilterIcon?.ClearValue(IconElement.ForegroundProperty);
            }
        }
        if (ClearFiltersButton is not null)
        {
            ClearFiltersButton.Visibility = HasActiveFilters() ? Visibility.Visible : Visibility.Collapsed;
        }
        if (ActiveFiltersBar is not null && ActiveFiltersPillsControl is not null)
        {
            if (hasActiveFilters)
            {
                ActiveFiltersPillsControl.ItemsSource = activeFilterPills.ToArray();
                ActiveFiltersBar.Visibility = Visibility.Visible;
            }
            else
            {
                ActiveFiltersPillsControl.ItemsSource = Array.Empty<ActiveFilterPill>();
                ActiveFiltersBar.Visibility = Visibility.Collapsed;
            }
        }
        SortButtonText.Text = _sort switch
        {
            "recent" => LocalizationService.Text("SortRecent"),
            "title" => LocalizationService.Text("Title"),
            "added" => LocalizationService.Text("SortAdded"),
            "year" => LocalizationService.Text("Year"),
            "rating" => LocalizationService.Text("Rating"),
            "myrating" => LocalizationService.Text("SortMyRating"),
            "runtime" => LocalizationService.Text("SortRuntime"),
            _ => LocalizationService.Text("SortRecent"),
        };
        UpdateSortDirectionVisuals();

        if (!_isActivated)
        {
            return;
        }

        _needsRefreshOnActivate = false;

        if (_state == LibraryViewState.Ready && !AppServices.IsAvailable)
        {
            _state = LibraryViewState.Error;
        }

        var isLoading = _state == LibraryViewState.Loading;
        LoadingPanel.Visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;
        LoadingSkeletonOverlay.Visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;
        SetSkeletonCardsAnimating(isLoading);
        ErrorState.Visibility = _state == LibraryViewState.Error ? Visibility.Visible : Visibility.Collapsed;

        if (_state != LibraryViewState.Ready)
        {
            MoviesGrid.ItemsSource = Array.Empty<LibraryCardItem>();
            EmptyState.Visibility = Visibility.Collapsed;
            CountText.Text = string.Empty;
            if (_state == LibraryViewState.Error)
            {
                ScrollGridToTopImmediate();
            }
            return;
        }

        var count = PopulateLibrary();

        // The catalog read can fail after the visibility above was applied; show the error instead
        // of an empty grid that would read as "your library is empty".
        if (_state == LibraryViewState.Error)
        {
            ErrorState.Visibility = Visibility.Visible;
            MoviesGrid.ItemsSource = Array.Empty<LibraryCardItem>();
            EmptyState.Visibility = Visibility.Collapsed;
            CountText.Text = string.Empty;
            ScrollGridToTopImmediate();
            return;
        }

        CountText.Text = count == 0
            ? string.Empty
            : $"{LocalizationService.Number(count)} {LocalizationService.Text(count == 1 ? "ItemSingular" : "Items")}";

        var isEmpty = count == 0;
        MoviesGrid.Visibility = Visibility.Visible;
        EmptyState.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;

        if (!isEmpty)
        {
            return;
        }

        var filtered = _query.Length > 0 || HasActiveFilters() || _mediaTypeFilter != "all";
        EmptyState.Kind = filtered ? Controls.EmptyStateKind.NoResults : Controls.EmptyStateKind.EmptyLibrary;
        EmptyState.Title = LocalizationService.Text(filtered ? "NoResults" : "EmptyLibrary");
        EmptyState.Message = LocalizationService.Text(filtered ? "NoResultsHelp" : "EmptyLibraryHelp");
        EmptyState.ActionText = LocalizationService.Text(filtered ? "ClearSearch" : "OnboardingAddMedia");
        EmptyState.IsActionVisible = true;
        ScrollGridToTopImmediate();
    }

    private int PopulateLibrary()
    {
        var movieList = _mediaTypeFilter == "shows" ? (IReadOnlyList<MovieRecord>)[] : LoadMovies();
        var showList = _mediaTypeFilter == "movies" ? (IReadOnlyList<TVShowRecord>)[] : LoadShows();
        var reviewMatchCount = movieList.Count(IsUnmatchedWithoutPoster)
            + showList.Count(IsUnmatchedWithoutPoster);
        if (NeedsMatchReviewInfoBar is not null)
        {
            if (reviewMatchCount > 0 && !_reviewMatchBannerDismissed && _filterMatch != LibraryMatchFilter.NeedsReview)
            {
                NeedsMatchReviewInfoBar.Message = LocalizationService.Format("NeedsMatchReviewBannerFormat", reviewMatchCount);
                NeedsMatchReviewInfoBar.Visibility = Visibility.Visible;
                NeedsMatchReviewInfoBar.IsOpen = true;
            }
            else
            {
                NeedsMatchReviewInfoBar.IsOpen = false;
                NeedsMatchReviewInfoBar.Visibility = Visibility.Collapsed;
            }
        }
        var currentCatalogRevision = AppServices.IsAvailable ? AppServices.LibrarySnapshot.Catalog : 0;
        if (_filterGenresRevision != currentCatalogRevision)
        {
            // Consume the revision only after the combos actually rebuilt;
            // assigning first meant a throw poisoned the filter combos until
            // the next catalog change (slice C Library M2).
            try
            {
                PopulateAdvancedFilterCombos();
                _filterGenresRevision = currentCatalogRevision;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Trace.WriteLine($"[LibraryPage.PopulateLibrary] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            }
        }
        var currentPersonalRevision = AppServices.IsAvailable ? AppServices.LibrarySnapshot.Personal : -1;
        if (_personalStateRevision != currentPersonalRevision)
        {
            // The revision is consumed only when every read below succeeds.
            // Assigning it first (and substituting empty sets on failure)
            // poisoned favorites/watchlist/blacklist/ratings until the next
            // unrelated personal change — excluded movies reappeared and
            // stayed actionable (slice C Library M2). A failed read keeps
            // the previous cached set and retries on the next populate.
            var personalReadFailed = false;
            if (AppServices.IsAvailable)
            {
                try
                {
                    _blacklistedMovieIds = AppServices.Personal
                        .ListPersonalMovies(PersonalLibrarySection.Blacklisted)
                        .Select(m => m.Id)
                        .ToHashSet();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Trace.WriteLine($"[LibraryPage.PopulateLibrary] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
                    personalReadFailed = true;
                }

                try
                {
                    _cachedMovieRatings = AppServices.GetPersonalRatingsByKind("MOVIE");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Trace.WriteLine($"[LibraryPage.PopulateLibrary] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
                    personalReadFailed = true;
                }

                try
                {
                    _favoriteMovieIds = AppServices.Personal
                        .ListPersonalMovies(PersonalLibrarySection.Liked)
                        .Select(m => m.Id)
                        .ToHashSet();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Trace.WriteLine($"[LibraryPage.PopulateLibrary] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
                    personalReadFailed = true;
                }

                try
                {
                    _watchlistMovieIds = AppServices.Personal
                        .ListPersonalMovies(PersonalLibrarySection.Watchlist)
                        .Select(m => m.Id)
                        .ToHashSet();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Trace.WriteLine($"[LibraryPage.PopulateLibrary] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
                    personalReadFailed = true;
                }

                try
                {
                    _favoriteShowIds = AppServices.ShowPersonal
                        .ListShows(PersonalLibrarySection.Liked)
                        .Select(s => s.Id)
                        .ToHashSet();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Trace.WriteLine($"[LibraryPage.PopulateLibrary] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
                    personalReadFailed = true;
                }

                try
                {
                    _watchlistShowIds = AppServices.ShowPersonal
                        .ListShows(PersonalLibrarySection.Watchlist)
                        .Select(s => s.Id)
                        .ToHashSet();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Trace.WriteLine($"[LibraryPage.PopulateLibrary] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
                    personalReadFailed = true;
                }

                try
                {
                    _cachedShowRatings = AppServices.GetPersonalRatingsByKind("SHOW");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Trace.WriteLine($"[LibraryPage.PopulateLibrary] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
                    personalReadFailed = true;
                }
            }
            else
            {
                _blacklistedMovieIds = new HashSet<int>();
                _favoriteMovieIds = new HashSet<int>();
                _watchlistMovieIds = new HashSet<int>();
                _favoriteShowIds = new HashSet<int>();
                _watchlistShowIds = new HashSet<int>();
                _cachedMovieRatings = new Dictionary<int, int>();
                _cachedShowRatings = new Dictionary<int, int>();
            }

            if (!personalReadFailed)
            {
                _personalStateRevision = currentPersonalRevision;
            }
        }

        var movieRatings = _cachedMovieRatings;
        var showRatings = _cachedShowRatings;

        var movieCards = _mediaTypeFilter == "shows"
            ? Array.Empty<LibraryCardItem>()
            : movieList.Select(m =>
            {
                int? ur = movieRatings.TryGetValue(m.Id, out var r) ? r : null;
                if (!_cachedMovieCards.TryGetValue(m.Id, out var card) || card.Movie != m || card.UserRating != ur)
                {
                    // A record/rating change replaces the card object; carry
                    // the selection over instead of silently deselecting
                    // mid-selection (slice C Library M3).
                    var wasSelected = card?.IsSelected ?? false;
                    if (card is not null) card.Dispose();
                    card = new LibraryCardItem(m, ur) { IsSelected = wasSelected };
                    _cachedMovieCards[m.Id] = card;
                }
                return card;
            }).ToArray();
        var showCards = _mediaTypeFilter == "movies"
            ? Array.Empty<LibraryCardItem>()
            : showList.Select(s =>
            {
                int? ur = showRatings.TryGetValue(s.Id, out var r) ? r : null;
                if (!_cachedShowCards.TryGetValue(s.Id, out var card) || card.Show != s || card.UserRating != ur)
                {
                    var wasSelected = card?.IsSelected ?? false;
                    if (card is not null) card.Dispose();
                    card = new LibraryCardItem(s, GetShowCard(s, s.SeasonCount == 1
                        ? LocalizationService.Format("SeasonAvailableFormat", s.LocalEpisodeCount, s.EpisodeCount)
                        : LocalizationService.Format("SeasonsAvailableFormat", s.SeasonCount, s.LocalEpisodeCount, s.EpisodeCount)), ur)
                    { IsSelected = wasSelected };
                    _cachedShowCards[s.Id] = card;
                }
                return card;
            }).ToArray();

        IEnumerable<LibraryCardItem> items = movieCards.Concat(showCards);
        var selectedGenre = string.IsNullOrWhiteSpace(_filterGenre) ? null : LocalizationService.Genre(_filterGenre);

        items = items.Where(item =>
                LibraryFilterPolicy.Matches(
                    hasLocalFile: item.HasLocalFile,
                    watched: item.Watched,
                    isExcluded: !item.IsShow && _blacklistedMovieIds.Contains(item.Id),
                    genres: selectedGenre is null
                        ? Array.Empty<string>()
                        : (item.Movie?.Genres ?? item.Show?.Genres ?? Array.Empty<string>())
                            .Select(LocalizationService.Genre)
                            .ToArray(),
                    year: item.Year,
                    needsReviewOrPending: item.Movie is { } m
                        ? IsUnmatchedWithoutPoster(m)
                        : (item.Show is { } s && IsUnmatchedWithoutPoster(s)),
                    localFilter: _filterLocal,
                    watchedFilter: _filterWatched,
                    excludedFilter: _filterExcluded,
                    selectedGenre: selectedGenre,
                    yearRange: _filterYear,
                    matchFilter: _filterMatch,
                    userRating: item.UserRating,
                    ratedOnly: _filterRatedOnly,
                    selectedPersonalRating: _filterPersonalRating,
                    selectedDecade: _filterDecade,
                    isFavorite: item.IsShow ? _favoriteShowIds.Contains(item.Id) : _favoriteMovieIds.Contains(item.Id),
                    favoritesOnly: _filterFavoritesOnly,
                    inWatchlist: item.IsShow ? _watchlistShowIds.Contains(item.Id) : _watchlistMovieIds.Contains(item.Id),
                    watchlistOnly: _filterWatchlistOnly))
                     .Where(MatchesItem)
                     .Where(MatchesStage3Filters);

        var grouped = items.OrderBy(item => item.MetadataGroupRank);
        items = _sort switch
        {
            "title" => _sortDescending
                ? grouped.ThenByDescending(item => item.Title, StringComparer.CurrentCultureIgnoreCase)
                : grouped.ThenBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase),
            "added" => LibraryActivityOrdering.ByDateAdded(items, item => item.DateAdded, item => item.Id, _sortDescending),
            "year" => _sortDescending
                ? grouped.ThenByDescending(item => item.Year)
                : grouped.ThenBy(item => item.Year),
            "rating" => _sortDescending
                ? grouped.ThenByDescending(item => item.Rating).ThenBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase)
                : grouped.ThenBy(item => item.Rating).ThenBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase),
            "myrating" => _sortDescending
                ? grouped.ThenBy(item => item.UserRating.HasValue ? 0 : 1)
                         .ThenByDescending(item => item.UserRatingSortValue)
                         .ThenBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase)
                : grouped.ThenBy(item => item.UserRating.HasValue ? 0 : 1)
                         .ThenBy(item => item.UserRatingSortValue)
                         .ThenBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase),
            "runtime" => _sortDescending
                ? grouped.ThenByDescending(item => GetMovieRuntimeMinutes(item) ?? -1)
                         .ThenBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase)
                : grouped.ThenBy(item => GetMovieRuntimeMinutes(item) ?? int.MaxValue)
                         .ThenBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase),
            _ => LibraryActivityOrdering.ByRecent(items, item => item.LastOpenedAt, item => item.DateAdded, item => item.Id, _sortDescending),
        };

        var result = items.ToArray();
        MoviesGrid.ItemsSource = result;
        UpdateSelectionState();
        return result.Length;
    }

    /// <summary>
    /// The catalog rows for this visit, read once and then filtered in memory.
    /// <para>
    /// Refresh runs on every keystroke in the search box, every filter change and every navigation;
    /// reading the whole table each time put a database query behind each keystroke. The cache is
    /// invalidated when the catalog revision changes or the library is cleared. Activity-only returns
    /// reuse the rows and their artwork. A failure here is the page's error state, not a crash.
    /// </para>
    /// </summary>
    private IReadOnlyList<MovieRecord> LoadMovies()
    {
        if (_movies is not null)
        {
            return _movies;
        }

        try
        {
            var listItems = AppServices.Library.ListMovies();
            _movieRuntimeById.Clear();
            _movieCollectionById.Clear();
            foreach (var listItem in listItems)
            {
                _movieRuntimeById[listItem.Id] = listItem.RuntimeMinutes;
                _movieCollectionById[listItem.Id] = listItem.CollectionName;
            }
            var rows = AppServices.LocalizeMovies(listItems.Select(LibraryProjection.ToCard).ToArray());
            _movies = rows;
            _filterGenresRevision = -1;
            return rows;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[LibraryPage.LoadMovies] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            _movies = null;
            _state = LibraryViewState.Error;
            return [];
        }
    }

    /// <summary>
    /// The TV catalog for this visit, or null when it still has to be read. Same rule as the movie
    /// cache: read once per catalog revision, filter in memory.
    /// </summary>
    private IReadOnlyList<TVShowRecord>? _shows;
    /// <summary>
    /// Reads the shows grid from the catalog synchronously, caching the result in memory for this catalog revision.
    /// Matches LoadMovies() and HomePage.LoadShows() for instant, flicker-free rendering.
    /// </summary>
    private IReadOnlyList<TVShowRecord> LoadShows()
    {
        if (_shows is not null) return _shows;

        try
        {
            var rows = AppServices.LocalizeShows(AppServices.Tv.ListShows().Select(TvProjection.ToCard).ToArray());
            _shows = rows;
            _filterGenresRevision = -1;
            return rows;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[LibraryPage.LoadShows] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            _shows = null;
            // Same contract as LoadMovies: a failed read is the page's error
            // state, not a silently empty shows library (slice C Library M1).
            _state = LibraryViewState.Error;
            return [];
        }
    }

    private ShowCardItem GetShowCard(TVShowRecord show, string secondaryLine)
    {
        if (!_showCards.TryGetValue(show.Id, out var card)
            || !ReferenceEquals(card.Show, show) || card.SecondaryLine != secondaryLine)
        {
            card = new ShowCardItem(show, secondaryLine);
            _showCards[show.Id] = card;
        }
        return card;
    }

    private bool MatchesItem(LibraryCardItem item) =>
        _query.Length == 0
        || Contains(item.Title)
        || Contains(item.CanonicalTitle)
        || Contains(item.OriginalTitle)
        || Contains(item.Year.ToString(CultureInfo.InvariantCulture))
        || item.Genres.Any(Contains);

    private bool Contains(string? value) =>
        value is not null && value.Contains(_query, StringComparison.CurrentCultureIgnoreCase);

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

    private bool HasActiveFilters() =>
        _filterLocal != LibraryTriFilter.All ||
        _filterWatched != LibraryTriFilter.All ||
        _filterExcluded != LibraryTriFilter.Exclude ||
        !string.IsNullOrWhiteSpace(_filterGenre) ||
        _filterYear != LibraryYearRange.All ||
        _filterDecade.HasValue ||
        _filterFavoritesOnly ||
        _filterWatchlistOnly ||
        _filterMatch != LibraryMatchFilter.All ||
        !string.IsNullOrWhiteSpace(_filterCollection) ||
        !string.IsNullOrWhiteSpace(_filterRuntime) ||
        _filterRatedOnly ||
        _filterPersonalRating.HasValue;

    private static string YearRangeLabel(LibraryYearRange range) => range switch
    {
        LibraryYearRange.From2020 => LocalizationService.Text("Year2020Plus"),
        LibraryYearRange.Y2010s => LocalizationService.Text("Year2010s"),
        LibraryYearRange.Y2000s => LocalizationService.Text("Year2000s"),
        LibraryYearRange.Y1990s => LocalizationService.Text("Year1990s"),
        LibraryYearRange.Before1990 => LocalizationService.Text("YearBefore1990"),
        _ => LocalizationService.Text("FilterAll")
    };

    private void SyncFilterCheckBoxLabels()
    {
        if (FilterLocalAllButton is not null) FilterLocalAllButton.Content = LocalizationService.Text("FilterAll");
        if (FilterLocalOnlyButton is not null) FilterLocalOnlyButton.Content = LocalizationService.Text("Local");
        if (FilterCloudOnlyButton is not null) FilterCloudOnlyButton.Content = LocalizationService.Text("FilterCloudOnly");
        if (FilterWatchedAllButton is not null) FilterWatchedAllButton.Content = LocalizationService.Text("FilterAll");
        if (FilterWatchedOnlyButton is not null) FilterWatchedOnlyButton.Content = LocalizationService.Text("Watched");
        if (FilterUnwatchedOnlyButton is not null) FilterUnwatchedOnlyButton.Content = LocalizationService.Text("Unwatched");
        if (FilterExcludedCheckBox is not null)
        {
            FilterExcludedCheckBox.Content = LocalizationService.Text("ShowExcluded");
        }
        if (FilterRatedCheckBox is not null)
        {
            FilterRatedCheckBox.Content = LocalizationService.Text("FilterRatedOnly");
        }
        SyncFilterSegments();
    }

    private void SyncFilterSegments()
    {
        if (FilterLocalAllButton is not null) FilterLocalAllButton.IsChecked = _filterLocal == LibraryTriFilter.All;
        if (FilterLocalOnlyButton is not null) FilterLocalOnlyButton.IsChecked = _filterLocal == LibraryTriFilter.Include;
        if (FilterCloudOnlyButton is not null) FilterCloudOnlyButton.IsChecked = _filterLocal == LibraryTriFilter.Exclude;
        if (FilterWatchedAllButton is not null) FilterWatchedAllButton.IsChecked = _filterWatched == LibraryTriFilter.All;
        if (FilterWatchedOnlyButton is not null) FilterWatchedOnlyButton.IsChecked = _filterWatched == LibraryTriFilter.Include;
        if (FilterUnwatchedOnlyButton is not null) FilterUnwatchedOnlyButton.IsChecked = _filterWatched == LibraryTriFilter.Exclude;
    }

    private void FilterLocalSegment_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string tag }) return;
        _filterLocal = tag switch
        {
            "local" => LibraryTriFilter.Include,
            "cloud" => LibraryTriFilter.Exclude,
            _ => LibraryTriFilter.All
        };
        SyncFilterSegments();
        PersistLibraryState();
        Refresh();
    }

    private void FilterWatchedSegment_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string tag }) return;
        _filterWatched = tag switch
        {
            "watched" => LibraryTriFilter.Include,
            "unwatched" => LibraryTriFilter.Exclude,
            _ => LibraryTriFilter.All
        };
        SyncFilterSegments();
        PersistLibraryState();
        Refresh();
    }

    private static bool IsUnmatchedWithoutPoster(MovieRecord movie) =>
        string.IsNullOrWhiteSpace(movie.ExternalId) && string.IsNullOrWhiteSpace(movie.PosterReference);

    private static bool IsUnmatchedWithoutPoster(TVShowRecord show) =>
        string.IsNullOrWhiteSpace(show.ExternalId) && string.IsNullOrWhiteSpace(show.PosterReference);

    private void NeedsMatchReviewInfoBar_CloseButtonClick(InfoBar sender, object args)
    {
        _reviewMatchBannerDismissed = true;
        NeedsMatchReviewInfoBar.Visibility = Visibility.Collapsed;
    }

    private void NeedsMatchReviewAction_Click(object sender, RoutedEventArgs e)
    {
        _filterMatch = LibraryMatchFilter.NeedsReview;
        PersistLibraryState();
        Refresh();
    }

    private void PopulateAdvancedFilterCombos()
    {
        if (FilterGenreCombo is null || FilterYearCombo is null) return;
        _syncingFilterControls = true;
        try
        {
            var genres = (_movies ?? Array.Empty<MovieRecord>()).SelectMany(m => m.Genres)
                .Concat((_shows ?? Array.Empty<TVShowRecord>()).SelectMany(s => s.Genres))
                .Where(g => !string.IsNullOrWhiteSpace(g))
                .Select(LocalizationService.Genre)
                .Distinct(StringComparer.CurrentCultureIgnoreCase)
                .OrderBy(g => g, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            var genreItems = new List<ComboBoxItem>
            {
                new() { Content = $"{LocalizationService.Text("FilterGenre")}: {LocalizationService.Text("FilterAll")}", Tag = string.Empty }
            };
            foreach (var g in genres)
            {
                genreItems.Add(new ComboBoxItem { Content = g, Tag = g });
            }
            FilterGenreCombo.ItemsSource = genreItems.ToArray();
            var normalizedSelectedGenre = string.IsNullOrWhiteSpace(_filterGenre) ? null : LocalizationService.Genre(_filterGenre);
            var selectedGenreIdx = string.IsNullOrWhiteSpace(normalizedSelectedGenre)
                ? 0
                : Math.Max(0, genreItems.FindIndex(i => string.Equals(i.Tag as string, normalizedSelectedGenre, StringComparison.OrdinalIgnoreCase)));
            FilterGenreCombo.SelectedIndex = selectedGenreIdx;

            var yearItems = new ComboBoxItem[]
            {
                new() { Content = $"{LocalizationService.Text("FilterYear")}: {LocalizationService.Text("FilterAll")}", Tag = LibraryYearRange.All },
                new() { Content = LocalizationService.Text("Year2020Plus"), Tag = LibraryYearRange.From2020 },
                new() { Content = LocalizationService.Text("Year2010s"), Tag = LibraryYearRange.Y2010s },
                new() { Content = LocalizationService.Text("Year2000s"), Tag = LibraryYearRange.Y2000s },
                new() { Content = LocalizationService.Text("Year1990s"), Tag = LibraryYearRange.Y1990s },
                new() { Content = LocalizationService.Text("YearBefore1990"), Tag = LibraryYearRange.Before1990 }
            };
            FilterYearCombo.ItemsSource = yearItems;
            FilterYearCombo.SelectedIndex = Math.Max(0, Array.FindIndex(yearItems, i => Equals(i.Tag, _filterYear)));

            if (FilterCollectionCombo is not null)
            {
                var collections = _movieCollectionById.Values
                    .Where(c => !string.IsNullOrWhiteSpace(c))
                    .Select(c => c!)
                    .Distinct(StringComparer.CurrentCultureIgnoreCase)
                    .OrderBy(c => c, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();
                var collectionItems = new List<ComboBoxItem>
                {
                    new() { Content = $"{LocalizationService.Text("FilterCollection")}: {LocalizationService.Text("FilterAll")}", Tag = string.Empty }
                };
                foreach (var c in collections)
                {
                    collectionItems.Add(new ComboBoxItem { Content = c, Tag = c });
                }
                FilterCollectionCombo.ItemsSource = collectionItems.ToArray();
                FilterCollectionCombo.SelectedIndex = string.IsNullOrWhiteSpace(_filterCollection)
                    ? 0
                    : Math.Max(0, collectionItems.FindIndex(i => string.Equals(i.Tag as string, _filterCollection, StringComparison.OrdinalIgnoreCase)));
            }

            if (FilterRuntimeCombo is not null)
            {
                var runtimeItems = new ComboBoxItem[]
                {
                    new() { Content = $"{LocalizationService.Text("FilterRuntime")}: {LocalizationService.Text("FilterAll")}", Tag = string.Empty },
                    new() { Content = LocalizationService.Text("RuntimeUnder90"), Tag = "under90" },
                    new() { Content = LocalizationService.Text("Runtime90To120"), Tag = "90to120" },
                    new() { Content = LocalizationService.Text("RuntimeOver120"), Tag = "over120" },
                    new() { Content = LocalizationService.Text("QuickChipUnder2h"), Tag = "under120" }
                };
                FilterRuntimeCombo.ItemsSource = runtimeItems;
                FilterRuntimeCombo.SelectedIndex = string.IsNullOrWhiteSpace(_filterRuntime)
                    ? 0
                    : Math.Max(0, Array.FindIndex(runtimeItems, i => string.Equals(i.Tag as string, _filterRuntime, StringComparison.Ordinal)));
            }
        }
        finally
        {
            _syncingFilterControls = false;
        }
    }

    private void FilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingFilterControls) return;
        _filterGenre = (FilterGenreCombo?.SelectedItem as ComboBoxItem)?.Tag as string;
        if (string.IsNullOrWhiteSpace(_filterGenre)) _filterGenre = null;
        _filterYear = (FilterYearCombo?.SelectedItem as ComboBoxItem)?.Tag is LibraryYearRange yr ? yr : LibraryYearRange.All;
        if (_filterYear != LibraryYearRange.All) _filterDecade = null;
        _filterCollection = (FilterCollectionCombo?.SelectedItem as ComboBoxItem)?.Tag as string;
        if (string.IsNullOrWhiteSpace(_filterCollection)) _filterCollection = null;
        _filterRuntime = (FilterRuntimeCombo?.SelectedItem as ComboBoxItem)?.Tag as string;
        if (string.IsNullOrWhiteSpace(_filterRuntime)) _filterRuntime = null;
        PersistLibraryState();
        Refresh();
    }

    private void FilterCheckBox_Click(object sender, RoutedEventArgs e)
    {
        _filterExcluded = FilterExcludedCheckBox.IsChecked == true
            ? LibraryTriFilter.All
            : LibraryTriFilter.Exclude;
        _filterRatedOnly = FilterRatedCheckBox?.IsChecked == true;
        if (ReferenceEquals(sender, FilterRatedCheckBox))
        {
            _filterPersonalRating = null;
        }
        SyncFilterCheckBoxLabels();
        PersistLibraryState();
        Refresh();
    }

    private void MediaTypeItem_Checked(object sender, RoutedEventArgs e)
    {
        if (!_isReady || _syncingFilterControls) return;
        if (sender is RadioButton { Tag: string tag })
        {
            _mediaTypeFilter = tag;
            PersistLibraryState();
            Refresh();
        }
    }

    private void SortItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleMenuFlyoutItem { Tag: string sort })
        {
            _sort = sort;
            // Changing the field resets direction to that field's natural default: A-Z for Title,
            // highest/newest first for Recent, Date added, Year, and Rating.
            _sortDescending = DefaultDescendingFor(sort);
            UpdateSortSelectionUI();
            PersistLibraryState();
            Refresh();
        }
    }

    private void SortDirectionItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleMenuFlyoutItem { Tag: string dir })
        {
            _sortDescending = dir == "desc";
            UpdateSortSelectionUI();
            PersistLibraryState();
            Refresh();
        }
    }

    private void RestorePersistedLibraryState()
    {
        var state = AppSettingsStore.ReadLibraryState();
        _mediaTypeFilter = state.MediaTypeFilter;
        _sort = state.Sort;
        _sortDescending = state.SortDescending;

        if (MediaTypeAllItem != null) MediaTypeAllItem.IsChecked = _mediaTypeFilter == "all";
        if (MediaTypeMoviesItem != null) MediaTypeMoviesItem.IsChecked = _mediaTypeFilter == "movies";
        if (MediaTypeShowsItem != null) MediaTypeShowsItem.IsChecked = _mediaTypeFilter == "shows";

        UpdateSortSelectionUI();
    }

    private void PersistLibraryState()
    {
        if (!_isReady) return;
        AppSettingsStore.WriteLibraryState(new LibraryStateSnapshot(
            _mediaTypeFilter,
            _sort,
            _sortDescending,
            LibraryTriFilter.All,
            LibraryTriFilter.All,
            LibraryTriFilter.Exclude,
            null,
            LibraryYearRange.All,
            LibraryMatchFilter.All,
            false));
    }

    private void UpdateSortSelectionUI()
    {
        SortRecentItem.IsChecked = _sort == "recent";
        SortTitleItem.IsChecked = _sort == "title";
        SortAddedItem.IsChecked = _sort == "added";
        SortYearItem.IsChecked = _sort == "year";
        SortRatingItem.IsChecked = _sort == "rating";
        if (SortMyRatingItem is not null) SortMyRatingItem.IsChecked = _sort == "myrating";
        if (SortRuntimeItem is not null) SortRuntimeItem.IsChecked = _sort == "runtime";
        SortAscendingItem.IsChecked = !_sortDescending;
        SortDescendingItem.IsChecked = _sortDescending;
    }

    /// <summary>The natural starting direction for a sort field. Title reads A-Z; the rest read newest or highest first.</summary>
    private static bool DefaultDescendingFor(string sort) => sort != "title";

    /// <summary>
    /// Updates the DropDownButton accessible name and tooltip with the active criterion and direction.
    /// </summary>
    private void UpdateSortDirectionVisuals()
    {
        var criterion = _sort switch
        {
            "recent" => LocalizationService.Text("SortRecent"),
            "title" => LocalizationService.Text("Title"),
            "added" => LocalizationService.Text("SortAdded"),
            "year" => LocalizationService.Text("Year"),
            "rating" => LocalizationService.Text("Rating"),
            "myrating" => LocalizationService.Text("SortMyRating"),
            "runtime" => LocalizationService.Text("SortRuntime"),
            _ => LocalizationService.Text("SortRecent"),
        };
        var direction = LocalizationService.Text(_sortDescending ? "SortDescending" : "SortAscending");
        var label = $"{criterion} · {direction}";
        if (SortDirectionIcon is not null)
        {
            SortDirectionIcon.Glyph = _sortDescending ? "\uE74B" : "\uE74A";
        }
        ToolTipService.SetToolTip(SortButton, label);
        SortButton.SetValue(Microsoft.UI.Xaml.Automation.AutomationProperties.NameProperty, label);
    }

    private void ActiveFilterPill_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string key || string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        switch (key)
        {
            case "local":
                _filterLocal = LibraryTriFilter.All;
                SyncFilterSegments();
                break;
            case "watched":
                _filterWatched = LibraryTriFilter.All;
                SyncFilterSegments();
                break;
            case "excluded":
                _filterExcluded = LibraryTriFilter.Exclude;
                _syncingFilterControls = true;
                try
                {
                    if (FilterExcludedCheckBox is not null) FilterExcludedCheckBox.IsChecked = false;
                }
                finally
                {
                    _syncingFilterControls = false;
                }
                break;
            case "personalRating":
                _filterPersonalRating = null;
                break;
            case "ratedOnly":
                _filterRatedOnly = false;
                _syncingFilterControls = true;
                try
                {
                    if (FilterRatedCheckBox is not null) FilterRatedCheckBox.IsChecked = false;
                }
                finally
                {
                    _syncingFilterControls = false;
                }
                break;
            case "genre":
                _filterGenre = null;
                PopulateAdvancedFilterCombos();
                break;
            case "decade":
                _filterDecade = null;
                break;
            case "year":
                _filterYear = LibraryYearRange.All;
                PopulateAdvancedFilterCombos();
                break;
            case "favorites":
                _filterFavoritesOnly = false;
                break;
            case "watchlist":
                _filterWatchlistOnly = false;
                break;
            case "match":
                _filterMatch = LibraryMatchFilter.All;
                PopulateAdvancedFilterCombos();
                break;
            case "collection":
                _filterCollection = null;
                PopulateAdvancedFilterCombos();
                break;
            case "runtime":
                _filterRuntime = null;
                PopulateAdvancedFilterCombos();
                break;
            default:
                return;
        }

        PersistLibraryState();
        Refresh();
    }

    private void EmptyStateAction_Click(object sender, RoutedEventArgs e)
    {
        var filtered = _query.Length > 0 || HasActiveFilters() || _mediaTypeFilter != "all";
        if (!filtered)
        {
            AppToastService.Navigate("settings:library");
            return;
        }

        SearchBox.Text = string.Empty;
        _query = string.Empty;
        _filterLocal = LibraryTriFilter.All;
        _filterWatched = LibraryTriFilter.All;
        _filterExcluded = LibraryTriFilter.Exclude;
        _filterGenre = null;
        _filterYear = LibraryYearRange.All;
        _filterDecade = null;
        _filterFavoritesOnly = false;
        _filterWatchlistOnly = false;
        _filterMatch = LibraryMatchFilter.All;
        _filterCollection = null;
        _filterRuntime = null;
        _filterRatedOnly = false;
        _filterPersonalRating = null;
        _mediaTypeFilter = "all";
        _syncingFilterControls = true;
        try
        {
            if (MediaTypeAllItem != null) MediaTypeAllItem.IsChecked = true;
            if (FilterExcludedCheckBox != null) FilterExcludedCheckBox.IsChecked = false;
            if (FilterRatedCheckBox != null) FilterRatedCheckBox.IsChecked = false;
        }
        finally
        {
            _syncingFilterControls = false;
        }
        SyncFilterCheckBoxLabels();
        if (FilterStatusHeader is not null) FilterStatusHeader.Text = LocalizationService.Text("Status");
        if (FilterDetailsHeader is not null) FilterDetailsHeader.Text = LocalizationService.Text("Details");
        PopulateAdvancedFilterCombos();
        PersistLibraryState();
        Refresh();
    }

    private bool MatchesStage3Filters(LibraryCardItem item)
    {
        if (!string.IsNullOrWhiteSpace(_filterCollection))
        {
            if (item.IsShow || !_movieCollectionById.TryGetValue(item.Id, out var col) ||
                !string.Equals(col, _filterCollection, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(_filterRuntime))
        {
            var rt = GetMovieRuntimeMinutes(item);
            if (rt is not > 0) return false;
            var matches = _filterRuntime switch
            {
                "under90" => rt < 90,
                "90to120" => rt is >= 90 and <= 120,
                "over120" => rt > 120,
                "under120" => rt < 120,
                _ => true
            };
            if (!matches) return false;
        }

        return true;
    }

    private int? GetMovieRuntimeMinutes(LibraryCardItem item) =>
        !item.IsShow && _movieRuntimeById.TryGetValue(item.Id, out var rt) ? rt : null;

    private static string RuntimeFilterLabel(string bucket) => bucket switch
    {
        "under90" => LocalizationService.Text("RuntimeUnder90"),
        "90to120" => LocalizationService.Text("Runtime90To120"),
        "over120" => LocalizationService.Text("RuntimeOver120"),
        "under120" => LocalizationService.Text("QuickChipUnder2h"),
        _ => LocalizationService.Text("FilterRuntime")
    };


    public void ApplyGenreFilter(string genre)
    {
        if (LibraryNavigationFilter.ForGenre(genre) is { } filter)
        {
            ApplyNavigationFilter(filter);
        }
    }

    public void ApplyYearFilter(int year)
    {
        if (LibraryNavigationFilter.ForYear(year) is { } filter)
        {
            ApplyNavigationFilter(filter);
        }
    }

    public void ApplyNavigationFilter(LibraryNavigationFilter filter)
    {
        if (filter is null) return;

        SearchBox.Text = string.Empty;
        _query = string.Empty;
        _filterLocal = filter.LocalFilter;
        _filterWatched = filter.WatchedFilter;
        _filterExcluded = LibraryTriFilter.Exclude;
        _filterGenre = string.IsNullOrWhiteSpace(filter.Genre) ? null : filter.Genre.Trim();
        _filterDecade = LibraryFilterPolicy.NormalizeDecade(filter.Decade);
        _filterYear = _filterDecade.HasValue ? LibraryYearRange.All : filter.YearRange;
        _filterFavoritesOnly = filter.FavoritesOnly;
        _filterWatchlistOnly = filter.WatchlistOnly;
        _filterMatch = LibraryMatchFilter.All;
        _filterCollection = string.IsNullOrWhiteSpace(filter.Collection) ? null : filter.Collection.Trim();
        _filterRuntime = null;
        _filterPersonalRating = LibraryFilterPolicy.NormalizePersonalRating(filter.PersonalRating);
        _filterRatedOnly = filter.RatedOnly && !_filterPersonalRating.HasValue;
        _mediaTypeFilter = LibraryFilterPolicy.NormalizeMediaTypeFilter(filter.MediaTypeFilter);

        _syncingFilterControls = true;
        try
        {
            if (MediaTypeAllItem != null) MediaTypeAllItem.IsChecked = _mediaTypeFilter == "all";
            if (MediaTypeMoviesItem != null) MediaTypeMoviesItem.IsChecked = _mediaTypeFilter == "movies";
            if (MediaTypeShowsItem != null) MediaTypeShowsItem.IsChecked = _mediaTypeFilter == "shows";
            if (FilterExcludedCheckBox != null) FilterExcludedCheckBox.IsChecked = false;
            if (FilterRatedCheckBox != null) FilterRatedCheckBox.IsChecked = _filterRatedOnly;
        }
        finally
        {
            _syncingFilterControls = false;
        }

        SyncFilterCheckBoxLabels();
        if (FilterStatusHeader is not null) FilterStatusHeader.Text = LocalizationService.Text("Status");
        if (FilterDetailsHeader is not null) FilterDetailsHeader.Text = LocalizationService.Text("Details");
        PopulateAdvancedFilterCombos();
        PersistLibraryState();
        _needsRefreshOnActivate = !_isActivated;
        Refresh();
    }

    private void ErrorRetry_Click(object sender, RoutedEventArgs e) => SetState(LibraryViewState.Ready);

    private void MoviesGrid_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (_justFinishedMarquee)
        {
            _justFinishedMarquee = false;
            return;
        }

        if (e.ClickedItem is LibraryCardItem item)
        {
            bool isCtrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

            if (isCtrl || SelectedCount > 0)
            {
                ToggleItemSelection(item);
                return;
            }

            if (item.Show is { } show)
            {
                ShowSelected?.Invoke(this, show);
            }
            else if (item.Movie is { } movie)
            {
                MovieSelected?.Invoke(this, movie);
            }
        }
        else if (e.ClickedItem is MovieRecord movie)
        {
            MovieSelected?.Invoke(this, movie);
        }
    }

    private void LibraryGrid_ContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (sender is not GridView grid) return;

        var selectedItems = GetDisplayedItems().Where(item => item.IsSelected).ToList();
        if (selectedItems.Count > 1)
        {
            LibraryCardItem? clickedCard = null;
            if (e.OriginalSource is DependencyObject dep)
            {
                for (DependencyObject? current = dep; current is not null; current = VisualTreeHelper.GetParent(current))
                {
                    if (current is FrameworkElement { DataContext: LibraryCardItem card })
                    {
                        clickedCard = card;
                        break;
                    }
                }
            }

            if (clickedCard is not null && clickedCard.IsSelected)
            {
                e.Handled = true;
                var options = e.TryGetPosition(grid, out var position)
                    ? new FlyoutShowOptions { Position = position }
                    : new FlyoutShowOptions();
                _ = ShowBatchContextMenuAsync(grid, options, selectedItems);
                return;
            }
        }

        MediaCardContextMenu.ShowForContext(grid, e, _viewMode == LibraryViewMode.Compact,
            onChanged: () =>
            {
                ReconcileLocalSnapshotChanges();
                // Always refresh: favorites/watchlist/rated/genre filters
                // also make a changed card stop matching, and the old
                // watched/excluded-only condition left it displayed and
                // batch-actionable with its stale record (slice C M9).
                Refresh();
            },
            onOpenMovie: movie => MovieSelected?.Invoke(this, movie),
            onOpenShow: show => ShowSelected?.Invoke(this, show));
    }

    private async Task ShowBatchContextMenuAsync(
        GridView grid, FlyoutShowOptions options, List<LibraryCardItem> selectedItems)
    {
        // The direction labels need per-item personal state and the custom
        // lists: synchronous DB reads on the UI thread froze Select-All
        // right-clicks, and a stale card whose row was deleted threw out of
        // the ContextRequested handler uncaught (slice C Library M5). Read
        // off-thread, tolerate per-item failures (a deleted row counts as
        // "not favorite / not watchlisted" for label purposes; the batch
        // itself isolates and reports it), then show the menu. The menu
        // acts on this exact snapshot, so its labels describe the set that
        // will actually be mutated (M4).
        var generation = _activationGeneration;
        bool anyNotFav;
        bool anyNotWatchlist;
        IReadOnlyList<CustomList> customLists;
        try
        {
            (anyNotFav, anyNotWatchlist, customLists) = await Task.Run(() =>
            {
                var notFav = false;
                var notWatchlist = false;
                foreach (var item in selectedItems)
                {
                    try
                    {
                        if (item.IsShow)
                        {
                            var state = AppServices.ShowPersonal.GetState(item.Id);
                            notFav |= !state.IsFavorite;
                            notWatchlist |= !state.WatchLater;
                        }
                        else
                        {
                            var snapshot = AppServices.Personal.GetPersonalSnapshot(item.Id);
                            notFav |= snapshot.Preference != PersonalPreference.Liked;
                            notWatchlist |= !snapshot.Watchlisted;
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Trace.WriteLine($"[LibraryPage.ShowBatchContextMenu] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
                        notFav = true;
                        notWatchlist = true;
                    }
                }

                IReadOnlyList<CustomList> lists;
                try
                {
                    lists = AppServices.Personal.ListCustomLists();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Trace.WriteLine($"[LibraryPage.ShowBatchContextMenu] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
                    lists = [];
                }

                return (notFav, notWatchlist, lists);
            });
        }
        catch (Exception ex)
        {
            ShowHeaderNotification(MetadataErrorText.For(ex), isSuccess: false);
            return;
        }

        if (generation != _activationGeneration || !_isActivated)
        {
            return;
        }

        var menu = new MenuFlyout();
        int count = selectedItems.Count;

        var favItem = new MenuFlyoutItem
        {
            Text = anyNotFav
                ? LocalizationService.Format("AddSelectedToFavoritesFormat", count)
                : LocalizationService.Format("RemoveSelectedFromFavoritesFormat", count),
            Icon = new FontIcon { Glyph = anyNotFav ? "\uEB51" : "\uEB52" }
        };
        favItem.Click += async (_, _) =>
        {
            try
            {
                await SetSelectedFavoritesAsync(anyNotFav, selectedItems);
            }
            catch (Exception ex)
            {
                ShowHeaderNotification(MetadataErrorText.For(ex), isSuccess: false);
            }
        };
        menu.Items.Add(favItem);

        var watchlistItem = new MenuFlyoutItem
        {
            Text = anyNotWatchlist
                ? LocalizationService.Format("AddSelectedToWatchlistFormat", count)
                : LocalizationService.Format("RemoveSelectedFromWatchlistFormat", count),
            Icon = new FontIcon { Glyph = "\uE8FD" }
        };
        watchlistItem.Click += async (_, _) =>
        {
            try
            {
                await SetSelectedWatchlistAsync(anyNotWatchlist, selectedItems);
            }
            catch (Exception ex)
            {
                ShowHeaderNotification(MetadataErrorText.For(ex), isSuccess: false);
            }
        };
        menu.Items.Add(watchlistItem);

        bool anyUnwatched = selectedItems.Any(item => !item.Watched);
        var watchedItem = new MenuFlyoutItem
        {
            Text = anyUnwatched
                ? LocalizationService.Format("MarkSelectedWatchedFormat", count)
                : LocalizationService.Format("MarkSelectedUnwatchedFormat", count),
            Icon = new FontIcon { Glyph = anyUnwatched ? "\uE73E" : "\uE711" }
        };
        watchedItem.Click += async (_, _) =>
        {
            try { await SetSelectedWatchedAsync(anyUnwatched, selectedItems); }
            catch (Exception ex) { ShowHeaderNotification(MetadataErrorText.For(ex), isSuccess: false); }
        };
        menu.Items.Add(watchedItem);

        var selectedMovies = selectedItems.Where(i => !i.IsShow).ToList();
        if (selectedMovies.Count > 0)
        {
            bool anyNotExcluded = selectedMovies.Any(i => !_blacklistedMovieIds.Contains(i.Id));
            var excludeItem = new MenuFlyoutItem
            {
                Text = anyNotExcluded
                    ? LocalizationService.Format("ExcludeSelectedFormat", selectedMovies.Count)
                    : LocalizationService.Format("UnexcludeSelectedFormat", selectedMovies.Count),
                Icon = new FontIcon { Glyph = "\uE711" }
            };
            excludeItem.Click += async (_, _) =>
            {
                try { await SetSelectedExcludedAsync(anyNotExcluded, selectedItems); }
                catch (Exception ex) { ShowHeaderNotification(MetadataErrorText.For(ex), isSuccess: false); }
            };
            menu.Items.Add(excludeItem);
        }

        var addToListSub = new MenuFlyoutSubItem
        {
            Text = LocalizationService.Format("AddSelectedToListFormat", count),
            Icon = new FontIcon { Glyph = "\uE710" }
        };

        if (customLists.Count > 0)
        {
            foreach (var list in customLists)
            {
                var listItem = new MenuFlyoutItem
                {
                    Text = list.Name,
                    Icon = new FontIcon { Glyph = "\uE8B7" }
                };
                listItem.Click += async (_, _) =>
                {
                    try
                    {
                        await AddSelectedToCustomListAsync(list.Id, list.Name, selectedItems);
                    }
                    catch (Exception ex)
                    {
                        ShowHeaderNotification(MetadataErrorText.For(ex), isSuccess: false);
                    }
                };
                addToListSub.Items.Add(listItem);
            }
            addToListSub.Items.Add(new MenuFlyoutSeparator());
        }

        var createNewItem = new MenuFlyoutItem
        {
            Text = LocalizationService.Text("NewList") ?? "New list\u2026",
            Icon = new FontIcon { Glyph = "\uE710" }
        };
        createNewItem.Click += async (_, _) =>
        {
            try
            {
                await CreateNewListAndAddSelectedAsync(selectedItems);
            }
            catch (Exception ex)
            {
                ShowHeaderNotification(MetadataErrorText.For(ex), isSuccess: false);
            }
        };
        addToListSub.Items.Add(createNewItem);

        menu.Items.Add(addToListSub);
        menu.Items.Add(new MenuFlyoutSeparator());

        var clearItem = new MenuFlyoutItem
        {
            Text = LocalizationService.Text("ClearSelection"),
            Icon = new FontIcon { Glyph = "\uE711" }
        };
        clearItem.Click += (_, _) =>
        {
            try
            {
                ClearSelection();
            }
            catch (Exception ex)
            {
                ShowHeaderNotification(MetadataErrorText.For(ex), isSuccess: false);
            }
        };
        menu.Items.Add(clearItem);

        menu.ShowAt(grid, options);
    }

    // ---------------------------------------------------------------------
    // Batch actions (audit 2026-12-28 Library H1/H2 + D-A2).
    //
    // Every batch action shares one busy guard, per-item failure isolation
    // (one bad item must not abandon the rest half-applied with no Trakt
    // push, no refresh and a generic toast), tmdb resolution BEFORE the
    // local mutation, honest applied-only counting (a no-op item is never
    // pushed to Trakt — pushing it with "now" fabricated a play), and
    // click-order Trakt pushes: the pending action is registered
    // synchronously as each item is applied, and the push itself runs on
    // the ordered chain instead of a fire-and-forget Task.Run, so an
    // opposite batch cannot land first and exiting before the push runs
    // still leaves the durable pending row for the next sync to drain.
    // ---------------------------------------------------------------------

    private bool TryClaimBatch() =>
        System.Threading.Interlocked.Exchange(ref _batchWatchedBusy, 1) == 0;

    private void ReleaseBatch() =>
        System.Threading.Volatile.Write(ref _batchWatchedBusy, 0);

    private void EnqueueTraktPush(Func<Task> push)
    {
        // Called on the UI thread in click order; chaining preserves that
        // order end to end. Pending registration already happened per item
        // inside the batch loop (RegisterPendingQuietly), in click order
        // because the shared batch guard admits one batch at a time — the
        // MyLists/MovieDetails register-then-chain pattern, adapted to
        // batches whose applied set is only known item by item.
        _traktPushChain = _traktPushChain.ContinueWith(
            async _ =>
            {
                try { await push().ConfigureAwait(false); }
                catch (Exception ex) { AppDiagnosticsLog.Record("LibraryBatch", $"Trakt push failed: {ex.Message}"); }
            },
            System.Threading.CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default).Unwrap();
    }

    /// <summary>
    /// Registers one applied item's pending Trakt action from inside the
    /// batch loop, so an exit mid-batch still leaves a durable pending row
    /// for every item already changed locally. A registration failure is
    /// logged, not fatal to the item: the batch push's own upfront queueing
    /// covers items with no registration outstanding.
    /// </summary>
    private static void RegisterPendingQuietly(Action<TraktSyncService> register)
    {
        if (AppServices.Trakt is not TraktSyncService service)
        {
            return;
        }

        try
        {
            register(service);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Record("LibraryBatch", $"Trakt pending registration failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Shared batch continuation: clear only the batch's own selection
    /// (a selection made while the batch ran survives), reconcile, refresh,
    /// and re-select items that failed before changing anything so they can
    /// be retried alone. Landing on a later visit (generation changed)
    /// touches neither that visit's selection nor its UI — unless the user
    /// has already returned, in which case the cards are refreshed now
    /// instead of staying stale until the next leave/return.
    /// </summary>
    private void FinishBatch(
        HashSet<(bool IsShow, int Id)> batchKeys,
        HashSet<(bool IsShow, int Id)> failedKeys,
        int generation)
    {
        if (generation != _activationGeneration)
        {
            if (_isActivated)
            {
                ReconcileLocalSnapshotChanges();
                Refresh();
            }
            else
            {
                _needsRefreshOnActivate = true;
            }
            return;
        }

        ClearSelectionFor(batchKeys);
        ReconcileLocalSnapshotChanges();
        Refresh();
        if (failedKeys.Count > 0)
        {
            foreach (var card in GetDisplayedItems())
            {
                if (failedKeys.Contains((card.IsShow, card.Id)))
                {
                    card.IsSelected = true;
                }
            }
            UpdateSelectionState();
        }
    }

    private async Task SetSelectedFavoritesAsync(
        bool setFavorite,
        IReadOnlyList<LibraryCardItem>? snapshot = null)
    {
        if (!TryClaimBatch())
        {
            return;
        }

        try
        {
            var selected = snapshot ?? GetDisplayedItems().Where(item => item.IsSelected).ToList();
            if (selected.Count == 0) return;

            var generation = _activationGeneration;
            var batchKeys = selected.Select(item => (item.IsShow, item.Id)).ToHashSet();
            var movieTmdbIds = new List<long>();
            var showTmdbIds = new List<long>();
            var registeredMovieTmdb = new HashSet<int>();
            var registeredShowTmdb = new HashSet<int>();
            var completed = 0;
            Exception? failure = null;
            var failedKeys = new HashSet<(bool IsShow, int Id)>();

            await Task.Run(() =>
            {
                foreach (var item in selected)
                {
                    int? tmdbId = null;
                    var applied = false;
                    var mutationAttempted = false;
                    var collected = false;

                    void CollectApplied()
                    {
                        if (collected) return;
                        collected = true;
                        completed++;
                        if (tmdbId is > 0
                            && (item.IsShow ? registeredShowTmdb : registeredMovieTmdb).Add(tmdbId.Value))
                        {
                            (item.IsShow ? showTmdbIds : movieTmdbIds).Add(tmdbId.Value);
                            var id = tmdbId.Value;
                            RegisterPendingQuietly(service =>
                            {
                                if (item.IsShow) service.RegisterPendingShowFavorite(id, setFavorite);
                                else service.RegisterPendingMovieFavorite(id, setFavorite);
                            });
                        }
                    }

                    bool IsNowAtTarget()
                    {
                        try
                        {
                            return item.IsShow
                                ? AppServices.ShowPersonal.GetState(item.Id).IsFavorite == setFavorite
                                : (AppServices.Personal.GetPersonalSnapshot(item.Id).Preference
                                    == PersonalPreference.Liked) == setFavorite;
                        }
                        catch
                        {
                            return false;
                        }
                    }

                    try
                    {
                        tmdbId = item.IsShow
                            ? AppServices.GetShowTmdbId(item.Id)
                            : AppServices.GetMovieTmdbId(item.Id);
                        if (item.IsShow)
                        {
                            if (AppServices.ShowPersonal.GetState(item.Id).IsFavorite != setFavorite)
                            {
                                mutationAttempted = true;
                                AppServices.ShowPersonal.SetFavorite(item.Id, setFavorite);
                                applied = true;
                            }
                        }
                        else
                        {
                            var preference = AppServices.Personal.GetPersonalSnapshot(item.Id).Preference;
                            if (setFavorite && preference != PersonalPreference.Liked)
                            {
                                mutationAttempted = true;
                                AppServices.Personal.SetPersonalPreference(item.Id, PersonalPreference.Liked);
                                applied = true;
                            }
                            else if (!setFavorite && preference == PersonalPreference.Liked)
                            {
                                // Only clear a Liked value: clearing blindly
                                // also wiped a Blacklisted (excluded) state
                                // that appeared after the menu snapshot.
                                mutationAttempted = true;
                                AppServices.Personal.ClearPersonalPreference(item.Id);
                                applied = true;
                            }
                        }

                        if (applied)
                        {
                            CollectApplied();
                        }
                    }
                    catch (Exception ex)
                    {
                        // Throw after the local mutation landed (review
                        // 2026-12-28 R1): retry would see the item already
                        // at target, applied=false, and never push it.
                        // Re-read the state; if it landed, collect/register/
                        // push it now instead of stranding it as a failure.
                        if (mutationAttempted && IsNowAtTarget())
                        {
                            AppDiagnosticsLog.Record("LibraryBatch",
                                $"SetSelectedFavorites item {item.Id} threw after applying ({ex.Message}); state re-read confirms it landed, pushing it.");
                            CollectApplied();
                        }
                        else
                        {
                            failure ??= ex;
                            failedKeys.Add((item.IsShow, item.Id));
                        }
                    }
                }
            });

            if (AppServices.Trakt is { } trakt && (movieTmdbIds.Count > 0 || showTmdbIds.Count > 0))
            {
                EnqueueTraktPush(
                    () => trakt.PushBatchFavoritesAsync(movieTmdbIds, showTmdbIds, setFavorite));
            }

            FinishBatch(batchKeys, failedKeys, generation);
            if (generation == _activationGeneration)
            {
                if (failure is not null)
                {
                    AppDiagnosticsLog.Record("LibraryBatch",
                        $"SetSelectedFavorites partial failure ({completed}/{completed + failedKeys.Count}): {failure.Message}");
                    ShowHeaderNotification(
                        LocalizationService.Format("BatchWatchedPartialFormat", completed, completed + failedKeys.Count),
                        isSuccess: false);
                }
                else
                {
                    ShowHeaderNotification(
                        LocalizationService.Format(
                            setFavorite ? "AddedToFavoritesFormat" : "RemovedFromFavoritesFormat", completed),
                        isSuccess: true);
                }
            }
        }
        finally
        {
            ReleaseBatch();
        }
    }

    private async Task SetSelectedWatchlistAsync(
        bool setWatchlist,
        IReadOnlyList<LibraryCardItem>? snapshot = null)
    {
        if (!TryClaimBatch())
        {
            return;
        }

        try
        {
            var selected = snapshot ?? GetDisplayedItems().Where(item => item.IsSelected).ToList();
            if (selected.Count == 0) return;

            var generation = _activationGeneration;
            var batchKeys = selected.Select(item => (item.IsShow, item.Id)).ToHashSet();
            var movieTmdbIds = new List<long>();
            var showTmdbIds = new List<long>();
            var registeredMovieTmdb = new HashSet<int>();
            var registeredShowTmdb = new HashSet<int>();
            var completed = 0;
            Exception? failure = null;
            var failedKeys = new HashSet<(bool IsShow, int Id)>();

            await Task.Run(() =>
            {
                foreach (var item in selected)
                {
                    int? tmdbId = null;
                    var applied = false;
                    var mutationAttempted = false;
                    var collected = false;

                    void CollectApplied()
                    {
                        if (collected) return;
                        collected = true;
                        completed++;
                        if (tmdbId is > 0
                            && (item.IsShow ? registeredShowTmdb : registeredMovieTmdb).Add(tmdbId.Value))
                        {
                            (item.IsShow ? showTmdbIds : movieTmdbIds).Add(tmdbId.Value);
                            var id = tmdbId.Value;
                            RegisterPendingQuietly(service =>
                            {
                                if (item.IsShow) service.RegisterPendingShowWatchlist(id, setWatchlist);
                                else service.RegisterPendingMovieWatchlist(id, setWatchlist);
                            });
                        }
                    }

                    bool IsNowAtTarget()
                    {
                        try
                        {
                            return item.IsShow
                                ? AppServices.ShowPersonal.GetState(item.Id).WatchLater == setWatchlist
                                : AppServices.Personal.GetPersonalSnapshot(item.Id).Watchlisted == setWatchlist;
                        }
                        catch
                        {
                            return false;
                        }
                    }

                    try
                    {
                        tmdbId = item.IsShow
                            ? AppServices.GetShowTmdbId(item.Id)
                            : AppServices.GetMovieTmdbId(item.Id);
                        if (item.IsShow)
                        {
                            if (AppServices.ShowPersonal.GetState(item.Id).WatchLater != setWatchlist)
                            {
                                mutationAttempted = true;
                                AppServices.ShowPersonal.SetWatchLater(item.Id, setWatchlist);
                                applied = true;
                            }
                        }
                        else if (AppServices.Personal.GetPersonalSnapshot(item.Id).Watchlisted != setWatchlist)
                        {
                            mutationAttempted = true;
                            if (setWatchlist)
                                AppServices.Personal.AddToWatchlist(item.Id);
                            else
                                AppServices.Personal.RemoveFromWatchlist(item.Id);
                            applied = true;
                        }

                        if (applied)
                        {
                            CollectApplied();
                        }
                    }
                    catch (Exception ex)
                    {
                        // Throw after the local mutation landed (R1): retry
                        // would see the item at target and never push it.
                        if (mutationAttempted && IsNowAtTarget())
                        {
                            AppDiagnosticsLog.Record("LibraryBatch",
                                $"SetSelectedWatchlist item {item.Id} threw after applying ({ex.Message}); state re-read confirms it landed, pushing it.");
                            CollectApplied();
                        }
                        else
                        {
                            failure ??= ex;
                            failedKeys.Add((item.IsShow, item.Id));
                        }
                    }
                }
            });

            if (AppServices.Trakt is { } trakt && (movieTmdbIds.Count > 0 || showTmdbIds.Count > 0))
            {
                EnqueueTraktPush(
                    () => trakt.PushBatchWatchlistAsync(movieTmdbIds, showTmdbIds, setWatchlist));
            }

            FinishBatch(batchKeys, failedKeys, generation);
            if (generation == _activationGeneration)
            {
                if (failure is not null)
                {
                    AppDiagnosticsLog.Record("LibraryBatch",
                        $"SetSelectedWatchlist partial failure ({completed}/{completed + failedKeys.Count}): {failure.Message}");
                    ShowHeaderNotification(
                        LocalizationService.Format("BatchWatchedPartialFormat", completed, completed + failedKeys.Count),
                        isSuccess: false);
                }
                else
                {
                    ShowHeaderNotification(
                        LocalizationService.Format(
                            setWatchlist ? "AddedToWatchlistFormat" : "RemovedFromWatchlistFormat", completed),
                        isSuccess: true);
                }
            }
        }
        finally
        {
            ReleaseBatch();
        }
    }

    private async void BatchMarkWatchedButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var selected = GetDisplayedItems().Where(item => item.IsSelected).ToList();
            if (selected.Count == 0) return;
            bool anyUnwatched = selected.Any(item => !item.Watched);
            await SetSelectedWatchedAsync(anyUnwatched, selected);
        }
        catch (Exception ex)
        {
            ShowHeaderNotification(MetadataErrorText.For(ex), isSuccess: false);
        }
    }

    private async Task SetSelectedWatchedAsync(
        bool setWatched,
        IReadOnlyList<LibraryCardItem>? snapshot = null)
    {
        // Reentrancy guard: the batch button and the batch context menu both
        // land here, and a double-click used to run two concurrent batches
        // whose watched-direction "no events yet" check raced itself into
        // duplicate watch events. The guard now covers every batch action.
        if (!TryClaimBatch())
        {
            return;
        }

        try
        {
            var selected = snapshot ?? GetDisplayedItems().Where(item => item.IsSelected).ToList();
            if (selected.Count == 0) return;

            // Unwatched is destructive (every watch date deleted, removal
            // pushed to Trakt, no undo), so it confirms first; marking
            // watched stays one click.
            if (!setWatched
                && !await MarkUnwatchedConfirm.ForBatchAsync(XamlRoot, selected.Count))
            {
                return;
            }

            var generation = _activationGeneration;
            var batchKeys = selected.Select(item => (item.IsShow, item.Id)).ToHashSet();
            // One click-time timestamp for every item: the pending
            // registration fingerprint and the push must carry the same
            // watched-at or the push cannot claim its registration.
            var now = DateTimeOffset.UtcNow;
            var movieTmdbIds = new List<int>();
            var showTmdbIds = new List<int>();
            var registeredMovieTmdb = new HashSet<int>();
            var registeredShowTmdb = new HashSet<int>();
            var completed = 0;
            Exception? failure = null;
            // Items that failed (including partly-applied ones) stay
            // selected after the refresh so the user can retry just those.
            var failedKeys = new HashSet<(bool IsShow, int Id)>();

            await Task.Run(() =>
            {
                foreach (var item in selected)
                {
                    // Resolve the Trakt id BEFORE mutating: resolving after
                    // the local change meant a throw there (or mid-loop)
                    // left a changed item with no id collected, so its
                    // change was never pushed and the next pull resurrected it.
                    int? tmdbId = null;
                    var applied = false;
                    var mutationAttempted = false;
                    var collected = false;

                    void CollectApplied()
                    {
                        if (collected) return;
                        collected = true;
                        completed++;
                        if (tmdbId is > 0
                            && (item.IsShow ? registeredShowTmdb : registeredMovieTmdb).Add(tmdbId.Value))
                        {
                            (item.IsShow ? showTmdbIds : movieTmdbIds).Add(tmdbId.Value);
                            var id = tmdbId.Value;
                            RegisterPendingQuietly(service =>
                            {
                                if (item.IsShow) service.RegisterPendingShowWatched(id, now, setWatched);
                                else service.RegisterPendingMovieWatched(id, now, setWatched);
                            });
                        }
                    }

                    bool IsNowAtTarget()
                    {
                        try
                        {
                            if (item.IsShow)
                            {
                                var details = AppServices.Tv.GetShowDetails(item.Id);
                                var episodeCount = details.Seasons.Sum(season => season.Episodes.Count);
                                var watchedCount = details.Seasons.Sum(
                                    season => season.Episodes.Count(episode => episode.Watched));
                                return setWatched
                                    ? episodeCount > 0 && watchedCount >= episodeCount
                                    : watchedCount == 0;
                            }

                            var eventCount = AppServices.Personal.ListWatchEvents(item.Id).Count;
                            return setWatched ? eventCount > 0 : eventCount == 0;
                        }
                        catch
                        {
                            return false;
                        }
                    }

                    try
                    {
                        tmdbId = item.IsShow
                            ? AppServices.GetShowTmdbId(item.Id)
                            : AppServices.GetMovieTmdbId(item.Id);
                        if (item.IsShow)
                        {
                            var details = AppServices.Tv.GetShowDetails(item.Id);
                            var episodeCount = details.Seasons.Sum(season => season.Episodes.Count);
                            var watchedCount = details.Seasons.Sum(
                                season => season.Episodes.Count(episode => episode.Watched));
                            if (setWatched)
                            {
                                // Honest applied: an already-fully-watched
                                // show inserts 0 events and must not be
                                // pushed with "now" (fabricated play, D-A2).
                                if (episodeCount > 0 && watchedCount < episodeCount)
                                {
                                    mutationAttempted = true;
                                    // 28-S17: stamp the batch `now`, not a fresh
                                    // clock read, so local and Trakt agree.
                                    applied = AppServices.WatchHistory.RecordShowWatch(item.Id, now) > 0;
                                }
                            }
                            else if (watchedCount > 0)
                            {
                                mutationAttempted = true;
                                foreach (var season in details.Seasons)
                                {
                                    applied |= AppServices.WatchHistory.RemoveSeasonWatch(item.Id, season.Number) > 0;
                                }
                            }
                        }
                        else
                        {
                            if (setWatched)
                            {
                                if (AppServices.Personal.ListWatchEvents(item.Id).Count == 0)
                                {
                                    mutationAttempted = true;
                                    AppServices.Personal.RecordWatch(item.Id, now);
                                    applied = true;
                                }
                            }
                            else
                            {
                                var watchEvents = AppServices.Personal.ListWatchEvents(item.Id);
                                if (watchEvents.Count > 0)
                                {
                                    mutationAttempted = true;
                                }
                                foreach (var ev in watchEvents)
                                {
                                    AppServices.Personal.RemoveWatchEvent(ev.Id);
                                    applied = true;
                                }
                            }
                        }

                        // Only items that actually changed locally are
                        // counted, registered and pushed. A no-op in a mixed
                        // batch previously still pushed: watched fabricated
                        // an extra play today, unwatched sent the
                        // timestamp-less remove that deletes Trakt-only plays.
                        if (applied)
                        {
                            CollectApplied();
                        }
                    }
                    catch (Exception ex)
                    {
                        // One bad item must not abandon the rest of the batch
                        // half-applied with no Trakt push and no refresh.
                        // A partly-applied destructive item is NOT counted
                        // or pushed: the timestamp-less remove would wipe
                        // every Trakt play while local seasons/events
                        // remain (slice C Library M7). It stays selected
                        // for retry; the retry's remove then matches a
                        // fully-removed local state.
                        // But a throw AFTER the mutation fully landed
                        // (review 2026-12-28 R1) must not strand the item:
                        // retry would see it at target, applied=false, and
                        // never push it. Re-read the state; only a fully
                        // landed mutation is collected/registered/pushed.
                        if (mutationAttempted && IsNowAtTarget())
                        {
                            AppDiagnosticsLog.Record("LibraryBatch",
                                $"SetSelectedWatched item {item.Id} threw after applying ({ex.Message}); state re-read confirms it landed, pushing it.");
                            CollectApplied();
                        }
                        else
                        {
                            failure ??= ex;
                            failedKeys.Add((item.IsShow, item.Id));
                        }
                    }
                }
            });

            if (AppServices.Trakt is { } trakt && (movieTmdbIds.Count > 0 || showTmdbIds.Count > 0))
            {
                EnqueueTraktPush(async () =>
                {
                    foreach (var tmdbId in movieTmdbIds)
                    {
                        try { await trakt.PushMovieWatchedAsync(tmdbId, now, setWatched).ConfigureAwait(false); }
                        catch (Exception ex) { AppDiagnosticsLog.Record("LibraryBatch", $"PushMovieWatchedAsync failed: {ex.Message}"); }
                    }
                    foreach (var tmdbId in showTmdbIds)
                    {
                        try { await trakt.PushShowWatchedAsync(tmdbId, now, setWatched).ConfigureAwait(false); }
                        catch (Exception ex) { AppDiagnosticsLog.Record("LibraryBatch", $"PushShowWatchedAsync failed: {ex.Message}"); }
                    }
                });
            }

            FinishBatch(batchKeys, failedKeys, generation);
            if (generation == _activationGeneration)
            {
                if (failure is not null)
                {
                    AppDiagnosticsLog.Record("LibraryBatch",
                        $"SetSelectedWatched partial failure ({completed}/{completed + failedKeys.Count}): {failure.Message}");
                    ShowHeaderNotification(
                        LocalizationService.Format("BatchWatchedPartialFormat", completed, completed + failedKeys.Count),
                        isSuccess: false);
                }
                else
                {
                    ShowHeaderNotification(
                        LocalizationService.Format(
                            setWatched ? "BatchMarkedWatchedFormat" : "BatchMarkedUnwatchedFormat", completed),
                        isSuccess: true);
                }
            }
        }
        finally
        {
            ReleaseBatch();
        }
    }

    private async Task SetSelectedExcludedAsync(
        bool exclude,
        IReadOnlyList<LibraryCardItem>? snapshot = null)
    {
        if (!TryClaimBatch())
        {
            return;
        }

        try
        {
            var selectedMovies = (snapshot ?? GetDisplayedItems().Where(item => item.IsSelected).ToList())
                .Where(item => !item.IsShow)
                .ToList();
            if (selectedMovies.Count == 0) return;

            var generation = _activationGeneration;
            var batchKeys = selectedMovies.Select(item => (item.IsShow, item.Id)).ToHashSet();
            // Excluding a favorited movie overwrites Liked with Blacklisted
            // (one preference slot): the favorite is gone locally, so its
            // Trakt favorite is removed too instead of diverging silently.
            var favoriteRemovalTmdbIds = new List<long>();
            var registeredTmdb = new HashSet<int>();
            var completed = 0;
            Exception? failure = null;
            var failedKeys = new HashSet<(bool IsShow, int Id)>();

            await Task.Run(() =>
            {
                foreach (var item in selectedMovies)
                {
                    int? tmdbId = null;
                    var mutationAttempted = false;
                    var collected = false;

                    void CollectApplied()
                    {
                        if (collected) return;
                        collected = true;
                        completed++;
                        if (exclude && tmdbId is > 0 && registeredTmdb.Add(tmdbId.Value))
                        {
                            favoriteRemovalTmdbIds.Add(tmdbId.Value);
                            var id = tmdbId.Value;
                            RegisterPendingQuietly(service =>
                                service.RegisterPendingMovieFavorite(id, isFavorite: false));
                        }
                    }

                    bool IsNowAtTarget()
                    {
                        try
                        {
                            var preference = AppServices.Personal
                                .GetPersonalSnapshot(item.Id).Preference;
                            return exclude
                                ? preference == PersonalPreference.Blacklisted
                                : preference != PersonalPreference.Blacklisted;
                        }
                        catch
                        {
                            return false;
                        }
                    }

                    try
                    {
                        var preference = AppServices.Personal.GetPersonalSnapshot(item.Id).Preference;
                        if (exclude && preference != PersonalPreference.Blacklisted)
                        {
                            tmdbId = preference == PersonalPreference.Liked
                                ? AppServices.GetMovieTmdbId(item.Id)
                                : null;
                            mutationAttempted = true;
                            AppServices.Personal.SetPersonalPreference(item.Id, PersonalPreference.Blacklisted);
                            CollectApplied();
                        }
                        else if (!exclude && preference == PersonalPreference.Blacklisted)
                        {
                            // Only clear a Blacklisted value; un-excluding
                            // must not wipe a Liked state (slice C M8).
                            mutationAttempted = true;
                            AppServices.Personal.ClearPersonalPreference(item.Id);
                            CollectApplied();
                        }
                    }
                    catch (Exception ex)
                    {
                        // Throw after the local mutation landed (R1): retry
                        // would see the item at target and the favorite
                        // removal would never be pushed.
                        if (mutationAttempted && IsNowAtTarget())
                        {
                            AppDiagnosticsLog.Record("LibraryBatch",
                                $"SetSelectedExcluded item {item.Id} threw after applying ({ex.Message}); state re-read confirms it landed, pushing it.");
                            CollectApplied();
                        }
                        else
                        {
                            failure ??= ex;
                            failedKeys.Add((item.IsShow, item.Id));
                        }
                    }
                }
            });

            if (AppServices.Trakt is { } trakt && favoriteRemovalTmdbIds.Count > 0)
            {
                EnqueueTraktPush(
                    () => trakt.PushBatchFavoritesAsync(favoriteRemovalTmdbIds, [], isFavorite: false));
            }

            FinishBatch(batchKeys, failedKeys, generation);
            if (generation == _activationGeneration && failure is not null)
            {
                AppDiagnosticsLog.Record("LibraryBatch",
                    $"SetSelectedExcluded partial failure ({completed}/{completed + failedKeys.Count}): {failure.Message}");
                ShowHeaderNotification(
                    LocalizationService.Format("BatchWatchedPartialFormat", completed, completed + failedKeys.Count),
                    isSuccess: false);
            }
        }
        finally
        {
            ReleaseBatch();
        }
    }

    #region Batch Selection & Marquee

    public int SelectedCount => GetDisplayedItems().Count(item => item.IsSelected);

    private IEnumerable<LibraryCardItem> GetDisplayedItems()
    {
        if (MoviesGrid.ItemsSource is IEnumerable<LibraryCardItem> items)
        {
            return items;
        }
        return [];
    }

    private void ToggleItemSelection(LibraryCardItem item)
    {
        item.IsSelected = !item.IsSelected;
        UpdateSelectionState();
    }

    private void UpdateSelectionState()
    {
        var items = GetDisplayedItems().ToList();
        var selectedCount = items.Count(i => i.IsSelected);
        bool modeActive = selectedCount > 0;

        foreach (var card in items)
        {
            card.IsSelectionModeActive = modeActive;
        }

        if (modeActive)
        {
            SelectionCommandBar.Visibility = Visibility.Visible;
            // The button marks unwatched when everything selected is already
            // watched; label it for the action it will actually run (L2).
            BatchMarkWatchedButtonText.Text = LocalizationService.Text(
                items.Any(i => i.IsSelected && !i.Watched) ? "MarkWatched" : "MarkUnwatched");
            SelectedCountText.Text = LocalizationService.Format("SelectedItemsFormat", selectedCount);
            SelectAllButtonText.Text = (selectedCount == items.Count && items.Count > 0)
                ? LocalizationService.Text("DeselectAll")
                : LocalizationService.Text("SelectAll");
        }
        else
        {
            SelectionCommandBar.Visibility = Visibility.Collapsed;
        }
    }

    public void ClearSelection()
    {
        foreach (var item in GetDisplayedItems())
        {
            item.IsSelected = false;
            item.IsSelectionModeActive = false;
        }
        // Selection lives on the cached cards, which survive filtering:
        // clearing only the displayed items left filter-hidden items
        // selected, and the selection (and batch actions) resurrected when
        // the filter cleared (slice C Library M3).
        foreach (var card in _cachedMovieCards.Values)
        {
            card.IsSelected = false;
            card.IsSelectionModeActive = false;
        }
        foreach (var card in _cachedShowCards.Values)
        {
            card.IsSelected = false;
            card.IsSelectionModeActive = false;
        }
        UpdateSelectionState();
    }

    /// <summary>
    /// Clears selection only for the items a finished batch acted on, so a
    /// selection the user made while the batch ran is not wiped by its
    /// continuation (slice C Library M4).
    /// </summary>
    private void ClearSelectionFor(IReadOnlyCollection<(bool IsShow, int Id)> keys)
    {
        if (keys.Count == 0) return;
        var keySet = keys as HashSet<(bool IsShow, int Id)> ?? keys.ToHashSet();
        foreach (var item in GetDisplayedItems())
        {
            if (keySet.Contains((item.IsShow, item.Id)))
            {
                item.IsSelected = false;
            }
        }
        foreach (var (id, card) in _cachedMovieCards)
        {
            if (keySet.Contains((false, id))) card.IsSelected = false;
        }
        foreach (var (id, card) in _cachedShowCards)
        {
            if (keySet.Contains((true, id))) card.IsSelected = false;
        }
        UpdateSelectionState();
    }

    private void ClearSelectionButton_Click(object sender, RoutedEventArgs e) => ClearSelection();

    private void SelectAllButton_Click(object sender, RoutedEventArgs e)
    {
        var items = GetDisplayedItems().ToList();
        if (items.Count == 0) return;

        bool selectAll = items.Any(i => !i.IsSelected);
        foreach (var item in items)
        {
            item.IsSelected = selectAll;
        }
        UpdateSelectionState();
    }

    private void Card_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement fe)
        {
            TBDMovies.UI.Helpers.MotionHelper.AnimateHoverEnter(fe);
            if (fe.DataContext is LibraryCardItem item)
            {
                item.IsHovered = true;
            }
        }
    }

    private void Card_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is FrameworkElement fe)
        {
            TBDMovies.UI.Helpers.MotionHelper.AnimateHoverExit(fe);
            if (fe.DataContext is LibraryCardItem item)
            {
                item.IsHovered = false;
            }
        }
    }

    private bool _suppressMarquee;

    private void SelectionCircle_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _suppressMarquee = true;
        e.Handled = true;
        if (sender is FrameworkElement { DataContext: LibraryCardItem item })
        {
            ToggleItemSelection(item);
            MoviesGrid.Focus(FocusState.Programmatic);
        }
    }

    private void SelectionCircle_Tapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
    }

    private void SelectionCircle_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is Windows.System.VirtualKey.Space or Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            if (sender is FrameworkElement { DataContext: LibraryCardItem item })
            {
                ToggleItemSelection(item);
            }
        }
    }

    private Point _dragStartPoint;
    private bool _isPointerDown;
    private bool _isDraggingMarquee;
    private bool _justFinishedMarquee;
    private Dictionary<LibraryCardItem, bool>? _preDragSelection;
    private readonly HashSet<(bool IsShow, int Id)> _dragAccumulatedKeys = new();

    private void OnGridPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_suppressMarquee)
        {
            _suppressMarquee = false;
            return;
        }

        if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch)
        {
            return;
        }

        var ptr = e.GetCurrentPoint(SelectionCanvas);
        if (!ptr.Properties.IsLeftButtonPressed) return;

        if (e.OriginalSource is DependencyObject source && (IsInsideScrollBar(source) || IsInsideGridViewItem(source)))
        {
            return;
        }

        _dragStartPoint = ptr.Position;
        _isPointerDown = true;
        _isDraggingMarquee = false;
    }

    private void OnGridPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isPointerDown) return;

        var ptr = e.GetCurrentPoint(SelectionCanvas);
        if (!ptr.Properties.IsLeftButtonPressed)
        {
            OnGridPointerReleased(sender, e);
            return;
        }

        var currentPoint = ptr.Position;
        var deltaX = currentPoint.X - _dragStartPoint.X;
        var deltaY = currentPoint.Y - _dragStartPoint.Y;

        if (!_isDraggingMarquee)
        {
            if (Math.Abs(deltaX) > 6 || Math.Abs(deltaY) > 6)
            {
                _isDraggingMarquee = true;
                try
                {
                    MoviesGrid.CapturePointer(e.Pointer);
                }
                catch
                {
                }

                _dragAccumulatedKeys.Clear();
                foreach (var item in GetDisplayedItems())
                {
                    if (item.IsSelected)
                    {
                        _dragAccumulatedKeys.Add((item.IsShow, item.Id));
                    }
                }

                _preDragSelection = GetDisplayedItems().ToDictionary(i => i, i => i.IsSelected);
                SelectionRectangle.Visibility = Visibility.Visible;
            }
            else
            {
                return;
            }
        }

        var left = Math.Min(_dragStartPoint.X, currentPoint.X);
        var top = Math.Min(_dragStartPoint.Y, currentPoint.Y);
        var width = Math.Abs(deltaX);
        var height = Math.Abs(deltaY);

        Canvas.SetLeft(SelectionRectangle, left);
        Canvas.SetTop(SelectionRectangle, top);
        SelectionRectangle.Width = width;
        SelectionRectangle.Height = height;

        var marqueeRect = new Windows.Foundation.Rect(left, top, width, height);

        foreach (var item in GetDisplayedItems())
        {
            if (_dragAccumulatedKeys.Contains((item.IsShow, item.Id)))
            {
                item.IsSelected = true;
                continue;
            }

            if (MoviesGrid.ContainerFromItem(item) is FrameworkElement container && container.Visibility == Visibility.Visible)
            {
                try
                {
                    var transform = container.TransformToVisual(SelectionCanvas);
                    var bounds = transform.TransformBounds(new Windows.Foundation.Rect(0, 0, container.ActualWidth, container.ActualHeight));
                    bool intersects = Intersects(marqueeRect, bounds);

                    if (intersects)
                    {
                        _dragAccumulatedKeys.Add((item.IsShow, item.Id));
                        item.IsSelected = true;
                    }
                    else if (_preDragSelection != null && _preDragSelection.TryGetValue(item, out var wasSelected) && wasSelected)
                    {
                        item.IsSelected = true;
                    }
                }
                catch
                {
                }
            }
        }

        UpdateSelectionState();

        if (_isDraggingMarquee)
        {
            var scrollViewer = GetGridScrollViewer();
            if (scrollViewer is not null)
            {
                var gridHeight = MoviesGrid.ActualHeight;
                var pointerInGrid = e.GetCurrentPoint(MoviesGrid).Position;

                if (pointerInGrid.Y > gridHeight - 60)
                {
                    scrollViewer.ChangeView(null, scrollViewer.VerticalOffset + 25, null, true);
                }
                else if (pointerInGrid.Y < 60 && scrollViewer.VerticalOffset > 0)
                {
                    scrollViewer.ChangeView(null, Math.Max(0, scrollViewer.VerticalOffset - 25), null, true);
                }
            }
        }
    }

    private ScrollViewer? _gridScrollViewer;

    private ScrollViewer? GetGridScrollViewer()
    {
        if (_gridScrollViewer is not null)
        {
            // A template re-apply can replace the ScrollViewer; only reuse the cached
            // one while it is still a descendant of the grid.
            for (DependencyObject? node = _gridScrollViewer; node is not null; node = VisualTreeHelper.GetParent(node))
            {
                if (ReferenceEquals(node, MoviesGrid)) return _gridScrollViewer;
            }
            _gridScrollViewer = null;
        }
        _gridScrollViewer = FindChild<ScrollViewer>(MoviesGrid);
        return _gridScrollViewer;
    }

    private static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed) return typed;
            var descendant = FindChild<T>(child);
            if (descendant is not null) return descendant;
        }
        return null;
    }

    private void OnGridPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_isDraggingMarquee)
        {
            try
            {
                MoviesGrid.ReleasePointerCapture(e.Pointer);
            }
            catch
            {
            }

            SelectionRectangle.Visibility = Visibility.Collapsed;
            _isDraggingMarquee = false;
            _justFinishedMarquee = true;
            _dragAccumulatedKeys.Clear();
            _preDragSelection = null;
            UpdateSelectionState();

            if (SelectedCount > 0)
            {
                ClearSelectionButton.Focus(FocusState.Programmatic);
            }

            DispatcherQueue.TryEnqueue(() => _justFinishedMarquee = false);
        }

        _isPointerDown = false;
    }

    private static bool Intersects(Windows.Foundation.Rect a, Windows.Foundation.Rect b) =>
        !(a.Right < b.Left || a.Left > b.Right || a.Bottom < b.Top || a.Top > b.Bottom);

    private static bool IsInsideScrollBar(DependencyObject? obj)
    {
        while (obj != null)
        {
            if (obj is ScrollBar or Thumb) return true;
            obj = VisualTreeHelper.GetParent(obj);
        }
        return false;
    }

    private static bool IsInsideGridViewItem(DependencyObject? obj)
    {
        while (obj != null)
        {
            if (obj is GridViewItem) return true;
            obj = VisualTreeHelper.GetParent(obj);
        }
        return false;
    }

    private void AddToListFlyout_Opening(object? sender, object? e)
    {
        AddToListFlyout.Items.Clear();
        // Act on the selection as it was when the flyout opened, not
        // whatever is selected when the click lands (slice C Library M4).
        var snapshot = GetDisplayedItems().Where(item => item.IsSelected).ToList();

        try
        {
            var customLists = AppServices.Personal.ListCustomLists();
            if (customLists.Count > 0)
            {
                foreach (var list in customLists)
                {
                    var item = new MenuFlyoutItem
                    {
                        Text = list.Name,
                        Tag = list.Id,
                        Icon = new FontIcon { Glyph = "\uE8B7" }
                    };
                    item.Click += async (_, _) =>
                    {
                        try
                        {
                            await AddSelectedToCustomListAsync(list.Id, list.Name, snapshot);
                        }
                        catch (Exception ex)
                        {
                            ShowHeaderNotification(MetadataErrorText.For(ex), isSuccess: false);
                        }
                    };
                    AddToListFlyout.Items.Add(item);
                }

                AddToListFlyout.Items.Add(new MenuFlyoutSeparator());
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LibraryPage] ListCustomLists failed: {ex.Message}");
        }

        var createNewItem = new MenuFlyoutItem
        {
            Text = LocalizationService.Text("NewList") ?? "New list…",
            Icon = new FontIcon { Glyph = "\uE710" }
        };
        createNewItem.Click += async (_, _) =>
        {
            try
            {
                await CreateNewListAndAddSelectedAsync(snapshot);
            }
            catch (Exception ex)
            {
                ShowHeaderNotification(MetadataErrorText.For(ex), isSuccess: false);
            }
        };
        AddToListFlyout.Items.Add(createNewItem);
    }

    private async Task AddSelectedToCustomListAsync(
        int listId,
        string listName,
        IReadOnlyList<LibraryCardItem>? snapshot = null)
    {
        if (!TryClaimBatch())
        {
            return;
        }

        try
        {
            await AddSelectedToCustomListCoreAsync(listId, listName, snapshot);
        }
        finally
        {
            ReleaseBatch();
        }
    }

    /// <summary>Batch-guarded body of add-to-list; the caller holds the batch claim.</summary>
    private async Task AddSelectedToCustomListCoreAsync(
        int listId,
        string listName,
        IReadOnlyList<LibraryCardItem>? snapshot)
    {
        var selected = snapshot ?? GetDisplayedItems().Where(item => item.IsSelected).ToList();
        if (selected.Count == 0) return;

        var generation = _activationGeneration;
        var batchKeys = selected.Select(item => (item.IsShow, item.Id)).ToHashSet();
        try
        {
            var existingItems = await Task.Run(() => AppServices.Personal.ListCustomListItems(listId));
            var existingMovieIds = existingItems.Where(i => i.Kind == CustomListMediaKind.Movie).Select(i => i.Id).ToHashSet();
            var existingShowIds = existingItems.Where(i => i.Kind == CustomListMediaKind.Show).Select(i => i.Id).ToHashSet();

            var itemsToAdd = new List<LibraryCardItem>();
            int alreadyPresentCount = 0;

            foreach (var item in selected)
            {
                bool alreadyPresent = item.IsShow
                    ? existingShowIds.Contains(item.Id)
                    : existingMovieIds.Contains(item.Id);

                if (alreadyPresent)
                {
                    alreadyPresentCount++;
                }
                else
                {
                    itemsToAdd.Add(item);
                }
            }

            var addedItems = new List<LibraryCardItem>();
            Exception? failure = null;
            var failedKeys = new HashSet<(bool IsShow, int Id)>();
            if (itemsToAdd.Count > 0)
            {
                var movieTmdbIds = new List<long>();
                var showTmdbIds = new List<long>();
                var seenMovieTmdb = new HashSet<int>();
                var seenShowTmdb = new HashSet<int>();

                await Task.Run(() =>
                {
                    foreach (var item in itemsToAdd)
                    {
                        try
                        {
                            // Resolve the Trakt id before mutating, and
                            // isolate per item: one throw used to abandon
                            // the count/message/selection handling for the
                            // items already added (slice C Library H1).
                            var tmdb = item.IsShow
                                ? AppServices.GetShowTmdbId(item.Id)
                                : AppServices.GetMovieTmdbId(item.Id);
                            if (item.IsShow)
                                AppServices.Personal.AddShowToCustomList(listId, item.Id);
                            else
                                AppServices.Personal.AddMovieToCustomList(listId, item.Id);
                            addedItems.Add(item);
                            if (tmdb is > 0
                                && (item.IsShow ? seenShowTmdb : seenMovieTmdb).Add(tmdb.Value))
                            {
                                (item.IsShow ? showTmdbIds : movieTmdbIds).Add(tmdb.Value);
                            }
                        }
                        catch (Exception ex)
                        {
                            failure ??= ex;
                            failedKeys.Add((item.IsShow, item.Id));
                        }
                    }
                });

                if (AppServices.Trakt is { } trakt && (movieTmdbIds.Count > 0 || showTmdbIds.Count > 0))
                {
                    // No click-time registration: the repository already
                    // records the pending ADD in the add transaction. The
                    // push still goes through the ordered chain (H2).
                    EnqueueTraktPush(
                        () => trakt.PushBatchCustomListItemsAsync(listId, movieTmdbIds, showTmdbIds, isAdd: true));
                }
            }

            FinishBatch(batchKeys, failedKeys, generation);
            if (generation != _activationGeneration)
            {
                return;
            }

            if (failure is not null)
            {
                AppDiagnosticsLog.Record("LibraryBatch",
                    $"AddSelectedToCustomList partial failure ({addedItems.Count}/{itemsToAdd.Count}): {failure.Message}");
                ShowHeaderNotification(
                    LocalizationService.Format("BatchWatchedPartialFormat", addedItems.Count, itemsToAdd.Count),
                    isSuccess: false);
                return;
            }

            bool isRtl = LocalizationService.FlowDirection == FlowDirection.RightToLeft;
            string message;
            if (itemsToAdd.Count == 0)
            {
                message = isRtl
                    ? $"جميع العناصر المحددة موجودة بالفعل في \"{listName}\""
                    : $"All selected items are already in \"{listName}\"";
            }
            else
            {
                int moviesCount = addedItems.Count(i => !i.IsShow);
                int showsCount = addedItems.Count(i => i.IsShow);

                string duplicateNote = string.Empty;
                if (alreadyPresentCount > 0)
                {
                    duplicateNote = isRtl
                        ? (alreadyPresentCount == 1 ? " (تم استبعاد مكرر واحد)" : $" (تم استبعاد {alreadyPresentCount} مكرر)")
                        : (alreadyPresentCount == 1 ? " (1 duplicate skipped)" : $" ({alreadyPresentCount} duplicates skipped)");
                }

                if (moviesCount > 0 && showsCount > 0)
                {
                    message = isRtl
                        ? $"تمت إضافة {FormatMovieCount(moviesCount, true)} و {FormatShowCount(showsCount, true)} إلى \"{listName}\"{duplicateNote}"
                        : $"Added {FormatMovieCount(moviesCount, false)} and {FormatShowCount(showsCount, false)} to \"{listName}\"{duplicateNote}";
                }
                else if (moviesCount > 0)
                {
                    message = isRtl
                        ? $"تمت إضافة {FormatMovieCount(moviesCount, true)} إلى \"{listName}\"{duplicateNote}"
                        : $"Added {FormatMovieCount(moviesCount, false)} to \"{listName}\"{duplicateNote}";
                }
                else
                {
                    message = isRtl
                        ? $"تمت إضافة {FormatShowCount(showsCount, true)} إلى \"{listName}\"{duplicateNote}"
                        : $"Added {FormatShowCount(showsCount, false)} to \"{listName}\"{duplicateNote}";
                }
            }

            ShowHeaderNotification(message, isSuccess: addedItems.Count > 0);
        }
        catch (Exception ex)
        {
            if (generation == _activationGeneration)
            {
                ShowHeaderNotification(MetadataErrorText.For(ex), isSuccess: false);
            }
        }
    }

    private static string FormatMovieCount(int count, bool isRtl)
    {
        if (!isRtl) return count == 1 ? "1 movie" : $"{count} movies";
        if (count == 1) return "فيلم واحد";
        if (count == 2) return "فيلمان";
        if (count >= 3 && count <= 10) return $"{count} أفلام";
        return $"{count} فيلماً";
    }

    private static string FormatShowCount(int count, bool isRtl)
    {
        if (!isRtl) return count == 1 ? "1 TV show" : $"{count} TV shows";
        if (count == 1) return "مسلسل واحد";
        if (count == 2) return "مسلسلان";
        if (count >= 3 && count <= 10) return $"{count} مسلسلات";
        return $"{count} مسلسلاً";
    }

    private async Task CreateNewListAndAddSelectedAsync(
        IReadOnlyList<LibraryCardItem>? snapshot = null)
    {
        // Claim the batch slot before prompting and verify the selection
        // still exists before creating anything: creating first (which also
        // queues a Trakt CREATE_LIST) and then discovering the selection
        // was cleared while the prompt was open left an empty synced list
        // the user never asked to keep (slice C Library M11).
        var selected = snapshot ?? GetDisplayedItems().Where(item => item.IsSelected).ToList();
        if (selected.Count == 0 || !TryClaimBatch())
        {
            return;
        }

        var generation = _activationGeneration;
        try
        {
            var name = await PromptListNameAsync(LocalizationService.Text("NewList"), string.Empty);
            if (string.IsNullOrWhiteSpace(name)) return;

            // Re-verify after the prompt (review should-fix): a selection
            // cleared (or a navigation away) while the dialog was open must
            // not create and sync an empty list.
            if (generation != _activationGeneration)
            {
                return;
            }
            if (snapshot is null)
            {
                selected = GetDisplayedItems().Where(item => item.IsSelected).ToList();
                if (selected.Count == 0)
                {
                    return;
                }
            }

            var created = await Task.Run(() => AppServices.Personal.CreateCustomList(name));
            await AddSelectedToCustomListCoreAsync(created.Id, created.Name, selected);
        }
        catch (TBDMovies.Application.DuplicateCustomListNameException)
        {
            ShowHeaderNotification(LocalizationService.Text("DuplicateListName"), isSuccess: false);
        }
        catch (Exception ex)
        {
            ShowHeaderNotification(MetadataErrorText.For(ex), isSuccess: false);
        }
        finally
        {
            ReleaseBatch();
        }
    }

    private async Task<string?> PromptListNameAsync(string title, string value)
    {
        var input = new TextBox
        {
            Text = value,
            PlaceholderText = LocalizationService.Text("ListNamePlaceholder"),
            Style = (Style)XamlApplication.Current.Resources["FormInputTextBoxStyle"],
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

    private static void ShowHeaderNotification(string message, bool isSuccess)
    {
        AppToastService.Show(message, isSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
    }

    private void EscapeAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (SelectedCount > 0)
        {
            ClearSelection();
            args.Handled = true;
            Focus(FocusState.Programmatic);
        }
    }

    private void Page_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape && SelectedCount > 0)
        {
            ClearSelection();
            e.Handled = true;
            Focus(FocusState.Programmatic);
        }
    }

    private void Grid_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape && SelectedCount > 0)
        {
            ClearSelection();
            e.Handled = true;
            Focus(FocusState.Programmatic);
        }
    }

    private void OnGridPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape && SelectedCount > 0)
        {
            ClearSelection();
            e.Handled = true;
            Focus(FocusState.Programmatic);
        }
    }

    private void Page_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape && SelectedCount > 0)
        {
            ClearSelection();
            e.Handled = true;
            Focus(FocusState.Programmatic);
        }
    }

    private void OnLibraryPageLoaded(object sender, RoutedEventArgs e)
    {
        EnsureGridScrollViewerHooked();
        if (XamlRoot?.Content is UIElement rootContent)
        {
            // Remove first: a Loaded-without-Unloaded cycle (reparenting)
            // stacked duplicate handlers and double-raised navigation (L5).
            rootContent.RemoveHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler(OnRootPreviewKeyDown));
            rootContent.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler(OnRootPreviewKeyDown), handledEventsToo: true);
        }
    }

    private void OnLibraryPageUnloaded(object sender, RoutedEventArgs e)
    {
        if (XamlRoot?.Content is UIElement rootContent)
        {
            rootContent.RemoveHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler(OnRootPreviewKeyDown));
        }
        UnhookGridScrollViewers();
        Deactivate();
    }

    public void FocusSearchBox()
    {
        GetGridScrollViewer()?.ChangeView(horizontalOffset: null, verticalOffset: 0.0, zoomFactor: null, disableAnimation: false);
        SearchBox?.Focus(FocusState.Programmatic);
    }

    private void OnRootPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!_isActivated || Visibility != Visibility.Visible || XamlRoot is null || MainWindow.IsQuickSearchVisible) return;

        if (e.Key == Windows.System.VirtualKey.Escape && SelectedCount > 0)
        {
            ClearSelection();
            e.Handled = true;
            Focus(FocusState.Programmatic);
            return;
        }

        bool isCtrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        if (isCtrl && e.Key == Windows.System.VirtualKey.F)
        {
            FocusSearchBox();
            e.Handled = true;
            return;
        }

        var focused = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(XamlRoot);
        if (focused is TextBox or RichEditBox or PasswordBox) return;

        if (isCtrl && e.Key == Windows.System.VirtualKey.A)
        {
            SelectAllButton_Click(this, new RoutedEventArgs());
            e.Handled = true;
            return;
        }

        if (isCtrl && e.Key == Windows.System.VirtualKey.P)
        {
            var targetItem = GetDisplayedItems().FirstOrDefault(i => i.IsSelected);
            if (targetItem is { Movie: { } movie })
            {
                MovieSelected?.Invoke(this, movie);
                e.Handled = true;
            }
            else if (targetItem is { Show: { } show })
            {
                ShowSelected?.Invoke(this, show);
                e.Handled = true;
            }
        }
    }

    #endregion
}

public sealed record ActiveFilterPill(string Key, string Label, string RemoveAccessibleName);
