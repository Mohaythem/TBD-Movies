using System.Globalization;
using TBDMovies.Application.Dto;
using TBDMovies.Application.Playback;
using TBDMovies.Application.Repositories;
using TBDMovies.Domain.Library.Availability;
using TBDMovies.Domain.Library.Personal;
using TBDMovies.Domain.Playback;
using TBDMovies.UI.Models;
using TBDMovies.UI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace TBDMovies.UI.Views;

/// <summary>
/// The landing page: library totals, unified activity hub (continue watching & watch history), and the newest additions.
/// <para>
/// The movie totals, TV progression and persisted recent watch history all come from the local catalog.
/// </para>
/// </summary>
public sealed partial class HomePage : Page, ILocalizableView, IActivatableView, IDeactivatableView
{
    private IReadOnlyList<MovieRecord> _movies = [];
    private IReadOnlyList<TVShowRecord> _shows = [];
    private IReadOnlyList<WatchHistoryItem> _history = [];
    private IReadOnlyList<ListMediaItem> _watchlistItems = [];
    private IReadOnlyList<ListMediaItem> _recentItems = [];
    private IReadOnlyList<HomeActivityCard> _continueCards = [];
    private IReadOnlyList<WatchHistoryCardRecord> _historyCards = [];
    private IReadOnlyList<UpcomingEpisodeCardRecord> _upcomingCards = Array.Empty<UpcomingEpisodeCardRecord>();
    private readonly PostHandoffRequestLifetime _playbackRequests = new();
    private int _renderedContinueCount = -1;
    private int _renderedWatchlistCount = -1;
    private int _renderedUpcomingCount = -1;
    private int _renderedHistoryCount = -1;
    private int _renderedRecentCount = -1;
    private LibrarySnapshotToken? _lastLoadedSnapshot = null;
    private bool _activityDirty = false;
    private bool _playbackTrackingSubscribed = false;
    private bool _inboundWatcherSubscribed = false;
    private bool _isQuickScanningInbound = false;
    private bool _transitionsAttached = false;

