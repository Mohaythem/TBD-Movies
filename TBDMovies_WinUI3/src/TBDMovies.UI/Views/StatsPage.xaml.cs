using System.Diagnostics;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TBDMovies.Application.Dto;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Services;
using TBDMovies.UI.Services;

namespace TBDMovies.UI.Views;

public sealed record StatBarDisplayItem(
    string Label,
    string CountText,
    double Percent,
    LibraryNavigationFilter? NavigationFilter = null,
    string ToolTip = "",
    string ChevronGlyph = "\uE76C");

public sealed record StorageBucketRow(
    string Label,
    string ValueText,
    double Percent,
    FlowDirection LabelFlowDirection = FlowDirection.LeftToRight);

public sealed record StatsScopeOption(string Label, StatsTimeScope Scope);

public sealed record StorageLargestItemRow(
    string Kind,
    int ItemId,
    string Title,
    string MetaText,
    string SizeText,
    string OpenDetailsLabel);

public sealed partial class StatsPage : Page, ILocalizableView, IActivatableView
{
    private LibraryStatistics _stats = LibraryStatistics.Empty;
    private StorageAnalysisSummary _storageSummary = StorageAnalysisSummary.Empty;
    private IReadOnlyList<WatchHistoryItem> _watchEvents = Array.Empty<WatchHistoryItem>();
    private IReadOnlyList<MovieListItem> _movies = Array.Empty<MovieListItem>();
    private IReadOnlyDictionary<int, int> _episodeRuntimeMinutes = new Dictionary<int, int>();
    private StatsTimeScope _selectedScope = StatsTimeScope.AllTime;
    private ScopedStatsSummary _scopedSummary = ScopedStatsSummary.Empty(StatsTimeScope.AllTime);
    private bool _syncingScopeCombo;
    private LibrarySnapshotToken? _lastLoadedSnapshot;
    private string _currentVisualState = string.Empty;

    public event EventHandler? CheckLibraryRequested;
    public event EventHandler<int>? MovieReviewRequested;
    public event EventHandler<int>? ShowReviewRequested;
    public event EventHandler<LibraryNavigationFilter>? LibraryFilterRequested;

    public StatsPage()
    {
        InitializeComponent();
        ApplyLocalization();
    }

    public void Activate()
    {
        var currentSnapshot = AppServices.LibrarySnapshot;
        if (_lastLoadedSnapshot.HasValue && _lastLoadedSnapshot.Value == currentSnapshot)
        {
            return;
        }

        _stats = AppServices.GetLibraryStatistics();
        _storageSummary = AppServices.GetStorageAnalysisSummary();
        LoadScopedInputs();
        _scopedSummary = StatsTimeScopeService.Compute(_watchEvents, _movies, _selectedScope, episodeRuntimeMinutes: _episodeRuntimeMinutes);
        if (_selectedScope.Kind == StatsTimeScopeKind.Year &&
            (!_selectedScope.SelectedYear.HasValue || !_scopedSummary.AvailableYears.Contains(_selectedScope.SelectedYear.Value)))
        {
            _selectedScope = StatsTimeScope.AllTime;
            _scopedSummary = StatsTimeScopeService.Compute(_watchEvents, _movies, _selectedScope, episodeRuntimeMinutes: _episodeRuntimeMinutes);
        }
        PopulateScopeSelector();
        _lastLoadedSnapshot = currentSnapshot;
        RenderStats();
        TBDMovies.UI.Helpers.MotionHelper.AnimateStaggeredEntrance(
            StreaksGrid,
            GenresMonthlyGrid,
            DecadesRatingsGrid,
            RewatchesCollectionsGrid);
    }

