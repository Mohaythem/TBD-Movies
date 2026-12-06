using System;
using System.IO;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Personal;
using TBDMovies.Domain.Library.Shows;
using TBDMovies.Infrastructure.Persistence;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class ExternalCsvListImportTests
{
    private static (
        string DbPath,
        Microsoft.Data.Sqlite.SqliteConnection Connection,
        MovieRepository Movies,
        TvShowRepository Shows,
        PersonalLibraryRepository Personal,
        ShowPersonalLibraryRepository ShowPersonal,
        ExternalCsvListImportService Service) CreateFixture()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"tbd_test_csv_{Guid.NewGuid():N}.db");
        var connStr = $"Data Source={dbPath}";
        new DatabaseMigrator(connStr).Migrate();
        var connection = SqliteConnections.Open(connStr);

        using var fkCmd = connection.CreateCommand();
        fkCmd.CommandText = "PRAGMA foreign_keys;";
        Assert.Equal(1L, Convert.ToInt64(fkCmd.ExecuteScalar()));

        var movies = new MovieRepository(connection);
        var shows = new TvShowRepository(connection);
        var personal = new PersonalLibraryRepository(connStr);
        var showPersonal = new ShowPersonalLibraryRepository(connStr);
        var service = new ExternalCsvListImportService(movies, shows, personal, showPersonal);

        return (dbPath, connection, movies, shows, personal, showPersonal, service);
    }

    private static void CleanupFixture(string dbPath, Microsoft.Data.Sqlite.SqliteConnection connection)
    {
        connection.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
    }

    [Fact]
    public void ParseCsv_HandlesBomQuotedCommasEscapedQuotesAndMixedLineEndings()
    {
        const string csv =
            "\uFEFFName,Year,Notes\r\n" +
            "\"Hello, World\",2020,\"He said \"\"Hi\"\"\"\n" +
            "\n" +
            "\"Multi\nLine\",1999,Plain\r\n";

        var rows = ExternalCsvListImportService.ParseCsv(csv);

        Assert.Equal(3, rows.Count);
        Assert.Equal(["Name", "Year", "Notes"], rows[0]);
        Assert.Equal(["Hello, World", "2020", "He said \"Hi\""], rows[1]);
        Assert.Equal(["Multi\nLine", "1999", "Plain"], rows[2]);
    }

    [Fact]
    public void ImportFromText_LetterboxdCsv_CreatesListImportsRatingsAndSkipsUnmatched()
    {
        var (dbPath, connection, movies, _, personal, _, service) = CreateFixture();
        try
        {
            var now = DateTimeOffset.UtcNow;
            var movie1 = movies.Create(new MovieCatalogData(
                provider: "tmdb", externalId: "603", title: "The Matrix", originalTitle: null, year: 1999,
                overview: null, genres: [], runtimeMinutes: 136, rating: null, posterReference: null), now);
            var movie2 = movies.Create(new MovieCatalogData(
                provider: "tmdb", externalId: "155", title: "Good, Bad & Ugly", originalTitle: null, year: 1966,
                overview: null, genres: [], runtimeMinutes: 178, rating: null, posterReference: null), now);
            var unrelated = movies.Create(new MovieCatalogData(
                provider: "tmdb", externalId: "999", title: "Unrelated Film", originalTitle: null, year: 2022,
                overview: null, genres: [], runtimeMinutes: 100, rating: null, posterReference: null), now);

            const string csv =
                "\uFEFFDate,Name,Year,Letterboxd URI,Rating\r\n" +
                "2026-01-01,The Matrix,1999,https://boxd.it/2a1m,4.5\r\n" +
                "2026-01-02,\"Good, Bad & Ugly\",1966,https://boxd.it/1234,5\r\n" +
                "2026-01-03,Nonexistent Movie,2024,https://boxd.it/9999,3.5\r\n" +
                "2026-01-04,,2021,https://boxd.it/0000,2\r\n";

            var summary = service.ImportFromText(csv, new ExternalCsvImportOptions(
                TargetListName: "Letterboxd Favorites",
                CreateListIfMissing: true,
                AddToWatchlist: true,
                ImportRatings: true));

            Assert.Equal(ExternalCsvSource.Letterboxd, summary.DetectedSource);
            Assert.Equal(4, summary.TotalRows);
            Assert.Equal(2, summary.Matched);
            Assert.Equal(2, summary.Imported);
            Assert.Equal(1, summary.Unmatched);
            Assert.Equal(1, summary.Skipped);
            Assert.NotNull(summary.TargetListId);
            Assert.Equal("Letterboxd Favorites", summary.TargetListName);
            Assert.Single(summary.UnmatchedTitles);
            Assert.Equal("Nonexistent Movie", summary.UnmatchedTitles[0]);

            var members = personal.ListCustomListItems(summary.TargetListId!.Value);
            Assert.Equal(2, members.Count);
            Assert.Contains(members, m => m.Id == movie1.Id);
            Assert.Contains(members, m => m.Id == movie2.Id);
            Assert.DoesNotContain(members, m => m.Id == unrelated.Id);

            Assert.Equal(9, personal.GetPersonalRating("MOVIE", movie1.Id));
            Assert.Equal(10, personal.GetPersonalRating("MOVIE", movie2.Id));
            Assert.Null(personal.GetPersonalRating("MOVIE", unrelated.Id));

            Assert.True(personal.GetState(movie1.Id).IsWatchlisted);
            Assert.True(personal.GetState(movie2.Id).IsWatchlisted);
            Assert.False(personal.GetState(unrelated.Id).IsWatchlisted);
        }
        finally
        {
            CleanupFixture(dbPath, connection);
        }
    }

    [Fact]
    public void ImportFromText_ImdbCsv_MatchesByImdbIdAndTitleTypeForMoviesAndShows()
    {
        var (dbPath, connection, movies, shows, personal, showPersonal, service) = CreateFixture();
        try
        {
            var now = DateTimeOffset.UtcNow;
            var imdbMovie = movies.Create(new MovieCatalogData(
                provider: "imdb", externalId: "tt0133093", title: "Matrix (Local Alias)", originalTitle: null, year: 1999,
                overview: null, genres: [], runtimeMinutes: 136, rating: null, posterReference: null), now);
            var show = shows.Create(new TvShowCatalogData(
                provider: "tmdb", externalId: "1396", title: "Breaking Bad", year: 2008), now);
            var otherShow = shows.Create(new TvShowCatalogData(
                provider: "tmdb", externalId: "1399", title: "Game of Thrones", year: 2011), now);

            const string csv =
                "Const,Your Rating,Date Rated,Title,Title Type,Year\n" +
                "tt0133093,9,2026-02-01,The Matrix,movie,1999\n" +
                "tt0903747,10,2026-02-02,Breaking Bad,tvSeries,2008\n" +
                "tt0000000,7,2026-02-03,Missing Show,tvSeries,2020\n" +
                "badrow\n";

            var summary = service.ImportFromText(csv, new ExternalCsvImportOptions(
                TargetListName: "IMDb Import",
                CreateListIfMissing: true,
                AddToWatchlist: true,
                ImportRatings: true));

            Assert.Equal(ExternalCsvSource.Imdb, summary.DetectedSource);
            Assert.Equal(4, summary.TotalRows);
            Assert.Equal(2, summary.Matched);
            Assert.Equal(2, summary.Imported);
            Assert.Equal(1, summary.Unmatched);
            Assert.Equal(1, summary.Skipped);

            var members = personal.ListCustomListItems(summary.TargetListId!.Value);
            Assert.Equal(2, members.Count);
            Assert.Contains(members, m => m.Kind == CustomListMediaKind.Movie && m.Id == imdbMovie.Id);
            Assert.Contains(members, m => m.Kind == CustomListMediaKind.Show && m.Id == show.Id);
            Assert.DoesNotContain(members, m => m.Kind == CustomListMediaKind.Show && m.Id == otherShow.Id);

            Assert.Equal(9, personal.GetPersonalRating("MOVIE", imdbMovie.Id));
            Assert.Equal(10, personal.GetPersonalRating("SHOW", show.Id));
            Assert.Null(personal.GetPersonalRating("SHOW", otherShow.Id));

            Assert.True(showPersonal.GetState(show.Id).WatchLater);
            Assert.False(showPersonal.GetState(otherShow.Id).WatchLater);
        }
        finally
        {
            CleanupFixture(dbPath, connection);
        }
    }

    [Fact]
    public void ImportFromText_ReusesExistingCustomListCaseInsensitively()
    {
        var (dbPath, connection, movies, _, personal, _, service) = CreateFixture();
        try
        {
            var now = DateTimeOffset.UtcNow;
            var existingListId = personal.CreateCustomList("Weekend Queue", now);
            var movie = movies.Create(new MovieCatalogData(
                provider: "tmdb", externalId: "27205", title: "Inception", originalTitle: null, year: 2010,
                overview: null, genres: [], runtimeMinutes: 148, rating: null, posterReference: null), now);

            const string csv = "Name,Year,Rating\nInception,2010,4.5\n";
            var summary = service.ImportFromText(csv, new ExternalCsvImportOptions(
                TargetListName: "weekend queue",
                CreateListIfMissing: true));

            Assert.Equal(existingListId, summary.TargetListId);
            Assert.Single(personal.ListCustomLists());
            var members = personal.ListCustomListItems(existingListId);
            Assert.Single(members);
            Assert.Equal(movie.Id, members[0].Id);
        }
        finally
        {
            CleanupFixture(dbPath, connection);
        }
    }
}
