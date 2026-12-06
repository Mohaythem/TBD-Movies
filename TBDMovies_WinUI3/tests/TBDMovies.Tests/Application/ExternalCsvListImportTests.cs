using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TBDMovies.Application.External;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Personal;
using TBDMovies.Domain.Library.Shows;
using TBDMovies.Domain.Metadata.Contracts;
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

    [Fact]
    public void ImportFromText_ReimportingSameCsvIsStrictlyIdempotent()
    {
        var (dbPath, connection, movies, shows, personal, showPersonal, service) = CreateFixture();
        try
        {
            var now = DateTimeOffset.UtcNow;
            var movie = movies.Create(new MovieCatalogData(
                provider: "imdb", externalId: "tt0133093", title: "The Matrix", originalTitle: null, year: 1999,
                overview: null, genres: [], runtimeMinutes: 136, rating: null, posterReference: null), now);
            var show = shows.Create(new TvShowCatalogData(
                provider: "tmdb", externalId: "1396", title: "Breaking Bad", year: 2008), now);

            const string csv =
                "Const,Your Rating,Title,Title Type,Year\n" +
                "tt0133093,9,The Matrix,movie,1999\n" +
                "tt0903747,10,Breaking Bad,tvSeries,2008\n";

            var options = new ExternalCsvImportOptions(
                TargetListName: "Idempotent List",
                CreateListIfMissing: true,
                AddToWatchlist: true,
                ImportRatings: true);

            var first = service.ImportFromText(csv, options);
            Assert.Equal(2, first.Matched);
            Assert.Equal(2, first.Imported);
            Assert.Equal(0, first.Skipped);

            var second = service.ImportFromText(csv, options);
            Assert.Equal(2, second.TotalRows);
            Assert.Equal(2, second.Matched);
            Assert.Equal(0, second.Imported);
            Assert.Equal(2, second.Skipped);
            Assert.Equal(0, second.Unmatched);

            Assert.Single(personal.ListCustomLists());
            Assert.Equal(2, personal.ListCustomListItems(first.TargetListId!.Value).Count);
            Assert.Single(movies.ListAllIncludingCloud());
            Assert.Single(shows.ListAllSummaries());
            Assert.Equal(9, personal.GetPersonalRating("MOVIE", movie.Id));
            Assert.Equal(10, personal.GetPersonalRating("SHOW", show.Id));
            Assert.True(personal.GetState(movie.Id).IsWatchlisted);
            Assert.True(showPersonal.GetState(show.Id).WatchLater);

            const string updatedRatingCsv =
                "Const,Your Rating,Title,Title Type,Year\n" +
                "tt0133093,8,The Matrix,movie,1999\n" +
                "tt0903747,10,Breaking Bad,tvSeries,2008\n";

            var third = service.ImportFromText(updatedRatingCsv, options);
            Assert.Equal(2, third.Matched);
            Assert.Equal(1, third.Imported);
            Assert.Equal(1, third.Skipped);
            Assert.Equal(8, personal.GetPersonalRating("MOVIE", movie.Id));
        }
        finally
        {
            CleanupFixture(dbPath, connection);
        }
    }

    [Fact]
    public async Task ImportFromTextAsync_CreatesCloudOnlyMovieAndShowViaTmdb_AndIsIdempotentOnReimport()
    {
        var (dbPath, connection, movies, shows, personal, showPersonal, _) = CreateFixture();
        try
        {
            var now = DateTimeOffset.UtcNow;
            var existingLocal = movies.Create(new MovieCatalogData(
                provider: "TMDB", externalId: "603", title: "Local Alias For Matrix", originalTitle: null, year: 1999,
                overview: null, genres: [], runtimeMinutes: 136, rating: null, posterReference: null), now);

            var tmdb = new FakeMetadataProvider();
            tmdb.ByImdb["tt0111161"] = new ExternalIdLookupResult(
                Movies:
                [
                    new MovieCandidate("TMDB", "278", "The Shawshank Redemption", "The Shawshank Redemption", 1994,
                        "Framed in the 1940s...", 8.7, "/shawshank.jpg", "/shawshank_bg.jpg", popularity: 95.0)
                ],
                Shows: []);
            tmdb.ByImdb["tt0944947"] = new ExternalIdLookupResult(
                Movies: [],
                Shows:
                [
                    new TvCandidate("TMDB", "1399", "Game of Thrones", "Game of Thrones", 2011,
                        "Seven noble families...", 8.4, "/got.jpg", "/got_bg.jpg", Popularity: 99.0)
                ]);
            tmdb.ByImdb["tt0133093"] = new ExternalIdLookupResult(
                Movies:
                [
                    new MovieCandidate("TMDB", "603", "The Matrix", "The Matrix", 1999,
                        "A computer hacker...", 8.2, "/matrix.jpg", null, popularity: 80.0)
                ],
                Shows: []);
            tmdb.MovieSearches["Dune"] =
            [
                new MovieCandidate("TMDB", "438631", "Dune", "Dune", 2021,
                    "Paul Atreides...", 7.8, "/dune.jpg", null, popularity: 90.0)
            ];

            var service = new ExternalCsvListImportService(movies, shows, personal, showPersonal, metadataProvider: tmdb);

            const string csv =
                "Const,Your Rating,Title,Title Type,Year\n" +
                "tt0111161,10,The Shawshank Redemption,movie,1994\n" +
                "tt0944947,9,Game of Thrones,tvSeries,2011\n" +
                "tt0133093,8,The Matrix,movie,1999\n" +
                ",9,Dune,movie,2021\n";

            var options = new ExternalCsvImportOptions(
                TargetListName: "Cloud Import",
                CreateListIfMissing: true,
                AddToWatchlist: true,
                ImportRatings: true,
                CreateCloudCardsForUnmatched: true);

            var first = await service.ImportFromTextAsync(csv, options);
            Assert.Equal(4, first.TotalRows);
            Assert.Equal(4, first.Matched);
            Assert.Equal(4, first.Imported);
            Assert.Equal(0, first.Unmatched);
            Assert.Equal(0, first.Skipped);

            var allMovies = movies.ListAllIncludingCloud();
            Assert.Equal(3, allMovies.Count); // existingLocal + Shawshank + Dune
            Assert.Single(movies.ListAll()); // only existingLocal is non-cloud

            var shawshank = allMovies.Single(m => m.ExternalId == "278");
            Assert.DoesNotContain(movies.ListAll(), m => m.Id == shawshank.Id);
            Assert.Equal("TMDB", shawshank.Provider);
            Assert.Equal(10, personal.GetPersonalRating("MOVIE", shawshank.Id));
            Assert.True(personal.GetState(shawshank.Id).IsWatchlisted);

            var dune = allMovies.Single(m => m.ExternalId == "438631");
            Assert.DoesNotContain(movies.ListAll(), m => m.Id == dune.Id);
            Assert.Equal(9, personal.GetPersonalRating("MOVIE", dune.Id));

            // Existing local movie (TMDB 603) was matched without creating a duplicate.
            Assert.Equal(8, personal.GetPersonalRating("MOVIE", existingLocal.Id));

            var allShows = shows.ListAllSummaries();
            Assert.Single(allShows);
            Assert.Empty(shows.ListAll()); // cloud-only show is excluded from local-only ListAll()
            Assert.Equal("1399", allShows[0].Show.ExternalId);
            Assert.Equal(9, personal.GetPersonalRating("SHOW", allShows[0].Show.Id));
            Assert.True(showPersonal.GetState(allShows[0].Show.Id).WatchLater);

            int callsAfterFirst = tmdb.CallCount;

            // Second import of the exact same CSV must be strictly idempotent; the 3 newly created cloud cards
            // match locally with 0 TMDB calls, and the aliased TMDB-603 item resolves back to existingLocal without duplicating.
            var second = await service.ImportFromTextAsync(csv, options);
            Assert.Equal(4, second.Matched);
            Assert.Equal(0, second.Imported);
            Assert.Equal(4, second.Skipped);
            Assert.Equal(0, second.Unmatched);
            Assert.Equal(callsAfterFirst + 1, tmdb.CallCount);
            Assert.Equal(3, movies.ListAllIncludingCloud().Count);
            Assert.Single(shows.ListAllSummaries());
            Assert.Equal(4, personal.ListCustomListItems(first.TargetListId!.Value).Count);
        }
        finally
        {
            CleanupFixture(dbPath, connection);
        }
    }

    [Fact]
    public async Task ImportFromTextAsync_RespectsCreateCloudCardsForUnmatchedFalse()
    {
        var (dbPath, connection, movies, shows, personal, showPersonal, _) = CreateFixture();
        try
        {
            var tmdb = new FakeMetadataProvider();
            tmdb.ByImdb["tt0111161"] = new ExternalIdLookupResult(
                Movies: [new MovieCandidate("TMDB", "278", "The Shawshank Redemption", null, 1994, null, 8.7, null)],
                Shows: []);

            var service = new ExternalCsvListImportService(movies, shows, personal, showPersonal, metadataProvider: tmdb);
            const string csv = "Const,Your Rating,Title,Title Type,Year\ntt0111161,10,The Shawshank Redemption,movie,1994\n";

            var summary = await service.ImportFromTextAsync(csv, new ExternalCsvImportOptions(
                TargetListName: "No Cloud",
                CreateCloudCardsForUnmatched: false));

            Assert.Equal(0, summary.Matched);
            Assert.Equal(0, summary.Imported);
            Assert.Equal(1, summary.Unmatched);
            Assert.Equal(0, tmdb.CallCount);
            Assert.Empty(movies.ListAllIncludingCloud());
        }
        finally
        {
            CleanupFixture(dbPath, connection);
        }
    }

    [Fact]
    public void ImportFromText_MissingTargetListId_ReturnsNullTargetListWithoutFkError()
    {
        var (dbPath, connection, movies, shows, personal, showPersonal, service) = CreateFixture();
        try
        {
            var now = DateTimeOffset.UtcNow;
            var movie = movies.Create(new MovieCatalogData(
                provider: "tmdb", externalId: "27205", title: "Inception", originalTitle: null, year: 2010,
                overview: null, genres: [], runtimeMinutes: 148, rating: null, posterReference: null), now);

            const string csv = "Name,Year,Rating\nInception,2010,9\n";
            var summary = service.ImportFromText(csv, new ExternalCsvImportOptions(
                TargetListId: 999999,
                AddToWatchlist: true,
                ImportRatings: true));

            Assert.Null(summary.TargetListId);
            Assert.Null(summary.TargetListName);
            Assert.Equal(1, summary.Matched);
            Assert.Equal(1, summary.Imported);
            Assert.True(personal.GetState(movie.Id).IsWatchlisted);
            Assert.Equal(9, personal.GetPersonalRating("MOVIE", movie.Id));
        }
        finally
        {
            CleanupFixture(dbPath, connection);
        }
    }

    [Fact]
    public void ParseEntries_NameYearRatingWithValuesAboveFive_TreatsEntireColumnAsTenPointScale()
    {
        const string csv = "Name,Year,Rating\nInception,2010,9\nInterstellar,2014,4\n";
        var (source, entries, skipped) = ExternalCsvListImportService.ParseEntries(csv);

        Assert.Equal(ExternalCsvSource.Generic, source);
        Assert.Equal(0, skipped);
        Assert.Equal(2, entries.Count);
        Assert.Equal(9, entries[0].Rating);
        Assert.Equal(4, entries[1].Rating);
    }

    private sealed class FakeMetadataProvider : IMetadataProvider
    {
        public string ProviderName => "TMDB";
        public bool IsConfigured => true;
        public int CallCount { get; private set; }
        public Dictionary<string, ExternalIdLookupResult> ByImdb { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, IReadOnlyList<MovieCandidate>> MovieSearches { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, IReadOnlyList<TvCandidate>> TvSearches { get; } = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyList<MovieCandidate> Search(MovieSearchQuery query) =>
            MovieSearches.TryGetValue(query.Title, out var list) ? list : [];

        public Task<IReadOnlyList<MovieCandidate>> SearchMoviesAsync(MovieSearchQuery query, CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(Search(query));
        }

        public MovieMetadata? GetMovie(string externalId) => null;

        public Task<IReadOnlyList<TvCandidate>> SearchTvAsync(TvSearchQuery query, CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(TvSearches.TryGetValue(query.Title, out var list) ? list : []);
        }

        public Task<ExternalIdLookupResult> FindByImdbIdAsync(string imdbId, CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(ByImdb.TryGetValue(imdbId, out var res) ? res : new ExternalIdLookupResult([], []));
        }
    }
}