    private void LoadScopedInputs()
    {
        if (!AppServices.IsAvailable)
        {
            _watchEvents = Array.Empty<WatchHistoryItem>();
            _movies = Array.Empty<MovieListItem>();
            _episodeRuntimeMinutes = new Dictionary<int, int>();
            return;
        }

        try
        {
            _watchEvents = AppServices.WatchHistory.ListRecentWatchHistory(limit: 50000);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[StatsPage.LoadScopedInputs] WatchHistory: {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            _watchEvents = Array.Empty<WatchHistoryItem>();
        }

        try
        {
            _movies = AppServices.Library.ListMoviesIncludingCloud();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[StatsPage.LoadScopedInputs] Movies: {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            _movies = Array.Empty<MovieListItem>();
        }

        _episodeRuntimeMinutes = LoadEpisodeRuntimeMinutes();
    }

    /// <summary>
    /// Episode runtimes (episode id -> minutes) from one bulk query, so
    /// scoped EstimatedWatchMinutes counts episodes instead of silently
    /// adding 0 for every TV watch.
    /// </summary>
    private IReadOnlyDictionary<int, int> LoadEpisodeRuntimeMinutes()
    {
        try
        {
            return AppServices.WatchHistory.GetEpisodeRuntimeMinutes();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[StatsPage.LoadEpisodeRuntimeMinutes] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            return new Dictionary<int, int>();
        }
    }

    private void PopulateScopeSelector()
    {
        if (ScopeSelectorCombo is null) return;
        _syncingScopeCombo = true;
        try
        {
            var items = new List<StatsScopeOption>
            {
                new(LocalizationService.Text("StatsScopeAllTime"), StatsTimeScope.AllTime),
                new(LocalizationService.Text("StatsScopeLast30Days"), StatsTimeScope.Last30Days)
            };

            foreach (var year in _scopedSummary.AvailableYears)
            {
                items.Add(new StatsScopeOption(
                    LocalizationService.Digits(year.ToString(CultureInfo.InvariantCulture)),
                    StatsTimeScope.Year(year)));
            }

            ScopeSelectorCombo.ItemsSource = items.ToArray();
            var idx = items.FindIndex(i => i.Scope == _selectedScope);
            ScopeSelectorCombo.SelectedIndex = idx >= 0 ? idx : 0;
        }
        finally
        {
            _syncingScopeCombo = false;
        }
    }

    public void ApplyLocalization()
    {
        FlowDirection = LocalizationService.FlowDirection;
        PageTitleText.Text = LocalizationService.Text("StatsTitle");
        PageSubtitleText.Text = LocalizationService.Text("StatsSubtitle");
        WatchDiaryButtonText.Text = LocalizationService.Text("StatsWatchDiaryAction");
        AutomationProperties.SetName(ScopeSelectorCombo, LocalizationService.Text("StatsScopeSelectorLabel"));
        WatchTimeLabelText.Text = LocalizationService.Text("StatsTotalWatchTime");
        MoviesWatchedLabelText.Text = LocalizationService.Text("StatsMoviesWatched");
        EpisodesWatchedLabelText.Text = LocalizationService.Text("StatsEpisodesWatched");
        AvgRatingLabelText.Text = LocalizationService.Text("StatsAverageRating");
        CurrentStreakLabelText.Text = LocalizationService.Text("StatsCurrentStreak");
        LongestStreakLabelText.Text = LocalizationService.Text("StatsLongestStreak");
        CurrentStreakSubText.Text = LocalizationService.Text("StatsNoStreakYet");
        LongestStreakSubText.Text = LocalizationService.Text("StatsNoStreakYet");
        TopGenresTitleText.Text = LocalizationService.Text("StatsTopGenres");
        NoGenresText.Text = LocalizationService.Text("StatsNoGenresYet");
        MonthlyActivityTitleText.Text = LocalizationService.Text("StatsMonthlyActivity");
        NoMonthlyActivityTitleText.Text = LocalizationService.Text("NothingWatched");
        NoMonthlyActivityHelpText.Text = LocalizationService.Text("NothingWatchedHelp");
        DecadeBreakdownTitleText.Text = LocalizationService.Text("StatsDecadeBreakdown");
        NoDecadesText.Text = LocalizationService.Text("StatsNoDecadesYet");
        RatingDistributionTitleText.Text = LocalizationService.Text("StatsRatingDistribution");
        NoRatingDistText.Text = LocalizationService.Text("StatsNoRatingsYet");
        RewatchesTitleText.Text = LocalizationService.Text("StatsRewatchesTitle");
        TotalWatchesLabelText.Text = LocalizationService.Text("StatsTotalWatchesLabel");
        RewatchesLabelText.Text = LocalizationService.Text("StatsRewatchesLabel");
        CollectionsProgressTitleText.Text = LocalizationService.Text("StatsCollectionsProgressTitle");
        NoCollectionsProgressText.Text = LocalizationService.Text("StatsNoCollectionsProgressYet");
        LibraryOverviewTitleText.Text = LocalizationService.Text("StatsLibraryOverview");
        LocalMoviesLabelText.Text = LocalizationService.Text("StatsLocalMoviesLabel");
        LocalShowsLabelText.Text = LocalizationService.Text("StatsLocalShowsLabel");
        FavoritesLabelText.Text = LocalizationService.Text("StatsFavoritesLabel");
        WatchlistLabelText.Text = LocalizationService.Text("StatsWatchlistLabel");
        StorageSummaryTitleText.Text = LocalizationService.Text("StatsStorageTitle");
        AnalyzeStorageButton.Content = LocalizationService.Text("StatsStorageAnalyzeAction");
        StorageTotalLabelText.Text = LocalizationService.Text("StatsStorageTotalLabel");
        StorageMoviesLabelText.Text = LocalizationService.Text("StatsStorageMoviesLabel");
        StorageTvLabelText.Text = LocalizationService.Text("StatsStorageTvLabel");
        StorageReclaimableLabelText.Text = LocalizationService.Text("StatsStorageReclaimableLabel");
        StorageEmptyText.Text = LocalizationService.Text("StorageNoFilesYet");
        StorageResolutionHeadingText.Text = LocalizationService.Text("StorageByResolution");
        StorageDriveHeadingText.Text = LocalizationService.Text("StorageByDrive");
        StorageLargestHeadingText.Text = LocalizationService.Text("StorageLargestTitles");

        var chevronGlyph = GetChevronGlyph();
        WatchTimeChevronIcon.Glyph = chevronGlyph;
        MoviesWatchedChevronIcon.Glyph = chevronGlyph;
        EpisodesWatchedChevronIcon.Glyph = chevronGlyph;
        AvgRatingChevronIcon.Glyph = chevronGlyph;
        OverviewMoviesChevronIcon.Glyph = chevronGlyph;
        OverviewShowsChevronIcon.Glyph = chevronGlyph;
        OverviewFavoritesChevronIcon.Glyph = chevronGlyph;
        OverviewWatchlistChevronIcon.Glyph = chevronGlyph;

        ApplyInteractiveCue(KpiWatchTimeCard, LocalizationService.Text("StatsFilterWatchedTooltip"));
        ApplyInteractiveCue(KpiMoviesCard, LocalizationService.Text("StatsFilterWatchedMoviesTooltip"));
        ApplyInteractiveCue(KpiEpisodesCard, LocalizationService.Text("StatsFilterTvShowsTooltip"));
        ApplyInteractiveCue(KpiRatingCard, LocalizationService.Text("StatsFilterRatedTooltip"));
        ApplyInteractiveCue(OverviewMoviesPanel, LocalizationService.Text("StatsFilterLocalMoviesTooltip"));
        ApplyInteractiveCue(OverviewShowsPanel, LocalizationService.Text("StatsFilterLocalShowsTooltip"));
        ApplyInteractiveCue(OverviewFavoritesPanel, LocalizationService.Text("StatsFilterFavoritesTooltip"));
        ApplyInteractiveCue(OverviewWatchlistPanel, LocalizationService.Text("StatsFilterWatchlistTooltip"));
        ApplyInteractiveCue(ScrollToTopButton, LocalizationService.Text("BackToTop"));

        PopulateScopeSelector();
        RenderStats();
    }

    private static string GetChevronGlyph() =>
        LocalizationService.FlowDirection == FlowDirection.RightToLeft ? "\uE76B" : "\uE76C";

    private static void ApplyInteractiveCue(DependencyObject target, string label)
    {
        ToolTipService.SetToolTip(target, label);
        AutomationProperties.SetName(target, label);
    }

    private void RenderStats()
    {
        var isAllTime = _selectedScope.Kind == StatsTimeScopeKind.AllTime;
        var watchMinutes = isAllTime ? _stats.TotalWatchMinutes : _scopedSummary.EstimatedWatchMinutes;
        var totalHours = watchMinutes / 60;
        var days = totalHours / 24;
        var remHours = totalHours % 24;

        WatchTimeValueText.Text = days > 0
            ? LocalizationService.Digits(LocalizationService.Format("StatsWatchDaysHoursFormat", days, remHours))
            : LocalizationService.Digits(LocalizationService.Format("StatsWatchHoursFormat", totalHours));
        WatchTimeSubText.Text = LocalizationService.Digits(LocalizationService.Format("StatsWatchHoursFormat", totalHours));
        WatchTimeSubText.Opacity = days == 0 ? 0 : 1;

        if (isAllTime)
        {
            MoviesWatchedValueText.Text = LocalizationService.Number(_stats.WatchedMovies);
            MoviesTotalSubText.Text = LocalizationService.Digits(LocalizationService.Format("StatsOfTotalFormat", _stats.TotalMovies));

            EpisodesWatchedValueText.Text = LocalizationService.Number(_stats.WatchedEpisodes);
            EpisodesTotalSubText.Text = LocalizationService.Digits(LocalizationService.Format("StatsOfTotalFormat", _stats.TotalEpisodes));
        }
        else
        {
            MoviesWatchedValueText.Text = LocalizationService.Number(_scopedSummary.UniqueMoviesWatched);
            MoviesTotalSubText.Text = LocalizationService.Digits(LocalizationService.Format("StatsScopeWatchesFormat", _scopedSummary.MovieWatchEvents));

            EpisodesWatchedValueText.Text = LocalizationService.Number(_scopedSummary.UniqueEpisodesWatched);
            EpisodesTotalSubText.Text = LocalizationService.Digits(LocalizationService.Format("StatsScopeWatchesFormat", _scopedSummary.EpisodeWatchEvents));
        }

        if (_stats.TotalRatings > 0)
        {
            AvgRatingValueText.Text = LocalizationService.Digits(
                LocalizationService.Format("PersonalRatingFormat", (_stats.AverageRating / 2.0).ToString("0.0", CultureInfo.InvariantCulture)));
            AvgRatingSubText.Text = LocalizationService.Digits(LocalizationService.Format("StatsRatingsCountFormat", _stats.TotalRatings));
        }
        else
        {
            AvgRatingValueText.Text = "—";
            AvgRatingSubText.Text = LocalizationService.Text("StatsNoRatingsYet");
        }

        CurrentStreakValueText.Text = LocalizationService.Digits(
            LocalizationService.Format("StatsStreakDaysFormat", _stats.CurrentWatchStreakDays));
        CurrentStreakSubText.Visibility = _stats.CurrentWatchStreakDays == 0 ? Visibility.Visible : Visibility.Collapsed;

        LongestStreakValueText.Text = LocalizationService.Digits(
            LocalizationService.Format("StatsStreakDaysFormat", _stats.LongestWatchStreakDays));
        LongestStreakSubText.Visibility = _stats.LongestWatchStreakDays == 0 ? Visibility.Visible : Visibility.Collapsed;

        var chevronGlyph = GetChevronGlyph();

        var topGenres = isAllTime ? _stats.TopGenres : _scopedSummary.TopGenres;
        if (topGenres.Count > 0)
        {
            NoGenresEmptyState.Visibility = Visibility.Collapsed;
            TopGenresList.Visibility = Visibility.Visible;
            TopGenresList.ItemsSource = topGenres
                .Select(g =>
                {
                    var label = LocalizationService.Genre(g.Genre);
                    return new StatBarDisplayItem(
                        label,
                        LocalizationService.Number(g.Count),
                        g.PercentOfMax,
                        NavigationFilter: LibraryNavigationFilter.ForGenre(g.Genre),
                        ToolTip: LocalizationService.Format("StatsFilterGenreTooltipFormat", label),
                        ChevronGlyph: chevronGlyph);
                })
                .ToArray();
        }
        else
        {
            NoGenresEmptyState.Visibility = Visibility.Visible;
            TopGenresList.Visibility = Visibility.Collapsed;
            TopGenresList.ItemsSource = Array.Empty<StatBarDisplayItem>();
        }

        MonthlyActivitySubText.Text = _selectedScope.Kind switch
        {
            StatsTimeScopeKind.Year when _selectedScope.SelectedYear.HasValue =>
                LocalizationService.Digits(_selectedScope.SelectedYear.Value.ToString(CultureInfo.InvariantCulture)),
            StatsTimeScopeKind.Last30Days => LocalizationService.Text("StatsScopeLast30Days"),
            _ => LocalizationService.Text("StatsLastTwelveMonths")
        };

        // E-M1: the all-time fallback is only honest under the AllTime
        // scope. For Last30Days/Year an empty scoped series means "nothing
        // watched in scope" — falling back showed all-time bars under a
        // scoped subtitle (mislabeled data).
        var monthlyActivity = _scopedSummary.MonthlyActivity.Count > 0
            ? _scopedSummary.MonthlyActivity
            : isAllTime
                ? _stats.MonthlyActivity
                : Array.Empty<MonthlyWatchStatItem>();
        if (monthlyActivity.Count > 0 && monthlyActivity.Any(m => m.Count > 0))
        {
            NoMonthlyActivityEmptyState.Visibility = Visibility.Collapsed;
            MonthlyActivityList.Visibility = Visibility.Visible;
            MonthlyActivityList.ItemsSource = monthlyActivity
                .Select(m =>
                {
                    var dt = new DateTime(m.Year, m.Month, 1);
                    var label = LocalizationService.Digits(dt.ToString("MMM yyyy", LocalizationService.Culture));
                    return new StatBarDisplayItem(label, LocalizationService.Number(m.Count), m.PercentOfMax);
                })
                .ToArray();
        }
        else
        {
            NoMonthlyActivityEmptyState.Visibility = Visibility.Visible;
            MonthlyActivityList.Visibility = Visibility.Collapsed;
            MonthlyActivityList.ItemsSource = Array.Empty<StatBarDisplayItem>();
        }

        var decadeBreakdown = isAllTime ? _stats.DecadeBreakdown : _scopedSummary.DecadeBreakdown;
        if (decadeBreakdown.Count > 0)
        {
            NoDecadesEmptyState.Visibility = Visibility.Collapsed;
            DecadeBreakdownList.Visibility = Visibility.Visible;
            DecadeBreakdownList.ItemsSource = decadeBreakdown
                .Select(d =>
                {
                    var label = LocalizationService.Digits(LocalizationService.Format("StatsDecadeFormat", d.Decade));
                    return new StatBarDisplayItem(
                        label,
                        LocalizationService.Number(d.Count),
                        d.PercentOfMax,
                        NavigationFilter: LibraryNavigationFilter.ForDecade(d.Decade),
                        ToolTip: LocalizationService.Format("StatsFilterDecadeTooltipFormat", label),
                        ChevronGlyph: chevronGlyph);
                })
                .ToArray();
        }
        else
        {
            NoDecadesEmptyState.Visibility = Visibility.Visible;
            DecadeBreakdownList.Visibility = Visibility.Collapsed;
            DecadeBreakdownList.ItemsSource = Array.Empty<StatBarDisplayItem>();
        }

        if (_stats.RatingDistribution.Count > 0 && _stats.RatingDistribution.Any(r => r.Count > 0))
        {
            NoRatingDistEmptyState.Visibility = Visibility.Collapsed;
            RatingDistributionList.Visibility = Visibility.Visible;
            RatingDistributionList.ItemsSource = _stats.RatingDistribution
                .OrderByDescending(r => r.Rating)
                .Select(r =>
                {
                    var label = LocalizationService.Digits(
                        LocalizationService.Format("PersonalRatingFormat", RatingFlyoutHelper.FormatFiveScaleValue(r.Rating)));
                    return new StatBarDisplayItem(
                        label,
                        LocalizationService.Number(r.Count),
                        r.PercentOfMax,
                        NavigationFilter: LibraryNavigationFilter.ForPersonalRating(r.Rating),
                        ToolTip: LocalizationService.Format("StatsFilterRatingTooltipFormat", label),
                        ChevronGlyph: chevronGlyph);
                })
                .ToArray();
        }
        else
        {
            NoRatingDistEmptyState.Visibility = Visibility.Visible;
            RatingDistributionList.Visibility = Visibility.Collapsed;
            RatingDistributionList.ItemsSource = Array.Empty<StatBarDisplayItem>();
        }

        TotalWatchesValueText.Text = LocalizationService.Number(_scopedSummary.TotalWatches);
        RewatchesValueText.Text = LocalizationService.Number(_scopedSummary.RewatchCount);
        var firstTimeWatches = Math.Max(0, _scopedSummary.TotalWatches - _scopedSummary.RewatchCount);
        RewatchesSubText.Text = _scopedSummary.TotalWatches > 0
            ? LocalizationService.Digits(LocalizationService.Format("StatsRewatchesSummaryFormat", firstTimeWatches, _scopedSummary.RewatchCount))
            : LocalizationService.Text("StatsNoRewatchesYet");

        if (_scopedSummary.CollectionsProgress.Count > 0)
        {
            NoCollectionsProgressEmptyState.Visibility = Visibility.Collapsed;
            CollectionsProgressList.Visibility = Visibility.Visible;
            CollectionsProgressList.ItemsSource = _scopedSummary.CollectionsProgress
                .Take(8)
                .Select(c => new StatBarDisplayItem(
                    c.CollectionName,
                    LocalizationService.Digits(LocalizationService.Format("StatsCollectionProgressFormat", c.WatchedCount, c.TotalCount)),
                    c.PercentComplete,
                    NavigationFilter: LibraryNavigationFilter.ForCollection(c.CollectionName),
                    ToolTip: LocalizationService.Format("StatsFilterCollectionTooltipFormat", c.CollectionName),
                    ChevronGlyph: chevronGlyph))
                .ToArray();
        }
        else
        {
            NoCollectionsProgressEmptyState.Visibility = Visibility.Visible;
            CollectionsProgressList.Visibility = Visibility.Collapsed;
            CollectionsProgressList.ItemsSource = Array.Empty<StatBarDisplayItem>();
        }

        LocalMoviesValueText.Text = LocalizationService.Number(_stats.LocalMovies);
        LocalShowsValueText.Text = LocalizationService.Number(_stats.LocalShows);
        FavoritesValueText.Text = LocalizationService.Number(_stats.TotalFavorites);
        WatchlistValueText.Text = LocalizationService.Number(_stats.TotalWatchlist);

        StorageTotalValueText.Text = LocalizationService.Digits(StorageAnalysisService.FormatBytes(_storageSummary.TotalBytes));
        StorageTotalSubText.Text = LocalizationService.Digits(LocalizationService.Format("StatsStorageFilesCountFormat", _storageSummary.TotalFileCount));

        StorageMoviesValueText.Text = LocalizationService.Digits(StorageAnalysisService.FormatBytes(_storageSummary.MoviesBytes));
        StorageMoviesSubText.Text = LocalizationService.Digits(LocalizationService.Format("StatsStorageFilesCountFormat", _storageSummary.MovieFileCount));

        StorageTvValueText.Text = LocalizationService.Digits(StorageAnalysisService.FormatBytes(_storageSummary.TvBytes));
        StorageTvSubText.Text = LocalizationService.Digits(LocalizationService.Format("StatsStorageFilesCountFormat", _storageSummary.TvFileCount));

        StorageReclaimableValueText.Text = LocalizationService.Digits(StorageAnalysisService.FormatBytes(_storageSummary.ReclaimableDuplicateBytes));
        StorageReclaimableSubText.Text = _storageSummary.DuplicateGroupCount > 0
            ? LocalizationService.Digits(LocalizationService.Format("StatsStorageDuplicatesCountFormat", _storageSummary.DuplicateGroupCount))
            : LocalizationService.Text("StatsStorageNoDuplicates");

        RenderStorageAnalysisDetails();

        if (TopGenresList.Visibility == Visibility.Visible) TBDMovies.UI.Helpers.MotionHelper.AnimateBarFill(TopGenresList);
        if (MonthlyActivityList.Visibility == Visibility.Visible) TBDMovies.UI.Helpers.MotionHelper.AnimateBarFill(MonthlyActivityList);
        if (DecadeBreakdownList.Visibility == Visibility.Visible) TBDMovies.UI.Helpers.MotionHelper.AnimateBarFill(DecadeBreakdownList);
        if (RatingDistributionList.Visibility == Visibility.Visible) TBDMovies.UI.Helpers.MotionHelper.AnimateBarFill(RatingDistributionList);
        if (CollectionsProgressList.Visibility == Visibility.Visible) TBDMovies.UI.Helpers.MotionHelper.AnimateBarFill(CollectionsProgressList);
    }

    private void RenderStorageAnalysisDetails()
    {
        var summary = _storageSummary;
        if (summary.TotalFileCount == 0)
        {
            StorageEmptyText.Visibility = Visibility.Visible;
            StorageBreakdownGrid.Visibility = Visibility.Collapsed;
            StorageLargestSection.Visibility = Visibility.Collapsed;
            StorageResolutionRepeater.ItemsSource = Array.Empty<StorageBucketRow>();
            StorageDriveRepeater.ItemsSource = Array.Empty<StorageBucketRow>();
            StorageLargestRepeater.ItemsSource = Array.Empty<StorageLargestItemRow>();
            return;
        }

        StorageEmptyText.Visibility = Visibility.Collapsed;
        StorageBreakdownGrid.Visibility = Visibility.Visible;

        var otherLabel = LocalizationService.Text("StorageResolutionOther");
        var resolutionRows = summary.ResolutionBreakdown
            .Select(bucket => new StorageBucketRow(
                string.Equals(bucket.Key, "Other", StringComparison.OrdinalIgnoreCase)
                    ? otherLabel
                    : LocalizationService.Digits(bucket.Label),
                FormatBucketValue(bucket),
                bucket.Percent,
                LocalizationService.FlowDirection))
            .ToArray();
        StorageResolutionRepeater.ItemsSource = resolutionRows;

        var driveRows = summary.DriveBreakdown
            .Select(bucket =>
            {
                var isOther = string.Equals(bucket.Key, "Other", StringComparison.OrdinalIgnoreCase);
                return new StorageBucketRow(
                    isOther ? otherLabel : bucket.Label,
                    FormatBucketValue(bucket),
                    bucket.Percent,
                    isOther ? LocalizationService.FlowDirection : FlowDirection.LeftToRight);
            })
            .ToArray();
        StorageDriveRepeater.ItemsSource = driveRows;

        var movieKindLabel = LocalizationService.Text("StorageKindMovie");
        var showKindLabel = LocalizationService.Text("StorageKindShow");
        var openDetailsLabel = LocalizationService.Text("OpenDetails");
        var largestRows = summary.LargestItems
            .Select(item =>
            {
                var kindLabel = string.Equals(item.Kind, "Show", StringComparison.OrdinalIgnoreCase)
                    ? showKindLabel
                    : movieKindLabel;
                var metaText = LocalizationService.Digits(item.FileCount == 1
                    ? LocalizationService.Format("StorageLargestItemSingleMetaFormat", kindLabel)
                    : LocalizationService.Format("StorageLargestItemMetaFormat", kindLabel, item.FileCount));

                return new StorageLargestItemRow(
                    item.Kind,
                    item.ItemId,
                    item.Title,
                    metaText,
                    LocalizationService.Digits(StorageAnalysisService.FormatBytes(item.TotalBytes)),
                    openDetailsLabel);
            })
            .ToArray();

        StorageLargestRepeater.ItemsSource = largestRows;
        StorageLargestSection.Visibility = largestRows.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string FormatBucketValue(StorageBreakdownBucket bucket)
    {
        var size = StorageAnalysisService.FormatBytes(bucket.TotalBytes);
        return LocalizationService.Digits(bucket.FileCount == 1
            ? LocalizationService.Format("StorageBucketValueSingleFormat", size)
            : LocalizationService.Format("StorageBucketValueFormat", size, bucket.FileCount));
    }

    private void StatsRootGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = e.NewSize.Width;
        if (width <= 0)
        {
            return;
        }

        string targetState;
        if (string.IsNullOrEmpty(_currentVisualState))
        {
            targetState = width < 800 ? "CompactState" : "WideState";
        }
        else if (width < 780)
        {
            targetState = "CompactState";
        }
        else if (width > 820)
        {
            targetState = "WideState";
        }
        else
        {
            return;
        }

        if (string.Equals(_currentVisualState, targetState, StringComparison.Ordinal))
        {
            return;
        }

        _currentVisualState = targetState;
        VisualStateManager.GoToState(this, targetState, useTransitions: false);
    }

    private void ScopeSelectorCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingScopeCombo) return;
        if (ScopeSelectorCombo?.SelectedItem is StatsScopeOption { Scope: var scope } && scope != _selectedScope)
        {
            _selectedScope = scope;
            _scopedSummary = StatsTimeScopeService.Compute(_watchEvents, _movies, _selectedScope, episodeRuntimeMinutes: _episodeRuntimeMinutes);
            RenderStats();
        }
    }