    public HomePage()
    {
        this.InitializeComponent();
        RecentGrid.ItemContainerTransitions = [];
        WatchlistGrid.ItemContainerTransitions = [];
        RecentGrid.ContainerContentChanging += (_, e) => OnCardContainerContentChanging(e);
        WatchlistGrid.ContainerContentChanging += (_, e) => OnCardContainerContentChanging(e);
        this.SizeChanged += HomePage_SizeChanged;
        ContinueRowGrid.SizeChanged += HomePage_SizeChanged;
        UpcomingRowGrid.SizeChanged += HomePage_SizeChanged;
        WatchlistRowGrid.SizeChanged += WatchlistRowGrid_SizeChanged;
        HistoryRowGrid.SizeChanged += HomePage_SizeChanged;
        RecentRowGrid.SizeChanged += RecentRowGrid_SizeChanged;
        ContextRequested += Home_ContextRequested;
        Loaded += HomePage_Loaded;
        Unloaded += HomePage_Unloaded;
        ApplyLocalization();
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

    private void HomePage_Loaded(object sender, RoutedEventArgs e)
    {
        EnsurePlaybackTrackingSubscribed();
    }

    private void HomePage_Unloaded(object sender, RoutedEventArgs e)
    {
        UnsubscribePlaybackTracking();
        Deactivate();
    }

    private void OnInboundScanCompleted(object? sender, InboundScanResult result)
    {
        DispatcherQueue?.TryEnqueue(() =>
        {
            if (!IsLoaded) return;
            if (result.ImportedCount > 0)
            {
                _lastLoadedSnapshot = null;
                Activate();
            }
            ShowInboundQuickScanSummary(result, showEmptyMessage: false);
        });
    }

    private void OnPlaybackEnded(object? sender, int mediaFileId)
    {
        _activityDirty = true;
        DispatcherQueue?.TryEnqueue(() =>
        {
            if (IsLoaded)
            {
                RefreshActivityShelvesOnly();
            }
        });
    }

    private void EnsurePlaybackTrackingSubscribed()
    {
        if (!_inboundWatcherSubscribed && AppServices.InboundWatcher is { } watcher)
        {
            _inboundWatcherSubscribed = true;
            watcher.ScanCompleted += OnInboundScanCompleted;
        }

        if (_playbackTrackingSubscribed || !AppServices.IsAvailable) return;
        _playbackTrackingSubscribed = true;
        AppServices.PlaybackTracking.PlaybackEnded += OnPlaybackEnded;
    }

    private void UnsubscribePlaybackTracking()
    {
        if (_inboundWatcherSubscribed)
        {
            _inboundWatcherSubscribed = false;
            if (AppServices.InboundWatcher is { } watcher)
            {
                watcher.ScanCompleted -= OnInboundScanCompleted;
            }
        }

        if (_playbackTrackingSubscribed)
        {
            _playbackTrackingSubscribed = false;
            if (AppServices.IsAvailable)
            {
                AppServices.PlaybackTracking.PlaybackEnded -= OnPlaybackEnded;
            }
        }
    }

    public event EventHandler<MovieRecord>? MovieSelected;

    public event EventHandler<TVShowRecord>? ShowSelected;

    public event EventHandler? LibraryRequested;

    public event EventHandler<string>? ActivityListRequested;

    public void Activate()
    {
        EnsurePlaybackTrackingSubscribed();
        RefreshQuickScanButton();
        var currentSnapshot = AppServices.LibrarySnapshot;

        if (_lastLoadedSnapshot.HasValue)
        {
            if (_lastLoadedSnapshot.Value == currentSnapshot)
            {
                if (_activityDirty)
                {
                    RefreshActivityShelvesOnly();
                }
                TBDMovies.UI.Helpers.MotionHelper.AnimateStaggeredEntrance(
                    ContinueSection,
                    WatchlistSection,
                    CompactStripCard,
                    UpcomingSection,
                    HistorySection,
                    RecentSection);
                return;
            }

            if (currentSnapshot.Catalog == _lastLoadedSnapshot.Value.Catalog)
            {
                RefreshActivityShelvesOnly();
                _lastLoadedSnapshot = currentSnapshot;
                return;
            }
        }

        _movies = LoadMovies();
        _shows = LoadShows();
        _history = LoadHistory();
        _watchlistItems = LoadWatchlistItems();
        _recentItems = BuildRecentItems();
        _continueCards = BuildContinueWatching();
        _upcomingCards = BuildUpcomingCards();
        _historyCards = BuildHistoryCards();
        ApplyAdaptiveLayoutState();
        _renderedContinueCount = -1;
        _renderedWatchlistCount = -1;
        _renderedUpcomingCount = -1;
        _renderedHistoryCount = -1;
        _renderedRecentCount = -1;
        UpdateActivityShelves();
        _lastLoadedSnapshot = currentSnapshot;
        _activityDirty = false;

        if (!_transitionsAttached && _recentItems.Count > 0)
        {
            _transitionsAttached = true;
            RecentGrid.ItemContainerTransitions = [new AddDeleteThemeTransition()];
        }
    }

    private void RefreshActivityShelvesOnly()
    {
        _history = LoadHistory();
        _watchlistItems = LoadWatchlistItems();
        _continueCards = BuildContinueWatching();
        _upcomingCards = BuildUpcomingCards();
        _historyCards = BuildHistoryCards();
        ApplyAdaptiveLayoutState();
        _renderedContinueCount = -1;
        _renderedWatchlistCount = -1;
        _renderedUpcomingCount = -1;
        _renderedHistoryCount = -1;
        UpdateActivityShelves();
        _activityDirty = false;
    }

    public void Deactivate() => _playbackRequests.Cancel();

    protected override void OnNavigatedFrom(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        Deactivate();
        base.OnNavigatedFrom(e);
    }

    public void ApplyLocalization()
    {
        FlowDirection = LocalizationService.FlowDirection;
        UpdateGreetingText(_movies.Count + _shows.Count == 0);
        OnboardingTitleText.Text = LocalizationService.Text("HomeOnboardingTitle");
        OnboardingSubtitleText.Text = LocalizationService.Text("HomeOnboardingSubtitle");
        OnboardingAddMediaButton.Content = LocalizationService.Text("OnboardingAddMedia");
        OnboardingSettingsButton.Content = LocalizationService.Text("OnboardingOpenSettings");
        OnboardingFeatureMatchTitleText.Text = LocalizationService.Text("OnboardingFeatureMatchTitle");
        OnboardingFeatureMatchDescText.Text = LocalizationService.Text("OnboardingFeatureMatchDesc");
        OnboardingFeatureTrackingTitleText.Text = LocalizationService.Text("OnboardingFeatureTrackingTitle");
        OnboardingFeatureTrackingDescText.Text = LocalizationService.Text("OnboardingFeatureTrackingDesc");
        OnboardingFeatureSubtitlesTitleText.Text = LocalizationService.Text("OnboardingFeatureSubtitlesTitle");
        OnboardingFeatureSubtitlesDescText.Text = LocalizationService.Text("OnboardingFeatureSubtitlesDesc");
        ContinueHeadingText.Text = LocalizationService.Text("ContinueWatching");
        WatchlistHeadingText.Text = LocalizationService.Text("HomeFromWatchlist");
        CompactStripMessageText.Text = LocalizationService.Text("HomeCompactStripMessage");
        CompactOpenLibraryButton.Content = LocalizationService.Text("HomeOpenLibrary");
        HistoryHeadingText.Text = LocalizationService.Text("RecentlyWatched");
        UpcomingHeadingText.Text = LocalizationService.Text("UpcomingEpisodes");
        RecentHeadingText.Text = LocalizationService.Text("RecentlyAdded");
        SeeAllButton.Content = LocalizationService.Text("SeeAll");
        QuickScanInboundText.Text = LocalizationService.Text(_isQuickScanningInbound ? "QuickScanScanning" : "QuickScanInbound");
        RefreshQuickScanButton();
        ContinueSeeAllButton.Content = LocalizationService.Text("SeeAll");
        WatchlistSeeAllButton.Content = LocalizationService.Text("SeeAll");
        HistorySeeAllButton.Content = LocalizationService.Text("SeeAll");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ContinueSeeAllButton,
            $"{LocalizationService.Text("SeeAll")}: {LocalizationService.Text("ContinueWatching")}");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(WatchlistSeeAllButton,
            $"{LocalizationService.Text("SeeAll")}: {LocalizationService.Text("HomeFromWatchlist")}");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(HistorySeeAllButton,
            $"{LocalizationService.Text("SeeAll")}: {LocalizationService.Text("RecentlyWatched")}");

        if (_lastLoadedSnapshot.HasValue)
        {
            _upcomingCards = BuildUpcomingCards();
            _renderedUpcomingCount = -1;
            ApplyAdaptiveLayoutState();
            UpdateActivityShelves();
        }
    }

