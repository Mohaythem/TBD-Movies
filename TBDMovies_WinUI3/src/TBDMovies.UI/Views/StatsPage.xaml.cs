using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TBDMovies.Application.Repositories;
using TBDMovies.UI.Services;

namespace TBDMovies.UI.Views;

public sealed record StatBarDisplayItem(string Label, string CountText, double Percent);

public sealed partial class StatsPage : Page, ILocalizableView, IActivatableView
{
    private LibraryStatistics _stats = LibraryStatistics.Empty;

    public StatsPage()
    {
        InitializeComponent();
        ApplyLocalization();
    }

    public void Activate()
    {
        _stats = AppServices.GetLibraryStatistics();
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
        TopGenresTitleText.Text = LocalizationService.Text("StatsTopGenres");
        NoGenresText.Text = LocalizationService.Text("StatsNoGenresYet");
        MonthlyActivityTitleText.Text = LocalizationService.Text("StatsMonthlyActivity");
        MonthlyActivitySubText.Text = LocalizationService.Text("StatsLastSixMonths");
        NoMonthlyActivityTitleText.Text = LocalizationService.Text("NothingWatched");
        NoMonthlyActivityHelpText.Text = LocalizationService.Text("NothingWatchedHelp");
        LibraryOverviewTitleText.Text = LocalizationService.Text("StatsLibraryOverview");
        LocalMoviesLabelText.Text = LocalizationService.Text("StatsLocalMoviesLabel");
        LocalShowsLabelText.Text = LocalizationService.Text("StatsLocalShowsLabel");
        FavoritesLabelText.Text = LocalizationService.Text("StatsFavoritesLabel");
        WatchlistLabelText.Text = LocalizationService.Text("StatsWatchlistLabel");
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

        LocalMoviesValueText.Text = LocalizationService.Number(_stats.LocalMovies);
        LocalShowsValueText.Text = LocalizationService.Number(_stats.LocalShows);
        FavoritesValueText.Text = LocalizationService.Number(_stats.TotalFavorites);
        WatchlistValueText.Text = LocalizationService.Number(_stats.TotalWatchlist);
    }
}