    private async void WatchDiaryButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null) return;
        try
        {
            await WatchDiaryDialog.ShowAsync(
                XamlRoot,
                movieId => MovieReviewRequested?.Invoke(this, movieId),
                showId => ShowReviewRequested?.Invoke(this, showId));
            _lastLoadedSnapshot = null;
            Activate();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[StatsPage.WatchDiaryButton_Click] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
        }
    }

    private void AnalyzeStorageButton_Click(object sender, RoutedEventArgs e)
    {
        CheckLibraryRequested?.Invoke(this, EventArgs.Empty);
    }

    private void KpiWatchTimeCard_Click(object sender, RoutedEventArgs e) =>
        LibraryFilterRequested?.Invoke(this, LibraryNavigationFilter.ForWatchedAll());

    private void KpiMoviesCard_Click(object sender, RoutedEventArgs e) =>
        LibraryFilterRequested?.Invoke(this, LibraryNavigationFilter.ForWatchedMovies());

    private void KpiEpisodesCard_Click(object sender, RoutedEventArgs e) =>
        LibraryFilterRequested?.Invoke(this, LibraryNavigationFilter.ForTvShows());

    private void KpiRatingCard_Click(object sender, RoutedEventArgs e) =>
        LibraryFilterRequested?.Invoke(this, LibraryNavigationFilter.ForRatedAll());

    private void OverviewLocalMoviesCard_Click(object sender, RoutedEventArgs e) =>
        LibraryFilterRequested?.Invoke(this, LibraryNavigationFilter.ForLocalMovies());

    private void OverviewLocalShowsCard_Click(object sender, RoutedEventArgs e) =>
        LibraryFilterRequested?.Invoke(this, LibraryNavigationFilter.ForLocalTvShows());

    private void OverviewFavoritesCard_Click(object sender, RoutedEventArgs e) =>
        LibraryFilterRequested?.Invoke(this, LibraryNavigationFilter.ForFavorites());

    private void OverviewWatchlistCard_Click(object sender, RoutedEventArgs e) =>
        LibraryFilterRequested?.Invoke(this, LibraryNavigationFilter.ForWatchlist());

    private void StatBarRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: StatBarDisplayItem { NavigationFilter: { } filter } })
        {
            LibraryFilterRequested?.Invoke(this, filter);
        }
    }

    private void RootScroll_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        if (ScrollToTopButton is null || RootScroll is null)
        {
            return;
        }

        var target = RootScroll.VerticalOffset > 320.0
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (ScrollToTopButton.Visibility != target)
        {
            ScrollToTopButton.Visibility = target;
        }
    }

    private void ScrollToTopButton_Click(object sender, RoutedEventArgs e)
    {
        RootScroll?.ChangeView(null, 0.0, null, disableAnimation: false);
    }

    private void StorageLargestOpenDetails_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: StorageLargestItemRow row })
        {
            return;
        }

        if (string.Equals(row.Kind, "Show", StringComparison.OrdinalIgnoreCase))
        {
            ShowReviewRequested?.Invoke(this, row.ItemId);
        }
        else
        {
            MovieReviewRequested?.Invoke(this, row.ItemId);
        }
    }
}
