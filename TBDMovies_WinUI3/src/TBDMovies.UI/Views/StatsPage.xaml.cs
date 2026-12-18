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
        _lastLoadedSnapshot = currentSnapshot;
        RenderStats();
    }

    public void ApplyLocalization()
    {
        FlowDirection = LocalizationService.FlowDirection;
        PageTitleText.Text = LocalizationService.Text("StatsTitle");
        PageSubtitleText.Text = LocalizationService.Text("StatsSubtitle");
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
        MonthlyActivitySubText.Text = LocalizationService.Text("StatsLastSixMonths");
        NoMonthlyActivityTitleText.Text = LocalizationService.Text("NothingWatched");
        NoMonthlyActivityHelpText.Text = LocalizationService.Text("NothingWatchedHelp");
        DecadeBreakdownTitleText.Text = LocalizationService.Text("StatsDecadeBreakdown");
        NoDecadesText.Text = LocalizationService.Text("StatsNoDecadesYet");
        RatingDistributionTitleText.Text = LocalizationService.Text("StatsRatingDistribution");
        NoRatingDistText.Text = LocalizationService.Text("StatsNoRatingsYet");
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

        ApplyInteractiveCue(KpiWatchTimeCard, LocalizationService.Text("StatsFilterWatchedTooltip"));
        ApplyInteractiveCue(KpiMoviesCard, LocalizationService.Text("StatsFilterWatchedMoviesTooltip"));
        ApplyInteractiveCue(KpiEpisodesCard, LocalizationService.Text("StatsFilterTvShowsTooltip"));
        ApplyInteractiveCue(KpiRatingCard, LocalizationService.Text("StatsFilterRatedTooltip"));
        ApplyInteractiveCue(OverviewMoviesPanel, LocalizationService.Text("StatsFilterLocalMoviesTooltip"));
        ApplyInteractiveCue(OverviewShowsPanel, LocalizationService.Text("StatsFilterLocalShowsTooltip"));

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
        var totalHours = _stats.TotalWatchMinutes / 60;
        var days = totalHours / 24;
        var remHours = totalHours % 24;

        WatchTimeValueText.Text = days > 0
            ? LocalizationService.Digits(LocalizationService.Format("StatsWatchDaysHoursFormat", days, remHours))
            : LocalizationService.Digits(LocalizationService.Format("StatsWatchHoursFormat", totalHours));
        WatchTimeSubText.Text = LocalizationService.Digits(LocalizationService.Format("StatsWatchHoursFormat", totalHours));
        WatchTimeSubText.Opacity = days == 0 ? 0 : 1;

        MoviesWatchedValueText.Text = LocalizationService.Number(_stats.WatchedMovies);
        MoviesTotalSubText.Text = LocalizationService.Digits(LocalizationService.Format("StatsOfTotalFormat", _stats.TotalMovies));

        EpisodesWatchedValueText.Text = LocalizationService.Number(_stats.WatchedEpisodes);
        EpisodesTotalSubText.Text = LocalizationService.Digits(LocalizationService.Format("StatsOfTotalFormat", _stats.TotalEpisodes));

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

        if (_stats.TopGenres.Count > 0)
        {
            NoGenresEmptyState.Visibility = Visibility.Collapsed;
            TopGenresList.Visibility = Visibility.Visible;
            TopGenresList.ItemsSource = _stats.TopGenres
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

        if (_stats.MonthlyActivity.Count > 0 && _stats.MonthlyActivity.Any(m => m.Count > 0))
        {
            NoMonthlyActivityEmptyState.Visibility = Visibility.Collapsed;
            MonthlyActivityList.Visibility = Visibility.Visible;
            MonthlyActivityList.ItemsSource = _stats.MonthlyActivity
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

        if (_stats.DecadeBreakdown.Count > 0)
        {
            NoDecadesEmptyState.Visibility = Visibility.Collapsed;
            DecadeBreakdownList.Visibility = Visibility.Visible;
            DecadeBreakdownList.ItemsSource = _stats.DecadeBreakdown
                .Select(d => new StatBarDisplayItem(
                    LocalizationService.Digits(LocalizationService.Format("StatsDecadeFormat", d.Decade)),
                    LocalizationService.Number(d.Count),
                    d.PercentOfMax))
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

    private void StatBarRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: StatBarDisplayItem { NavigationFilter: { } filter } })
        {
            LibraryFilterRequested?.Invoke(this, filter);
        }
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