    /// <summary>A catalog read failure leaves Home with zero movies rather than taking the page down.</summary>
    private static IReadOnlyList<MovieRecord> LoadMovies()
    {
        try
        {
            return AppServices.LocalizeMovies(AppServices.Library.ListMovies().Select(LibraryProjection.ToCard).ToArray());
        }
        catch (Exception)
        {
            return Array.Empty<MovieRecord>();
        }
    }

    /// <summary>A catalog read failure leaves Home with no shows rather than taking the page down.</summary>
    private static IReadOnlyList<TVShowRecord> LoadShows()
    {
        try
        {
            return AppServices.LocalizeShows(AppServices.Tv.ListShows().Select(TvProjection.ToCard).ToArray());
        }
        catch (Exception)
        {
            return Array.Empty<TVShowRecord>();
        }
    }

    private static IReadOnlyList<WatchHistoryItem> LoadHistory()
    {
        try
        {
            return AppServices.ViewingActivity.ListRecentCompleted(50);
        }
        catch (Exception)
        {
            return [];
        }
    }

    private static IReadOnlyList<ListMediaItem> LoadWatchlistItems()
    {
        try
        {
            var movies = AppServices.Personal
                .ListPersonalMovies(PersonalLibrarySection.Watchlist)
                .Select(LibraryProjection.ToCard)
                .Select(m => (m.DateAdded, Item: new ListMediaItem(m, showLocalBadge: false, isLocal: false, localBadgeText: string.Empty)));
            var shows = AppServices.ShowPersonal
                .ListShows(PersonalLibrarySection.Watchlist)
                .Select(TvProjection.ToCard)
                .Select(s => (s.DateAdded, Item: new ListMediaItem(s, showLocalBadge: false, isLocal: false, localBadgeText: string.Empty)));
            return movies
                .Concat(shows)
                .OrderByDescending(x => x.DateAdded)
                .Select(x => x.Item)
                .ToArray();
        }
        catch (Exception)
        {
            return Array.Empty<ListMediaItem>();
        }
    }

    private IReadOnlyList<ListMediaItem> BuildRecentItems()
    {
        var movies = _movies.Select(m => (m.DateAdded, Item: new ListMediaItem(m, showLocalBadge: false, isLocal: false, localBadgeText: string.Empty)));
        var shows = _shows.Select(s => (s.DateAdded, Item: new ListMediaItem(s, showLocalBadge: false, isLocal: false, localBadgeText: string.Empty)));
        return movies
            .Concat(shows)
            .OrderByDescending(x => x.DateAdded)
            .Select(x => x.Item)
            .ToArray();
    }

    public static string HistoryTypeLabel(WatchEventMediaKind mediaKind) =>
        LocalizationService.Text(mediaKind == WatchEventMediaKind.Movie ? "HomeMovieType" : "HomeEpisodeType");

    public static Visibility UnavailableVisibility(bool isAvailable) => isAvailable ? Visibility.Collapsed : Visibility.Visible;

    public static string HistoryAutomationId(int eventId) => $"HomeHistoryCard_{eventId}";

    private IReadOnlyList<WatchHistoryCardRecord> BuildHistoryCards()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cards = new List<WatchHistoryCardRecord>();
        foreach (var item in _history)
        {
            var key = item.MediaKind == WatchEventMediaKind.Movie
                ? $"m:{item.Title.Trim().ToUpperInvariant()}:{item.Year?.ToString(CultureInfo.InvariantCulture) ?? string.Empty}"
                : item.SeasonNumber is int s && item.EpisodeNumber is int e
                    ? $"e:{(string.IsNullOrWhiteSpace(item.ShowTitle) ? item.Title : item.ShowTitle).Trim().ToUpperInvariant()}:{s}:{e}"
                    : $"id:{item.Id}";
            if (!seen.Add(key))
            {
                continue;
            }

            cards.Add(new WatchHistoryCardRecord(
                item.Id,
                item.MediaKind,
                item.MovieId,
                item.ShowId,
                HistoryTitle(item),
                HistoryContext(item),
                LocalizationService.Digits(item.WatchedAt.ToLocalTime().ToString("d", LocalizationService.Culture)),
                item.IsAvailable,
                item.IsAvailable ? string.Empty : LocalizationService.Text("Unavailable"),
                HistoryArtwork(item),
                item.Year));
        }

