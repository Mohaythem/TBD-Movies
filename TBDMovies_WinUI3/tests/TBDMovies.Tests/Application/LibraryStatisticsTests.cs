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
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
        }
    }
}
