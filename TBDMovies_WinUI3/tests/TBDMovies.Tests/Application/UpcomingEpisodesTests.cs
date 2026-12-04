using System.Text.Json;
using TBDMovies.Application.Trakt;
using TBDMovies.Domain.Library.Shows;
using TBDMovies.Infrastructure.Persistence;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class UpcomingEpisodesTests
{
    [Fact]
    public void ListUpcoming_FiltersWindowOrdersChronologicallyAndExcludesSpecials()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"tbd_test_upcoming_{Guid.NewGuid():N}.db");
        var connStr = $"Data Source={dbPath}";
        try
        {
            new DatabaseMigrator(connStr).Migrate();
            using var connection = SqliteConnections.Open(connStr);
            var showRepo = new TvShowRepository(connection);
            var seasonRepo = new TvSeasonRepository(connection);
            var epRepo = new TvEpisodeRepository(connection);
            var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

            var showA = showRepo.Create(new TvShowCatalogData("tmdb", "101", "Show Alpha", year: 2024), now);
            var showB = showRepo.Create(new TvShowCatalogData("tmdb", "102", "Show Beta", year: 2025), now);

            var s0 = seasonRepo.Create(showA.Id, 0, "Specials", null, now);
            var s1A = seasonRepo.Create(showA.Id, 1, "Season 1", null, now);
            var s2B = seasonRepo.Create(showB.Id, 2, "Season 2", null, now);

            // Special within window -> excluded
            epRepo.Create(s0.Id, 1, "Behind the Scenes", null, 20, new DateTimeOffset(2026, 12, 6, 0, 0, 0, TimeSpan.Zero), now);
            // Past episode -> excluded
            epRepo.Create(s1A.Id, 1, "Past Ep", null, 45, new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), now);
            // Future beyond 30d window -> excluded
            epRepo.Create(s1A.Id, 4, "Far Future Ep", null, 45, new DateTimeOffset(2027, 2, 1, 0, 0, 0, TimeSpan.Zero), now);
            // No air date -> excluded
            epRepo.Create(s1A.Id, 5, "TBD Ep", null, 45, null, now);

            // In window: Beta on Dec 5 (date-only string via UpdateMetadata), Alpha on Dec 4 (today), Alpha on Dec 10
            var betaEp = epRepo.Create(s2B.Id, 3, "Beta Next", null, 50, null, now);
            epRepo.UpdateMetadata(betaEp.Id, "Beta Next", null, 50, "2026-12-05", null, null, null, now);
            epRepo.Create(s1A.Id, 2, "Alpha Today", null, 45, new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero), now);
            epRepo.Create(s1A.Id, 3, "Alpha Next Week", null, 45, new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero), now);

            var from = new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);
            var to = from.AddDays(30);
            var factory = new CatalogUnitOfWorkFactory(connStr);
            var uowRepo = new UnitOfWorkTvEpisodeRepository(factory);
            var upcoming = uowRepo.ListUpcoming(from, to, limit: 20);

            Assert.Equal(3, upcoming.Count);
            Assert.Equal("Alpha Today", upcoming[0].EpisodeTitle);
            Assert.Equal(1, upcoming[0].SeasonNumber);
            Assert.Equal(2, upcoming[0].EpisodeNumber);

            Assert.Equal("Beta Next", upcoming[1].EpisodeTitle);
            Assert.Equal("Show Beta", upcoming[1].ShowTitle);

            Assert.Equal("Alpha Next Week", upcoming[2].EpisodeTitle);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
        }
    }

    [Fact]
    public void ParseCalendarShows_ParsesValidUpcomingEpisodesAndExcludesSpecials()
    {
        var json = JsonDocument.Parse("""
            [
              {
                "first_aired": "2026-12-05T02:00:00.000Z",
                "episode": { "season": 0, "number": 1, "title": "Special" },
                "show": { "title": "Show Alpha", "year": 2024, "ids": { "tmdb": 101 } }
              },
              {
                "first_aired": "2026-12-06T02:00:00.000Z",
                "episode": { "season": 2, "number": 4, "title": "The Next Chapter" },
                "show": { "title": "Show Alpha", "year": 2024, "ids": { "tmdb": 101 } }
              }
            ]
            """).RootElement;

        var items = TraktDataProjections.ParseCalendarShows(json);
        Assert.Single(items);
        Assert.Equal(101, items[0].ShowTmdbId);
        Assert.Equal("Show Alpha", items[0].ShowTitle);
        Assert.Equal(2024, items[0].ShowYear);
        Assert.Equal(2, items[0].SeasonNumber);
        Assert.Equal(4, items[0].EpisodeNumber);
        Assert.Equal("The Next Chapter", items[0].EpisodeTitle);
    }
}
