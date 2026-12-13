using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TBDMovies.Application.Dto;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Services;
using TBDMovies.UI.Services;

namespace TBDMovies.UI.Views;

public sealed record StatBarDisplayItem(string Label, string CountText, double Percent);

public sealed partial class StatsPage : Page, ILocalizableView, IActivatableView
{
    private LibraryStatistics _stats = LibraryStatistics.Empty;
    private StorageAnalysisSummary _storageSummary = StorageAnalysisSummary.Empty;
    private LibrarySnapshotToken? _lastLoadedSnapshot;

    public event EventHandler? CheckLibraryRequested;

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
        RenderStats();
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
        WatchTimeSubText.Visibility = days > 0 ? Visibility.Visible : Visibility.Collapsed;

        MoviesWatchedValueText.Text = LocalizationService.Number(_stats.WatchedMovies);
        MoviesTotalSubText.Text = LocalizationService.Digits(LocalizationService.Format("StatsOfTotalFormat", _stats.TotalMovies));

        EpisodesWatchedValueText.Text = LocalizationService.Number(_stats.WatchedEpisodes);
        EpisodesTotalSubText.Text = LocalizationService.Digits(LocalizationService.Format("StatsOfTotalFormat", _stats.TotalEpisodes));

        if (_stats.TotalRatings > 0)
        {
            AvgRatingValueText.Text = LocalizationService.Digits(
                LocalizationService.Format("PersonalRatingFormat", _stats.AverageRating.ToString("0.0", CultureInfo.InvariantCulture)));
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

        if (_stats.TopGenres.Count > 0)
        {
            NoGenresEmptyState.Visibility = Visibility.Collapsed;
            TopGenresList.Visibility = Visibility.Visible;
            TopGenresList.ItemsSource = _stats.TopGenres
                .Select(g => new StatBarDisplayItem(
                    LocalizationService.Genre(g.Genre),
                    LocalizationService.Number(g.Count),
                    g.PercentOfMax))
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
                .Select(r => new StatBarDisplayItem(
                    LocalizationService.Digits(LocalizationService.Format("PersonalRatingFormat", r.Rating)),
                    LocalizationService.Number(r.Count),
                    r.PercentOfMax))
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
    }

    private void AnalyzeStorageButton_Click(object sender, RoutedEventArgs e)
    {
        CheckLibraryRequested?.Invoke(this, EventArgs.Empty);
    }
}
