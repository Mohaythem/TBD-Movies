using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Personal;
using TBDMovies.Domain.Library.Shows;
using TBDMovies.Domain.Metadata;
using TBDMovies.Infrastructure.Persistence;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class LibraryStatisticsTests
{
    [Fact]
    public void GetLibraryStatistics_AggregatesLibraryWatchTimeRatingsGenresAndMonthlyActivity()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"tbd_test_stats_{Guid.NewGuid():N}.db");
        var connStr = $"Data Source={dbPath}";
        try
        {
            new DatabaseMigrator(connStr).Migrate();
            using var connection = SqliteConnections.Open(connStr);

            var movieRepo = new MovieRepository(connection);
            var showRepo = new TvShowRepository(connection);
            var seasonRepo = new TvSeasonRepository(connection);
            var epRepo = new TvEpisodeRepository(connection);
            var personalRepo = new PersonalLibraryRepository(connStr);

            var now = DateTimeOffset.UtcNow;
            var m1 = movieRepo.Create(new MovieCatalogData(
                provider: "tmdb", externalId: "1", title: "Movie One", originalTitle: null, year: 2024, overview: null,
                genres: ["Action", "Sci-Fi"], runtimeMinutes: 120, rating: null, posterReference: null, metadataStatus: MetadataStatus.Ready), now);
            var m2 = movieRepo.Create(new MovieCatalogData(
                provider: "tmdb", externalId: "2", title: "Movie Two", originalTitle: null, year: 2025, overview: null,
                genres: ["Action", "Drama"], runtimeMinutes: 90, rating: null, posterReference: null, metadataStatus: MetadataStatus.Ready), now);
            movieRepo.SetCloudOnly(m2.Id, true);

            var s1 = showRepo.Create(new TvShowCatalogData(
                provider: "tmdb", externalId: "10", title: "Show One", year: 2023,
                genres: ["Action", "Thriller"]), now);
            var s0 = seasonRepo.Create(s1.Id, 0, "Specials", null, now);
            var s1Season = seasonRepo.Create(s1.Id, 1, "Season 1", null, now);
            epRepo.Create(s0.Id, 1, "Special Ep", null, 30, null, now);
            var ep1 = epRepo.Create(s1Season.Id, 1, "Pilot", null, 45, null, now);
            epRepo.Create(s1Season.Id, 2, "Second", null, 50, null, now);

            // Watch events: m1 (120m) + ep1 (45m) = 165m
            personalRepo.AddWatchEvent(m1.Id, now, now);
            personalRepo.AddEpisodeWatchEvent(ep1.Id, now, now);

            // Favorites & watchlist & ratings
            personalRepo.SetPreference(m1.Id, PersonalPreference.Liked, now);
            personalRepo.AddToWatchlist(m2.Id, now);
            personalRepo.SetPersonalRating("MOVIE", m1.Id, 9, now);
            personalRepo.SetPersonalRating("SHOW", s1.Id, 8, now);

            var stats = personalRepo.GetLibraryStatistics();

            Assert.Equal(2, stats.TotalMovies);
            Assert.Equal(1, stats.LocalMovies);
            Assert.Equal(1, stats.TotalShows);
            Assert.Equal(1, stats.LocalShows);
            Assert.Equal(2, stats.TotalEpisodes); // Excludes Season 0 special
            Assert.Equal(1, stats.WatchedMovies);
            Assert.Equal(1, stats.WatchedEpisodes);
            Assert.Equal(165, stats.TotalWatchMinutes);
            Assert.Equal(1, stats.TotalFavorites);
            Assert.Equal(1, stats.TotalWatchlist);
            Assert.Equal(2, stats.TotalRatings);
            Assert.Equal(8.5, stats.AverageRating);

            Assert.NotEmpty(stats.TopGenres);
            Assert.Equal("Action", stats.TopGenres[0].Genre);
            Assert.Equal(3, stats.TopGenres[0].Count);
            Assert.Equal(100.0, stats.TopGenres[0].PercentOfMax);

            Assert.Equal(6, stats.MonthlyActivity.Count);
            Assert.Equal(2, stats.MonthlyActivity[^1].Count);

            Assert.Equal(1, stats.CurrentWatchStreakDays);
            Assert.Equal(1, stats.LongestWatchStreakDays);

            Assert.Single(stats.DecadeBreakdown);
            Assert.Equal(2020, stats.DecadeBreakdown[0].Decade);
            Assert.Equal(1, stats.DecadeBreakdown[0].Count);

            Assert.Equal(10, stats.RatingDistribution.Count);
            Assert.Equal(1, stats.RatingDistribution[7].Count); // rating 8
            Assert.Equal(1, stats.RatingDistribution[8].Count); // rating 9
            Assert.Equal(0, stats.RatingDistribution[0].Count); // rating 1
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
        }
    }

    [Fact]
    public void GetLibraryStatistics_ComputesWatchStreaksDecadeBreakdownAndRatingDistribution()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"tbd_test_stats_insights_{Guid.NewGuid():N}.db");
        var connStr = $"Data Source={dbPath}";
        try
        {
            new DatabaseMigrator(connStr).Migrate();
            using var connection = SqliteConnections.Open(connStr);

            var movieRepo = new MovieRepository(connection);
            var personalRepo = new PersonalLibraryRepository(connStr);

            var today = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
            var m90 = movieRepo.Create(new MovieCatalogData(
                provider: "tmdb", externalId: "101", title: "Nineties Classic", originalTitle: null, year: 1994, overview: null,
                genres: ["Drama"], runtimeMinutes: 142, rating: null, posterReference: null, metadataStatus: MetadataStatus.Ready), today);
            var m20 = movieRepo.Create(new MovieCatalogData(
                provider: "tmdb", externalId: "102", title: "Modern Hit", originalTitle: null, year: 2023, overview: null,
                genres: ["Sci-Fi"], runtimeMinutes: 110, rating: null, posterReference: null, metadataStatus: MetadataStatus.Ready), today);
            var mUnwatched = movieRepo.Create(new MovieCatalogData(
                provider: "tmdb", externalId: "103", title: "Unwatched Eighties", originalTitle: null, year: 1985, overview: null,
                genres: ["Comedy"], runtimeMinutes: 95, rating: null, posterReference: null, metadataStatus: MetadataStatus.Ready), today);

            // Past 3-day streak (-10, -9, -8) + current 2-day streak (-1, 0)
            personalRepo.AddWatchEvent(m90.Id, today.AddDays(-10), today);
            personalRepo.AddWatchEvent(m90.Id, today.AddDays(-9), today);
            personalRepo.AddWatchEvent(m90.Id, today.AddDays(-8), today);
            personalRepo.AddWatchEvent(m20.Id, today.AddDays(-1), today);
            personalRepo.AddWatchEvent(m20.Id, today, today);

            personalRepo.SetPersonalRating("MOVIE", m90.Id, 10, today);
            personalRepo.SetPersonalRating("MOVIE", m20.Id, 10, today);
            personalRepo.SetPersonalRating("MOVIE", mUnwatched.Id, 4, today);

            var stats = personalRepo.GetLibraryStatistics();

            Assert.Equal(2, stats.CurrentWatchStreakDays);
            Assert.Equal(3, stats.LongestWatchStreakDays);

            Assert.Equal(2, stats.DecadeBreakdown.Count);
            Assert.Equal(2020, stats.DecadeBreakdown[0].Decade);
            Assert.Equal(1, stats.DecadeBreakdown[0].Count);
            Assert.Equal(1990, stats.DecadeBreakdown[1].Decade);
            Assert.Equal(1, stats.DecadeBreakdown[1].Count);

            Assert.Equal(10, stats.RatingDistribution.Count);
            Assert.Equal(1, stats.RatingDistribution[3].Count); // rating 4
            Assert.Equal(2, stats.RatingDistribution[9].Count); // rating 10
            Assert.Equal(100.0, stats.RatingDistribution[9].PercentOfMax);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
        }
    }

    [Fact]
    public void GetLibraryStatistics_OnEmptyDatabase_ReturnsZeroesSafely()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"tbd_test_stats_empty_{Guid.NewGuid():N}.db");
        var connStr = $"Data Source={dbPath}";
        try
        {
            new DatabaseMigrator(connStr).Migrate();
            var personalRepo = new PersonalLibraryRepository(connStr);
            var stats = personalRepo.GetLibraryStatistics();

            Assert.Equal(0, stats.TotalMovies);
            Assert.Equal(0, stats.TotalShows);
            Assert.Equal(0, stats.TotalEpisodes);
            Assert.Equal(0, stats.TotalWatchMinutes);
            Assert.Equal(0, stats.TotalRatings);
            Assert.Equal(0, stats.AverageRating);
            Assert.Empty(stats.TopGenres);
            Assert.Equal(6, stats.MonthlyActivity.Count);
            Assert.All(stats.MonthlyActivity, m => Assert.Equal(0, m.Count));
            Assert.Equal(0, stats.CurrentWatchStreakDays);
            Assert.Equal(0, stats.LongestWatchStreakDays);
            Assert.Empty(stats.DecadeBreakdown);
            Assert.Equal(10, stats.RatingDistribution.Count);
            Assert.All(stats.RatingDistribution, r => Assert.Equal(0, r.Count));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
        }
    }
}