        return cards.ToArray();
    }

    // Completed-viewing cards use the same landscape artwork priority as Continue Watching.
    private static IEnumerable<string?> HistoryArtwork(WatchHistoryItem item) =>
        new[] { item.BackdropReference, item.ArtworkReference, item.PosterReference };

    public static string HistoryMetaLine(string watchedAt, WatchEventMediaKind mediaKind) =>
        $"{watchedAt} · {HistoryTypeLabel(mediaKind)}";

    private static string HistoryTitle(WatchHistoryItem item)
    {
        // The context line below identifies the individual episode.
        if (item.MediaKind == WatchEventMediaKind.Episode)
        {
            return string.IsNullOrWhiteSpace(item.ShowTitle) ? item.Title : item.ShowTitle;
        }

        return item.Title;
    }

    private static string HistoryContext(WatchHistoryItem item)
    {
        switch (item.MediaKind)
        {
            case WatchEventMediaKind.Movie when item.Year is int year:
                return LocalizationService.Digits(year.ToString(CultureInfo.InvariantCulture));

            // Keep the episode identity visible in the compact history card.
            case WatchEventMediaKind.Episode when item.SeasonNumber is int season && item.EpisodeNumber is int episode:
                return LocalizationService.Digits(LocalizationService.Format(
                    "HomeContinueEpisodeFormat", season, episode, item.Title));

            case WatchEventMediaKind.Episode:
                return item.ShowTitle ?? string.Empty;

            default:
                return string.Empty;
        }
    }

    private IReadOnlyList<HomeActivityCard> BuildContinueWatching()
    {
        try
        {
            var items = AppServices.ViewingActivity.ListActive(20);
            if (items.Count == 0) return Array.Empty<HomeActivityCard>();

            IReadOnlyDictionary<int, (int PositionSeconds, int DurationSeconds)> movieProgress;
            try
            {
                movieProgress = AppServices.Library.ListActivePlaybackProgress();
            }
            catch
            {
                movieProgress = new Dictionary<int, (int PositionSeconds, int DurationSeconds)>();
            }

            Dictionary<int, TvShowDetails>? showCache = null;
            return items.Select(item =>
            {
                double? resumeSeconds = null;
                double? durationSeconds = null;

                if (item.MovieId is int movieId)
                {
                    if (movieProgress.TryGetValue(movieId, out var prog)
                        && prog.PositionSeconds >= 10
                        && !(prog.DurationSeconds > 0 && (double)prog.PositionSeconds / prog.DurationSeconds >= 0.80))
                    {
                        resumeSeconds = prog.PositionSeconds;
                        if (prog.DurationSeconds > 0)
                        {
                            durationSeconds = prog.DurationSeconds;
                        }
                    }
                    else
                    {
                        resumeSeconds = AppServices.GetMovieResumeSeconds(movieId);
                    }
                }
                else if (item.EpisodeId is int episodeId)
                {
                    resumeSeconds = AppServices.GetEpisodeResumeSeconds(episodeId);
                    if (resumeSeconds is not null && item.ShowId is int showId)
                    {
                        showCache ??= new Dictionary<int, TvShowDetails>();
                        if (!showCache.TryGetValue(showId, out var details))
                        {
                            try
                            {
                                details = AppServices.Tv.GetShowDetails(showId);
                                showCache[showId] = details;
                            }
                            catch
                            {
                                details = null!;
                            }
                        }

                        var ep = details?.Seasons
                            .SelectMany(s => s.Episodes)
                            .FirstOrDefault(e => e.Id == episodeId);
                        if (ep?.RuntimeMinutes is int mins && mins > 0)
                        {
                            durationSeconds = mins * 60.0;
                        }
                    }
                }

                return new HomeActivityCard(item, resumeSeconds, durationSeconds);
            }).ToArray();
        }
        catch
        {
            return Array.Empty<HomeActivityCard>();
        }
    }

    private IReadOnlyList<UpcomingEpisodeCardRecord> BuildUpcomingCards()
    {
        try
        {
            var items = AppServices.ListUpcomingEpisodes(daysAhead: 30, limit: 24);
            if (items.Count == 0) return Array.Empty<UpcomingEpisodeCardRecord>();
            var todayUtc = DateTime.UtcNow.Date;
            return items.Select(item =>
            {
                var epTitle = string.IsNullOrWhiteSpace(item.EpisodeTitle) ? $"E{item.EpisodeNumber:D2}" : item.EpisodeTitle.Trim();
                var epLine = LocalizationService.Digits(LocalizationService.Format(
                    "HomeContinueEpisodeFormat",
                    item.SeasonNumber,
                    item.EpisodeNumber,
                    epTitle));
                var badge = LocalizationService.FormatUpcomingCountdown(item.AirDate, todayUtc);
                var fullDate = LocalizationService.Digits(item.AirDate.UtcDateTime.ToString("d", LocalizationService.Culture));
                return new UpcomingEpisodeCardRecord(
                    item.EpisodeId,
                    item.ShowId,
                    item.ShowTitle,
                    item.ShowYear,
                    epLine,
                    badge,
                    fullDate,
                    new[] { item.StillReference, item.ShowBackdropReference, item.ShowPosterReference });
            }).ToArray();
        }
        catch
        {
            return Array.Empty<UpcomingEpisodeCardRecord>();
        }
    }

    private void ApplyAdaptiveLayoutState()
    {
        var layout = HomePageLayoutPolicy.ResolveVisibility(
            _movies.Count + _shows.Count,
            _continueCards.Count,
            _watchlistItems.Count,
            _historyCards.Count,
            _recentItems.Count,
            _upcomingCards.Count);

        UpdateGreetingText(layout.ShowOnboarding);
        var headerVisibility = layout.ShowOnboarding ? Visibility.Collapsed : Visibility.Visible;
        PageTitleText.Visibility = headerVisibility;
        PageSubtitleText.Visibility = headerVisibility;
        OnboardingCard.Visibility = layout.ShowOnboarding ? Visibility.Visible : Visibility.Collapsed;
        ContinueSection.Visibility = layout.ShowContinueShelf ? Visibility.Visible : Visibility.Collapsed;
        WatchlistSection.Visibility = layout.ShowWatchlistShelf ? Visibility.Visible : Visibility.Collapsed;
        CompactStripCard.Visibility = layout.ShowCompactStrip ? Visibility.Visible : Visibility.Collapsed;
        UpcomingSection.Visibility = layout.ShowUpcomingShelf ? Visibility.Visible : Visibility.Collapsed;
        HistorySection.Visibility = layout.ShowHistoryShelf ? Visibility.Visible : Visibility.Collapsed;
        RecentSection.Visibility = layout.ShowRecentShelf ? Visibility.Visible : Visibility.Collapsed;

        if (!layout.ShowContinueShelf)
        {
            ContinueSeeAllButton.Visibility = Visibility.Collapsed;
        }

        if (!layout.ShowWatchlistShelf)
        {
            WatchlistSeeAllButton.Visibility = Visibility.Collapsed;
            WatchlistGrid.ItemsSource = Array.Empty<ListMediaItem>();
            _renderedWatchlistCount = 0;
        }

        if (!layout.ShowHistoryShelf)
        {
            HistorySeeAllButton.Visibility = Visibility.Collapsed;
        }
    }

    private void Home_ContextRequested(UIElement sender, Microsoft.UI.Xaml.Input.ContextRequestedEventArgs e)
        => MediaCardContextMenu.ShowForContext(this, e,
            onChanged: () =>
            {
                _activityDirty = true;
                if (IsLoaded)
                {
                    RefreshActivityShelvesOnly();
                }
            },
            onOpenMovie: movie => MovieSelected?.Invoke(this, movie),
            onOpenShow: show => ShowSelected?.Invoke(this, show));

    private void HomePage_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateActivityShelves();

    private void WatchlistRowGrid_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateWatchlistShelf();

    private void RecentRowGrid_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateRecentShelf();

    private double GetAvailableShelfWidth()
    {
        if (ContinueSection.Visibility == Visibility.Visible && ContinueRowGrid.ActualWidth > 0)
            return ContinueRowGrid.ActualWidth;
        if (WatchlistSection.Visibility == Visibility.Visible && WatchlistRowGrid.ActualWidth > 0)
            return WatchlistRowGrid.ActualWidth;
        if (UpcomingSection.Visibility == Visibility.Visible && UpcomingRowGrid.ActualWidth > 0)
            return UpcomingRowGrid.ActualWidth;
        if (HistorySection.Visibility == Visibility.Visible && HistoryRowGrid.ActualWidth > 0)
            return HistoryRowGrid.ActualWidth;
        if (RecentSection.Visibility == Visibility.Visible && RecentRowGrid.ActualWidth > 0)
            return RecentRowGrid.ActualWidth;
        if (double.IsFinite(ActualWidth) && ActualWidth > 64)
            return ActualWidth - 64;
        return ActualWidth;
    }

    private void UpdateWatchlistShelf()
    {
        if (WatchlistSection.Visibility != Visibility.Visible)
        {
            return;
        }

        var width = WatchlistRowGrid.ActualWidth;
        if (!double.IsFinite(width) || width <= 0)
        {
            width = GetAvailableShelfWidth();
            if (!double.IsFinite(width) || width <= 0) return;
        }

        var cellWidth = (double)Microsoft.UI.Xaml.Application.Current.Resources["MediaCardItemWidth"];
        var height = WatchlistRowGrid.ActualHeight > 0
            ? WatchlistRowGrid.ActualHeight
            : (double)Microsoft.UI.Xaml.Application.Current.Resources["MediaCardItemHeight"];

        WatchlistRowGrid.Clip = new RectangleGeometry
            { Rect = new Windows.Foundation.Rect(0, 0, width, height) };

        var watchlistCount = HomeActivityLayout.CalculateItemsToRender(width, _watchlistItems.Count, cellWidth, 0);
        if (watchlistCount != _renderedWatchlistCount)
        {
            _renderedWatchlistCount = watchlistCount;
            WatchlistGrid.ItemsSource = _watchlistItems.Take(watchlistCount).ToArray();
        }
        WatchlistSeeAllButton.Visibility = HomeActivityLayout.ShouldShowSeeAll(width, _watchlistItems.Count, cellWidth, 0)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateRecentShelf()
    {
        var width = RecentRowGrid.ActualWidth;
        if (!double.IsFinite(width) || width <= 0)
        {
            width = GetAvailableShelfWidth();
            if (!double.IsFinite(width) || width <= 0) return;
        }

        var cellWidth = (double)Microsoft.UI.Xaml.Application.Current.Resources["MediaCardItemWidth"];
        var height = RecentRowGrid.ActualHeight > 0
            ? RecentRowGrid.ActualHeight
            : (double)Microsoft.UI.Xaml.Application.Current.Resources["MediaCardItemHeight"];

        RecentRowGrid.Clip = new RectangleGeometry
            { Rect = new Windows.Foundation.Rect(0, 0, width, height) };

        var recentCount = HomeActivityLayout.CalculateItemsToRender(width, _recentItems.Count, cellWidth, 0);
        if (recentCount != _renderedRecentCount)
        {
            _renderedRecentCount = recentCount;
            RecentGrid.ItemsSource = _recentItems.Take(recentCount).ToArray();
        }
        SeeAllButton.Visibility = HomeActivityLayout.ShouldShowSeeAll(width, _recentItems.Count, cellWidth, 0)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateActivityShelves()
    {
        var availableWidth = GetAvailableShelfWidth();
        if (double.IsFinite(availableWidth) && availableWidth > 0)
        {
            var clipRect = new Windows.Foundation.Rect(0, 0, availableWidth, 196);
            ContinueRowGrid.Clip = new RectangleGeometry { Rect = clipRect };
            UpcomingRowGrid.Clip = new RectangleGeometry { Rect = clipRect };
            HistoryRowGrid.Clip = new RectangleGeometry { Rect = clipRect };
        }

        var continueRender = HomeActivityLayout.CalculateItemsToRender(availableWidth, _continueCards.Count);
        var upcomingRender = HomeActivityLayout.CalculateItemsToRender(availableWidth, _upcomingCards.Count);
        var historyRender = HomeActivityLayout.CalculateItemsToRender(availableWidth, _historyCards.Count);

        if (continueRender != _renderedContinueCount)
        {
            _renderedContinueCount = continueRender;
            ContinueRepeater.ItemsSource = _continueCards.Take(continueRender).ToArray();
        }

        if (upcomingRender != _renderedUpcomingCount)
        {
            _renderedUpcomingCount = upcomingRender;
            UpcomingRepeater.ItemsSource = _upcomingCards.Take(upcomingRender).ToArray();
        }

        if (historyRender != _renderedHistoryCount)
        {
            _renderedHistoryCount = historyRender;
            HistoryRepeater.ItemsSource = _historyCards.Take(historyRender).ToArray();
        }

        ContinueSeeAllButton.Visibility = HomeActivityLayout.ShouldShowSeeAll(availableWidth, _continueCards.Count)
            ? Visibility.Visible : Visibility.Collapsed;
        HistorySeeAllButton.Visibility = HomeActivityLayout.ShouldShowSeeAll(availableWidth, _historyCards.Count)
            ? Visibility.Visible
            : Visibility.Collapsed;
        UpdateWatchlistShelf();
        UpdateRecentShelf();
    }

    private void UpdateGreetingText(bool isEmptyLibrary)
    {
        PageTitleText.Text = LocalizationService.Text(isEmptyLibrary ? "WelcomeFirstTime" : "WelcomeBack");
        PageSubtitleText.Text = LocalizationService.Text(isEmptyLibrary ? "YourLibraryEmpty" : "YourLibrary");
        var headerVisibility = isEmptyLibrary ? Visibility.Collapsed : Visibility.Visible;
        PageTitleText.Visibility = headerVisibility;
        PageSubtitleText.Visibility = headerVisibility;
    }

    private void ContinueDetails_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        if (sender is Button { Tag: HomeActivityCard card })
        {
            if (card.MovieId is int movieId)
            {
                var movie = _movies.FirstOrDefault(movie => movie.Id == movieId)
                    ?? new MovieRecord(movieId, card.Title, 0, string.Empty, 0, [], string.Empty);
                MovieSelected?.Invoke(this, movie);
            }
            else if (card.ShowId is int showId)
            {
                var show = _shows.FirstOrDefault(show => show.Id == showId)
                    ?? new TVShowRecord(showId, card.Title, 0, [], string.Empty, []);
                ShowSelected?.Invoke(this, show);
            }
        }
    }

    private PlaybackMediaTarget? BuildPlaybackTarget(HomeActivityCard card)
    {
        if (string.IsNullOrWhiteSpace(card.Path))
        {
            return null;
        }

        if (card.MovieId is int movieId)
        {
            var mediaFileId = 0;
            try
            {
                var files = AppServices.MediaFilesForMovie(movieId);
                // Only the file actually being played may carry resume/watched progress;
                // falling back to the first file would record progress against the wrong edition.
                var matched = files.FirstOrDefault(f => string.Equals(f.CurrentPath, card.Path, StringComparison.OrdinalIgnoreCase));
                mediaFileId = matched?.Id ?? 0;
            }
            catch
            {
                mediaFileId = 0;
            }

            var durationSeconds = card.DurationSeconds;
            if (durationSeconds is null)
            {
                var movie = _movies.FirstOrDefault(m => m.Id == movieId);
                if (!string.IsNullOrWhiteSpace(movie?.Runtime))
                {
                    var digits = new string(movie.Runtime.TakeWhile(char.IsDigit).ToArray());
                    if (int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes) && minutes > 0)
                    {
                        durationSeconds = minutes * 60.0;
                    }
                }
            }

            int? movieTmdbId;
            try { movieTmdbId = AppServices.GetMovieTmdbId(movieId); }
            catch { movieTmdbId = null; }
            return new PlaybackMediaTarget(
                MediaFileId: mediaFileId,
                FilePath: card.Path,
                TotalDurationSeconds: durationSeconds,
                IsMovie: true,
                MovieId: movieId,
                MovieTmdbId: movieTmdbId,
                MovieTitle: card.Title,
                MovieYear: card.Year is > 0 ? card.Year : null);
        }

        if (card.EpisodeId is int episodeId)
        {
            var mediaFileId = 0;
            if (card.ShowId is int showId)
            {
                try
                {
                    var filesByEpisode = AppServices.ListEpisodeMediaFilesByShow(showId);
                    if (filesByEpisode.TryGetValue(episodeId, out var files))
                    {
                        var matched = files.FirstOrDefault(f => string.Equals(f.CurrentPath, card.Path, StringComparison.OrdinalIgnoreCase));
                        mediaFileId = matched?.Id ?? 0;
                    }
                }
                catch
                {
                    mediaFileId = 0;
                }
            }

            var durationSeconds = card.DurationSeconds;
            if (durationSeconds is null && card.ShowId is int showIdForRuntime)
            {
                try
                {
                    var details = AppServices.Tv.GetShowDetails(showIdForRuntime);
                    var episode = details?.Seasons
                        .SelectMany(s => s.Episodes)
                        .FirstOrDefault(ep => ep.Id == episodeId);
                    if (episode?.RuntimeMinutes is int mins && mins > 0)
                    {
                        durationSeconds = mins * 60.0;
                    }
                }
                catch
                {
                    durationSeconds = null;
                }
            }

            int? showTmdbId = null;
            if (card.ShowId is int sid)
            {
                try { showTmdbId = AppServices.GetShowTmdbId(sid); }
                catch { showTmdbId = null; }
            }
            return new PlaybackMediaTarget(
                MediaFileId: mediaFileId,
                FilePath: card.Path,
                TotalDurationSeconds: durationSeconds,
                IsMovie: false,
                EpisodeId: episodeId,
                ShowTmdbId: showTmdbId,
                ShowTitle: card.Title,
                ShowYear: card.Year is > 0 ? card.Year : null,
                SeasonNumber: card.SeasonNumber,
                EpisodeNumber: card.EpisodeNumber,
                EpisodeTitle: card.EpisodeTitle);
        }

        return null;
    }

    private async void ContinuePlay_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: HomeActivityCard card } || !card.CanPlay)
        {
            return;
        }

        var request = _playbackRequests.Begin();
        card.SetPlaying(true);
        try
        {
            var target = BuildPlaybackTarget(card);
            if (target is not null)
            {
                var started = await AppServices.PlaybackTracking.StartPlaybackAsync(target, CancellationToken.None);
                if (!request.IsCurrent) return;
                if (started)
                {
                    _activityDirty = true;
                    return;
                }
            }

            var result = await AppServices.PlayMediaFileAsync(card.Path!, request.Token);
            if (!request.IsCurrent) return;

            if (result.ErrorCode == "PlaybackActivityNotSaved")
            {
                await ShowPlayMessageAsync(LocalizationService.Text("Failed"), LocalizationService.Text("PlaybackActivityNotSaved"));
                return;
            }

            if (result.Status == AvailabilityInspectionStatus.Present)
            {
                _activityDirty = true;
                return;
            }

            if (result.Status == AvailabilityInspectionStatus.StorageUnavailable)
            {
                await ShowPlayMessageAsync(LocalizationService.Text("StorageUnavailable"), LocalizationService.Text("DetailsOfflineHelp"));
            }
            else if (result.Status == AvailabilityInspectionStatus.Missing)
            {
                if (card.MovieId is int movieId)
                {
                    var movie = _movies.FirstOrDefault(movie => movie.Id == movieId)
                        ?? new MovieRecord(movieId, card.Title, 0, string.Empty, 0, [], string.Empty);
                    MovieSelected?.Invoke(this, movie);
                }
                else if (card.ShowId is int showId)
                {
                    var show = _shows.FirstOrDefault(show => show.Id == showId)
                        ?? new TVShowRecord(showId, card.Title, 0, [], string.Empty, []);
                    ShowSelected?.Invoke(this, show);
                }
            }
            else
            {
                await ShowPlayMessageAsync(LocalizationService.Text("Failed"), LocalizationService.Text("Failed"));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (request.IsCurrent)
                await ShowPlayMessageAsync(LocalizationService.Text("Failed"), LocalizationService.Text("Failed"));
        }
        finally
        {
            card.SetPlaying(false);
        }
    }

    private async Task ShowPlayMessageAsync(string title, string message)
    {
        if (!IsLoaded || XamlRoot is null)
        {
            return;
        }

        try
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
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[HomePage.ShowPlayMessageAsync] {ex.Message}");
        }
    }

    private void HistoryCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: WatchHistoryCardRecord card })
        {
            return;
        }

        if (card.MediaKind == WatchEventMediaKind.Movie && card.MovieId is int movieId)
        {
            var movie = _movies.FirstOrDefault(movie => movie.Id == movieId)
                ?? new MovieRecord(movieId, card.Title, card.Year ?? 0, string.Empty, 0, [], string.Empty);
            MovieSelected?.Invoke(this, movie);
        }
        else if (card.MediaKind == WatchEventMediaKind.Episode && card.ShowId is int showId)
        {
            var show = _shows.FirstOrDefault(show => show.Id == showId)
                ?? new TVShowRecord(showId, card.Title, card.Year ?? 0, [], string.Empty, []);
            ShowSelected?.Invoke(this, show);
        }
        else if (card.MediaKind == WatchEventMediaKind.Movie)
        {
            MovieSelected?.Invoke(this, new MovieRecord(0, card.Title, card.Year ?? 0, string.Empty, 0, [], string.Empty));
        }
        else if (card.MediaKind == WatchEventMediaKind.Episode)
        {
            ShowSelected?.Invoke(this, new TVShowRecord(0, card.Title, card.Year ?? 0, [], string.Empty, []));
        }
    }

    private void RecentGrid_ItemClick(object sender, ItemClickEventArgs e)
    {
        OpenListMediaItem(e.ClickedItem);
    }

    private void SeeAllButton_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) =>
        LibraryRequested?.Invoke(this, EventArgs.Empty);

    private void ContinueSeeAllButton_Click(object sender, RoutedEventArgs e) =>
        ActivityListRequested?.Invoke(this, "continue-watching");

    private void HistorySeeAllButton_Click(object sender, RoutedEventArgs e) =>
        ActivityListRequested?.Invoke(this, "recently-watched");

    private void WatchlistGrid_ItemClick(object sender, ItemClickEventArgs e)
    {
        OpenListMediaItem(e.ClickedItem);
    }

    private void OpenListMediaItem(object? clickedItem)
    {
        if (clickedItem is ListMediaItem item)
        {
            if (item.Movie is { } movie) MovieSelected?.Invoke(this, movie);
            else if (item.Show is { } show) ShowSelected?.Invoke(this, show);
        }
        else if (clickedItem is MovieRecord movie)
        {
            MovieSelected?.Invoke(this, movie);
        }
        else if (clickedItem is TVShowRecord show)
        {
            ShowSelected?.Invoke(this, show);
        }
    }

    private void WatchlistSeeAllButton_Click(object sender, RoutedEventArgs e) =>
        ActivityListRequested?.Invoke(this, "watch-later");

    private void OnboardingAddMedia_Click(object sender, RoutedEventArgs e) =>
        AppToastService.Navigate("settings:library");

    private void OnboardingSettings_Click(object sender, RoutedEventArgs e) =>
        AppToastService.Navigate("settings");

    private void CompactOpenLibraryButton_Click(object sender, RoutedEventArgs e) =>
        LibraryRequested?.Invoke(this, EventArgs.Empty);

    private void UpcomingCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: UpcomingEpisodeCardRecord card })
        {
            return;
        }

        if (card.ShowId > 0)
        {
            var show = _shows.FirstOrDefault(s => s.Id == card.ShowId)
                ?? new TVShowRecord(card.ShowId, card.ShowTitle, card.ShowYear ?? 0, [], string.Empty, []);
            ShowSelected?.Invoke(this, show);
        }
        else
        {
            var show = _shows.FirstOrDefault(s =>
                string.Equals(s.Title, card.ShowTitle, StringComparison.OrdinalIgnoreCase) &&
                (!card.ShowYear.HasValue || s.Year == card.ShowYear.Value))
                ?? new TVShowRecord(0, card.ShowTitle, card.ShowYear ?? 0, [], string.Empty, []);
            ShowSelected?.Invoke(this, show);
        }
    }

    private void RefreshQuickScanButton()
    {
        if (QuickScanInboundButton is null || QuickScanInboundText is null) return;
        var hasInboundConfig = AppServices.IsAvailable
            && AppSettingsStore.IsInboundAutoScanEnabled
            && !string.IsNullOrWhiteSpace(AppSettingsStore.InboundFolder);
        QuickScanInboundButton.Visibility = hasInboundConfig ? Visibility.Visible : Visibility.Collapsed;
        QuickScanInboundButton.IsEnabled = hasInboundConfig && !_isQuickScanningInbound;
        QuickScanInboundText.Text = LocalizationService.Text(_isQuickScanningInbound ? "QuickScanScanning" : "QuickScanInbound");
    }

    private async void QuickScanInboundButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isQuickScanningInbound || !AppServices.IsAvailable)
        {
            return;
        }

        _isQuickScanningInbound = true;
        try
        {
            RefreshQuickScanButton();
            if (InboundQuickScanInfoBar is not null)
            {
                InboundQuickScanInfoBar.IsOpen = false;
                InboundQuickScanInfoBar.Visibility = Visibility.Collapsed;
            }

            var result = await AppServices.RunQuickInboundScanAsync();
            if (!IsLoaded)
            {
                return;
            }

            if (result.ImportedCount > 0)
            {
                _lastLoadedSnapshot = null;
                Activate();
            }

            ShowInboundQuickScanSummary(result, showEmptyMessage: true);
        }
        catch (Exception error)
        {
            if (IsLoaded && InboundQuickScanInfoBar is not null)
            {
                InboundQuickScanInfoBar.Severity = InfoBarSeverity.Error;
                InboundQuickScanInfoBar.Message = MetadataErrorText.For(error);
                InboundQuickScanInfoBar.Visibility = Visibility.Visible;
                InboundQuickScanInfoBar.IsOpen = true;
            }
        }
        finally
        {
            _isQuickScanningInbound = false;
            if (IsLoaded)
            {
                RefreshQuickScanButton();
            }
        }
    }

    private void InboundQuickScanInfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        sender.Visibility = Visibility.Collapsed;
    }

    private void ShowInboundQuickScanSummary(InboundScanResult result, bool showEmptyMessage)
    {
        if (InboundQuickScanInfoBar is null) return;

        if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
        {
            InboundQuickScanInfoBar.Severity = InfoBarSeverity.Error;
            InboundQuickScanInfoBar.Message = result.ErrorMessage;
            InboundQuickScanInfoBar.Visibility = Visibility.Visible;
            InboundQuickScanInfoBar.IsOpen = true;
            return;
        }

        var parts = new List<string>(3);
        var severity = InfoBarSeverity.Informational;

        if (result.ImportedCount > 0)
        {
            severity = InfoBarSeverity.Success;
            parts.Add(result.NeedsReviewCount > 0
                ? LocalizationService.Format("AutoImportPartialSummaryFormat", result.ImportedCount, result.NeedsReviewCount)
                : LocalizationService.Format("AutoImportSummaryFormat", result.ImportedCount));
        }
        else if (result.NeedsReviewCount > 0)
        {
            parts.Add(LocalizationService.Format("QuickScanNeedsReviewFormat", result.NeedsReviewCount));
        }

        if (result.LockedSkippedCount > 0)
        {
            parts.Add(LocalizationService.Format("AutoScanLockedSkippedFormat", result.LockedSkippedCount));
        }

        if (parts.Count == 0)
        {
            if (!showEmptyMessage)
            {
                return;
            }

            parts.Add(LocalizationService.Text("QuickScanNothingNew"));
        }

        InboundQuickScanInfoBar.Severity = severity;
        InboundQuickScanInfoBar.Message = string.Join(" · ", parts);
        InboundQuickScanInfoBar.Visibility = Visibility.Visible;
        InboundQuickScanInfoBar.IsOpen = true;
    }
}
