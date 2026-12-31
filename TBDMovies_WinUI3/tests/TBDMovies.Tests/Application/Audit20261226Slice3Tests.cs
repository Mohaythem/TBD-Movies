using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Dto;
using TBDMovies.Application.External;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Services;
using TBDMovies.Application.Trakt;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Personal;
using TBDMovies.Domain.Library.Shows;
using TBDMovies.Domain.Media.Parser;
using TBDMovies.Domain.Metadata.Contracts;
using TBDMovies.Infrastructure.Metadata.Tmdb;
using TBDMovies.Infrastructure.Persistence;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Xunit;

namespace TBDMovies.Tests.Application;

/// <summary>
/// Regression tests for the 2026-12-26 slice-3 fixes (Application/Trakt/TMDB):
/// C-H1 import Missing-prune, C-H2 custom-list not_found drain, C-M1 season/
/// episode blank-field coalesce, C-M2 corrupt pending-favorites quarantine,
/// C-M3/C-L2 hydrator auto-drain + cancellation requeue, C-M4 TMDB 429 policy,
/// C-M5 ambiguous CSV titles, C-M6 ApplyEntry per-action isolation, and the
/// ExternalCsv cloud-card unit-of-work wiring.
/// </summary>
public sealed class Audit20261226Slice3Tests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
    private readonly string _tempDir;
    private readonly string _connectionString;
    private readonly CatalogUnitOfWorkFactory _uowFactory;
    private readonly PersonalLibraryRepository _personal;

    public Audit20261226Slice3Tests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"tbd_audit26_slice3_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_tempDir, "library.db")
        }.ToString();
        new DatabaseMigrator(_connectionString).Migrate();
        _uowFactory = new CatalogUnitOfWorkFactory(_connectionString);
        _personal = new PersonalLibraryRepository(_connectionString);
    }

    public void Dispose()
    {
        foreach (var connection in _openConnections)
        {
            connection.Dispose();
        }
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best effort */ }
    }

    private void ExecuteSql(string sql, params (string Name, object Value)[] parameters)
    {
        using var conn = TestDb.OpenForeignKeysOn(_connectionString);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value);
        }
        cmd.ExecuteNonQuery();
    }

    private long ScalarLong(string sql, params (string Name, object Value)[] parameters)
    {
        using var conn = TestDb.OpenForeignKeysOn(_connectionString);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value);
        }
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private void MarkMissingWithProgress(int mediaFileId)
    {
        ExecuteSql("UPDATE media_files SET status = 'MISSING' WHERE id = $id;", ("$id", mediaFileId));
        ExecuteSql(
            "INSERT INTO playback_progress (media_file_id, position_seconds, total_duration_seconds, last_watched_at) " +
            "VALUES ($id, 600, 3600, $now);",
            ("$id", mediaFileId), ("$now", Now.ToString("O")));
    }

    // ------------------------------------------------------------------ C-H1

    [Fact]
    public void RegisterMovieImport_MissingFileOnDisconnectedDrive_SurvivesWithResumeProgress()
    {
        int movieId;
        int missingFileId;
        using (var uow = _uowFactory.Begin())
        {
            var movie = uow.Movies.Create(new MovieCatalogData(
                provider: "tmdb", externalId: "550", title: "Fight Club", originalTitle: null,
                year: 1999, overview: null, genres: ImmutableArray<string>.Empty,
                runtimeMinutes: 139, rating: null, posterReference: null,
                metadataStatus: MetadataStatus.Ready), Now);
            movieId = movie.Id;
            var missing = uow.MediaFiles.Add(new VerifiedMediaFileFacts(
                Path.Combine(_tempDir, "usb", "Fight.Club.mkv"), 100, ".mkv", "1080p", "h264", "web", Now), movie.Id);
            missingFileId = missing.Id;
            uow.Commit();
        }
        MarkMissingWithProgress(missingFileId);

        var service = new ImportService(_uowFactory, new StubMetadataProvider());
        var replacementPath = Path.Combine(_tempDir, "local", "Fight.Club.mkv");
        var result = service.RegisterMovieImport(new ConfirmMovieImportCommand(
            replacementPath, 200,
            new ParsedMedia("Fight.Club.mkv", MediaType.Movie, "Fight Club", 1999, "1080p", "web", "h264", ".mkv"),
            Now,
            new MovieCandidate("tmdb", "550", "Fight Club", null, 1999, null, null, null)));

        Assert.Equal(movieId, result.Movie.Id);
        using var read = _uowFactory.BeginReadOnly();
        var files = read.MediaFiles.GetByMovieId(movieId);
        Assert.Equal(2, files.Count);
        Assert.Contains(files, f => f.Id == missingFileId && f.Status == MediaFileStatus.Missing);
        Assert.Equal(1, ScalarLong(
            "SELECT COUNT(*) FROM playback_progress WHERE media_file_id = $id;", ("$id", missingFileId)));
    }

    [Fact]
    public void RegisterEpisodeImport_MissingFileOnDisconnectedDrive_SurvivesWithResumeProgress()
    {
        var service = new ImportService(_uowFactory, new StubMetadataProvider());
        ParsedMedia Parsed(string name) =>
            new(name, MediaType.TvEpisode, "Some Show", null, "1080p", "web", "h264", ".mkv", 1, 1);

        var firstPath = Path.Combine(_tempDir, "usb", "Some.Show.S01E01.mkv");
        var first = service.RegisterEpisodeImport(new ConfirmEpisodeImportCommand(
            firstPath, 100, Parsed("Some.Show.S01E01.mkv"), Now));
        MarkMissingWithProgress(first.MediaFile.Id);

        var secondPath = Path.Combine(_tempDir, "local", "Some.Show.S01E01.mkv");
        var second = service.RegisterEpisodeImport(new ConfirmEpisodeImportCommand(
            secondPath, 200, Parsed("Some.Show.S01E01.mkv"), Now));

        Assert.Equal(first.Episode.Id, second.Episode.Id);
        using var read = _uowFactory.BeginReadOnly();
        var files = read.TvEpisodes.ListMediaFiles(first.Episode.Id);
        Assert.Equal(2, files.Count);
        Assert.Contains(files, f => f.Id == first.MediaFile.Id && f.Status == MediaFileStatus.Missing);
        Assert.Equal(1, ScalarLong(
            "SELECT COUNT(*) FROM playback_progress WHERE media_file_id = $id;", ("$id", first.MediaFile.Id)));
    }

    // ------------------------------------------------------------------ C-M1

    [Fact]
    public async Task RefreshTvShow_BlankSeasonEpisodePayload_PreservesStoredFields()
    {
        int showId;
        int seasonId;
        using (var uow = _uowFactory.Begin())
        {
            var show = uow.TvShows.Create(new TvShowCatalogData(
                provider: "TMDB", externalId: "1396", title: "Breaking Bad", year: 2008,
                metadataStatus: MetadataStatus.Ready), Now);
            showId = show.Id;
            var season = uow.TvSeasons.Create(show.Id, 1, "Season 1", "Stored season overview", Now);
            seasonId = season.Id;
            uow.TvSeasons.UpdateMetadata(season.Id, "Season 1", "Stored season overview",
                "/s1.jpg", "2008-01-20", "3572", Now);
            var episode = uow.TvEpisodes.Create(season.Id, 1, "Pilot", "Stored episode overview",
                58, new DateTimeOffset(2008, 1, 20, 0, 0, 0, TimeSpan.Zero), Now);
            uow.TvEpisodes.UpdateMetadata(episode.Id, "Pilot", "Stored episode overview",
                58, "2008-01-20", 8.5, "/still.jpg", "62085", Now);
            uow.Commit();
        }

        // Same-identity refresh whose season/episode payload is blank (the
        // tolerated failed-season-fetch stub shape).
        var provider = new StubMetadataProvider
        {
            TvShowToReturn = new TvShowMetadata(
                "TMDB", "1396", "Breaking Bad", null, 2008, null,
                ImmutableArray<string>.Empty, null, null, null,
                ImmutableArray.Create(new TvSeasonMetadata(
                    1, null, null, null, null,
                    ImmutableArray.Create(new TvEpisodeMetadata(
                        1, null, null, null, null, null, null))))),
        };
        var service = new MetadataMatchingService(_uowFactory, provider, clock: () => Now);

        var refreshed = await service.RefreshTvShowMetadataAsync(showId);

        Assert.NotNull(refreshed);
        using var read = _uowFactory.BeginReadOnly();
        var seasonAfter = read.TvSeasons.GetByNumber(showId, 1)!;
        Assert.Equal("Season 1", seasonAfter.Title);
        Assert.Equal("Stored season overview", seasonAfter.Overview);
        Assert.Equal("/s1.jpg", seasonAfter.PosterReference);
        Assert.Equal("3572", seasonAfter.ExternalId);
        var episodeAfter = read.TvEpisodes.GetByNumber(seasonId, 1)!;
        Assert.Equal("Pilot", episodeAfter.Title);
        Assert.Equal("Stored episode overview", episodeAfter.Overview);
        Assert.Equal(58, episodeAfter.RuntimeMinutes);
        Assert.Equal(8.5, episodeAfter.Rating);
        Assert.Equal("/still.jpg", episodeAfter.StillReference);
        Assert.Equal("62085", episodeAfter.ExternalId);
        Assert.NotNull(episodeAfter.AirDate);
    }

    // ------------------------------------------------------------------ C-H2

    [Fact]
    public async Task CustomListDrain_AddNotFound_KeepsPendingActionAndLocalMember()
    {
        const string account = "acct-slice3";
        int movieId;
        using (var uow = _uowFactory.Begin())
        {
            var movie = uow.Movies.Create(new MovieCatalogData(
                provider: "tmdb", externalId: "550", title: "Fight Club", originalTitle: null,
                year: 1999, overview: null, genres: ImmutableArray<string>.Empty,
                runtimeMinutes: 139, rating: null, posterReference: null,
                metadataStatus: MetadataStatus.Ready), Now);
            movieId = movie.Id;
            uow.Commit();
        }

        var listId = _personal.CreateCustomList("Audit list", Now);
        ExecuteSql(
            "UPDATE custom_lists SET trakt_list_id = 4242, trakt_slug = 'audit-list' WHERE id = $id;" +
            "DELETE FROM custom_list_pending_actions WHERE list_id = $id AND action_type = 'CREATE_LIST';",
            ("$id", listId));
        _personal.AddMovieToCustomList(listId, movieId, Now);
        _personal.EnqueuePendingAction(listId, CustomListMediaKind.Movie, 550, "ADD", Now);
        var pendingBefore = Assert.Single(_personal.ListPendingActions(listId));

        var client = new StubTraktClient(account)
        {
            AddToListResponseJson =
                """{"added":{"movies":0,"shows":0},"existing":{"movies":0,"shows":0},"not_found":{"movies":[{"ids":{"tmdb":550}}],"shows":[]}}""",
            UserListsJson = """[{"name":"Audit list","ids":{"trakt":4242,"slug":"audit-list"}}]""",
        };
        var settings = new MemorySettingsRepository();
        settings.Set("trakt_last_account_id", account, Now);
        using var service = new TraktSyncService(
            new StubAuthService(TraktAuthState.ConnectedState(account, Now.AddHours(2))),
            client,
            new TraktCacheRepository(_connectionString),
            new TraktAuthConfig("client-slice3", "https://localhost/cb"),
            settings,
            new FixedTimeProvider(Now),
            personalLibraryRepository: _personal);

        var result = await service.SyncAsync();

        // Prove the sync actually ran and reached the custom-list drain:
        // without these, an early bail (account mismatch, auth shape, busy)
        // would leave the pending ADD and local member trivially intact and
        // the assertions below would pass without the drain ever running
        // (audit 2026-12-30 H1).
        Assert.Equal(account, result.AccountId);
        Assert.True(result.CompletedResources > 0,
            $"sync completed no resources (abort: {result.AbortReason ?? "none"})");
        Assert.Equal(1, client.GetAccountCalls);
        Assert.Contains(TraktResourceType.UserLists, client.GetResourceCalls);
        var addCall = Assert.Single(client.AddMovieToListCalls);
        Assert.Equal(4242, addCall.ListId);
        Assert.Equal(550, addCall.TmdbId);
        Assert.Empty(client.RemoveMovieFromListCalls);

        // The not_found ADD did not consume the pending row (same row id, not
        // a re-enqueued replacement), and the downstream reconcile therefore
        // kept the local membership.
        var pendingAfter = Assert.Single(_personal.ListPendingActions(listId));
        Assert.Equal(pendingBefore.Id, pendingAfter.Id);
        Assert.Equal("ADD", pendingAfter.ActionType);
        Assert.Equal(550, pendingAfter.TmdbId);
        Assert.Contains(_personal.ListLocalMembersWithTmdb(listId), m => m.TmdbId == 550);
    }

    // ------------------------------------------------------------------ C-M2

    [Fact]
    public async Task CorruptPendingFavoritesJson_IsQuarantinedNotSilentlyWiped()
    {
        const string corruptPending = "[{\"MediaKind\":\"MOVIE\",\"TmdbId\":550,";
        const string corruptBlocked = "not json at all {{{";
        var settings = new MemorySettingsRepository();
        settings.Set("trakt_pending_favorite_actions", corruptPending, Now);
        settings.Set("trakt_favorites_limit_blocked", corruptBlocked, Now);

        var authState = new TraktAuthState(
            TraktAuthConnectionStatus.RequiresReconnect, false, true, "acct-slice3", null);
        using var service = new TraktSyncService(
            new StubAuthService(authState),
            new StubTraktClient("acct-slice3"),
            new TraktCacheRepository(_connectionString),
            new TraktAuthConfig("client-slice3", "https://localhost/cb"),
            settings,
            new FixedTimeProvider(Now),
            personalLibraryRepository: _personal);

        // Limit-blocked load happens in the ctor; pending load on enqueue.
        var pushed = await service.PushMovieFavoriteAsync(694, isFavorite: true);

        Assert.False(pushed);
        Assert.Equal(corruptPending, settings.Get("trakt_pending_favorite_actions_corrupt_backup"));
        Assert.Equal(corruptBlocked, settings.Get("trakt_favorites_limit_blocked_corrupt_backup"));
        // The new action was still queued (main key rewritten, backup preserved).
        Assert.Contains("694", settings.Get("trakt_pending_favorite_actions") ?? string.Empty);
    }

    // ------------------------------------------------------------- C-M3/C-L2

    [Fact]
    public async Task Hydrator_AutoDrainOnEnqueue_DrainsWithoutExplicitTrigger()
    {
        var hydrated = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var hydrator = new CloudMetadataHydrator(
            hydrateMovieAsync: (id, _) =>
            {
                hydrated.TrySetResult(id);
                return Task.FromResult(true);
            },
            hydrateShowAsync: (_, _) => Task.FromResult(true),
            autoDrainOnEnqueue: true);

        hydrator.Enqueue(isShow: false, 42);

        Assert.Equal(42, await hydrated.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Hydrator_CancelledInFlightItem_IsRequeuedForLaterDrain()
    {
        using var cts = new CancellationTokenSource();
        var calls = 0;
        using var hydrator = new CloudMetadataHydrator(
            hydrateMovieAsync: (id, ct) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    cts.Cancel();
                    ct.ThrowIfCancellationRequested();
                }
                return Task.FromResult(true);
            },
            hydrateShowAsync: (_, _) => Task.FromResult(true),
            maxConcurrency: 1);

        hydrator.Enqueue(isShow: false, 1);
        hydrator.Enqueue(isShow: false, 2);
        await hydrator.DrainAsync(cts.Token);

        // Item 1 was cancelled in flight and requeued; item 2 never started.
        Assert.Equal(2, hydrator.PendingCount);

        await hydrator.DrainAsync();
        Assert.Equal(0, hydrator.PendingCount);
        Assert.Equal(3, calls);
    }

    // ------------------------------------------------------------------ C-M4

    [Fact]
    public async Task TmdbClient_RetryAfterBeyondCap_DoesNotRetryEarly()
    {
        var calls = 0;
        var handler = new StubHttpHandler(_ =>
        {
            Interlocked.Increment(ref calls);
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter =
                new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
            return response;
        });
        using var client = new TmdbClient(() => "token", new HttpClient(handler));

        var error = await Assert.ThrowsAsync<MetadataServiceException>(
            () => client.SearchMoviesAsync(new MovieSearchQuery("x")));

        Assert.Equal(MetadataFailureKind.RateLimited, error.Kind);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task TmdbClient_RateLimitRetriesExhausted_ThrowsRateLimited()
    {
        var calls = 0;
        var handler = new StubHttpHandler(_ =>
        {
            Interlocked.Increment(ref calls);
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter =
                new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
            return response;
        });
        using var client = new TmdbClient(() => "token", new HttpClient(handler));

        var error = await Assert.ThrowsAsync<MetadataServiceException>(
            () => client.SearchMoviesAsync(new MovieSearchQuery("x")));

        Assert.Equal(MetadataFailureKind.RateLimited, error.Kind);
        Assert.Equal(3, calls);
    }

    // ------------------------------------------------------------------ C-M5

    [Fact]
    public async Task ExternalCsv_AmbiguousDuplicateTitle_IsUnmatchedAndCreatesNoCloudCard()
    {
        using (var uow = _uowFactory.Begin())
        {
            foreach (var externalId in new[] { "603", "604" })
            {
                uow.Movies.Create(new MovieCatalogData(
                    provider: "tmdb", externalId: externalId, title: "The Matrix", originalTitle: null,
                    year: 1999, overview: null, genres: ImmutableArray<string>.Empty,
                    runtimeMinutes: 136, rating: null, posterReference: null,
                    metadataStatus: MetadataStatus.Ready), Now);
            }
            uow.Commit();
        }

        var provider = new StubMetadataProvider { IsConfigured = true };
        var service = CreateCsvService(provider);
        var summary = await service.ImportFromTextAsync(
            "Name,Year,Rating\nThe Matrix,1999,4.5\n",
            new ExternalCsvImportOptions(TargetListName: "Letterboxd", AddToWatchlist: true));

        Assert.Equal(1, summary.Unmatched);
        Assert.Equal(0, summary.Matched);
        Assert.Equal(0, provider.SearchCalls);
        Assert.Empty(_personal.GetPersonalRatingsByKind("MOVIE"));
        using var read = _uowFactory.BeginReadOnly();
        Assert.Equal(2, read.Movies.ListAllIncludingCloud().Count);
    }

    // ------------------------------------------------------------------ C-M6

    [Fact]
    public void ExternalCsv_WatchlistWriteFails_RatingAndListStillApply()
    {
        int movieId;
        using (var uow = _uowFactory.Begin())
        {
            var movie = uow.Movies.Create(new MovieCatalogData(
                provider: "tmdb", externalId: "603", title: "The Matrix", originalTitle: null,
                year: 1999, overview: null, genres: ImmutableArray<string>.Empty,
                runtimeMinutes: 136, rating: null, posterReference: null,
                metadataStatus: MetadataStatus.Ready), Now);
            movieId = movie.Id;
            uow.Commit();
        }

        var throwingPersonal = ThrowingWatchlistProxy.Wrap(_personal);
        var service = CreateCsvService(new StubMetadataProvider(), personal: throwingPersonal);
        var summary = service.ImportFromText(
            "Name,Year,Rating\nThe Matrix,1999,4.5\n",
            new ExternalCsvImportOptions(TargetListName: "Letterboxd", AddToWatchlist: true));

        Assert.Equal(1, summary.Matched);
        Assert.Equal(1, summary.Imported);
        Assert.Equal(9, _personal.GetPersonalRatingsByKind("MOVIE")[movieId]);
        var list = Assert.Single(_personal.ListCustomLists());
        Assert.Single(_personal.ListCustomListItems(list.Id));
    }

    // ------------------------------------------------- ExternalCsv cloud UoW

    [Fact]
    public async Task ExternalCsv_CloudCardCreatedThroughUnitOfWork_IsCloudOnly()
    {
        var provider = new StubMetadataProvider
        {
            IsConfigured = true,
            MovieCandidates =
            [
                new MovieCandidate("TMDB", "603", "The Matrix", null, 1999, "Overview", 8.7, "/p.jpg")
            ],
            MovieToReturn = new MovieMetadata(
                "TMDB", "603", "The Matrix", null, 1999, "Overview",
                ImmutableArray<string>.Empty, 136, 8.7, "/p.jpg"),
        };
        var service = CreateCsvService(provider, withUnitOfWork: true);

        var summary = await service.ImportFromTextAsync(
            "Name,Year,Rating\nThe Matrix,1999,4.5\n",
            new ExternalCsvImportOptions(TargetListName: "Letterboxd"));

        Assert.Equal(1, summary.Imported);
        using var read = _uowFactory.BeginReadOnly();
        Assert.Empty(read.Movies.ListAll());
        var cloud = Assert.Single(read.Movies.ListAllIncludingCloud());
        Assert.Equal("603", cloud.ExternalId);
    }

    private readonly List<SqliteConnection> _openConnections = [];

    private ExternalCsvListImportService CreateCsvService(
        StubMetadataProvider provider,
        bool withUnitOfWork = false,
        IPersonalLibraryRepository? personal = null)
    {
        var connection = SqliteConnections.Open(_connectionString);
        _openConnections.Add(connection);
        return new ExternalCsvListImportService(
            new MovieRepository(connection),
            new TvShowRepository(connection),
            personal ?? _personal,
            new ShowPersonalLibraryRepository(_connectionString),
            clock: () => Now,
            metadataProvider: provider,
            catalogUnitOfWorkFactory: withUnitOfWork ? _uowFactory : null);
    }

    // ------------------------------------------------------------------ fakes

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class MemorySettingsRepository : ISettingsRepository
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        public string? Get(string key) => _values.TryGetValue(key, out var value) ? value : null;
        public void Set(string key, string value, DateTimeOffset updatedAt) => _values[key] = value;
        public void Delete(string key) => _values.Remove(key);
    }

    private sealed class StubAuthService(TraktAuthState state) : ITraktAuthService
    {
        public TraktAuthState GetAuthState() => state;
        public Task<TraktDeviceCode> BeginDeviceAuthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new TraktDeviceCode("dev", "usr", "https://trakt.tv/activate", 600, 5, Now));
        public Task<TraktAuthState> CompleteDeviceAuthAsync(TraktDeviceCode deviceCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(state);
        public Task<string> GetAccessTokenAsync(bool forceRefresh = false, string? rejectedAccessToken = null, CancellationToken cancellationToken = default) =>
            Task.FromResult("token-1");
        public Task RejectAccessTokenAsync(string rejectedAccessToken, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> RecordVerifiedAccountAsync(string accountId, string expectedAccessToken, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private sealed class StubTraktClient(string accountId) : TraktListWriterDataClientStubBase
    {
        public string AddToListResponseJson { get; set; } = "{}";
        public string UserListsJson { get; set; } = "[]";

        // Recorded calls (audit 2026-12-30 H1): tests assert the sync/drain
        // actually reached the network seam instead of bailing early.
        public int GetAccountCalls { get; private set; }
        public List<TraktResourceType> GetResourceCalls { get; } = [];
        public List<(long? ListId, long TmdbId)> AddMovieToListCalls { get; } = [];
        public List<(long? ListId, long TmdbId)> RemoveMovieFromListCalls { get; } = [];

        public override Task<JsonElement> GetAccountAsync(string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            GetAccountCalls++;
            using var doc = JsonDocument.Parse(
                "{\"user\":{\"ids\":{\"uuid\":\"" + accountId + "\",\"slug\":\"" + accountId
                + "\"},\"username\":\"" + accountId + "\"}}");
            return Task.FromResult(doc.RootElement.Clone());
        }

        public override Task<JsonElement> GetResourceAsync(TraktResourceSpec spec, string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            GetResourceCalls.Add(spec.ResourceType);
            using var doc = JsonDocument.Parse(
                spec.ResourceType == TraktResourceType.UserLists ? UserListsJson : "[]");
            return Task.FromResult(doc.RootElement.Clone());
        }

        public override Task<JsonElement> AddMovieToListAsync(long? listId, long tmdbId, string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            AddMovieToListCalls.Add((listId, tmdbId));
            using var doc = JsonDocument.Parse(AddToListResponseJson);
            return Task.FromResult(doc.RootElement.Clone());
        }

        public override Task<JsonElement> RemoveMovieFromListAsync(long? listId, long tmdbId, string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            RemoveMovieFromListCalls.Add((listId, tmdbId));
            using var doc = JsonDocument.Parse("{}");
            return Task.FromResult(doc.RootElement.Clone());
        }
    }

    private sealed class StubMetadataProvider : IMetadataProvider
    {
        public string ProviderName => "TMDB";
        public bool IsConfigured { get; set; }
        public int SearchCalls { get; private set; }
        public IReadOnlyList<MovieCandidate> MovieCandidates { get; set; } = [];
        public MovieMetadata? MovieToReturn { get; set; }
        public TvShowMetadata? TvShowToReturn { get; set; }

        public IReadOnlyList<MovieCandidate> Search(MovieSearchQuery query) => MovieCandidates;

        public Task<IReadOnlyList<MovieCandidate>> SearchMoviesAsync(MovieSearchQuery query, CancellationToken cancellationToken = default)
        {
            SearchCalls++;
            return Task.FromResult(MovieCandidates);
        }

        public MovieMetadata? GetMovie(string externalId) => MovieToReturn;

        public Task<MovieMetadata?> GetMovieAsync(string externalId, CancellationToken cancellationToken = default) =>
            Task.FromResult(MovieToReturn);

        public Task<TvShowMetadata?> GetTvShowAsync(string externalId, CancellationToken cancellationToken = default) =>
            Task.FromResult(TvShowToReturn);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    /// <summary>
    /// Delegates to the real repository except AddToWatchlist, which always fails.
    /// Public because DispatchProxy generates a subclass in a dynamic assembly.
    /// </summary>
    public class ThrowingWatchlistProxy : DispatchProxy
    {
        private IPersonalLibraryRepository _inner = null!;

        public static IPersonalLibraryRepository Wrap(IPersonalLibraryRepository inner)
        {
            var proxy = Create<IPersonalLibraryRepository, ThrowingWatchlistProxy>();
            ((ThrowingWatchlistProxy)(object)proxy)._inner = inner;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null) throw new InvalidOperationException("No target method.");
            if (targetMethod.Name == nameof(IPersonalLibraryRepository.AddToWatchlist))
            {
                throw new InvalidOperationException("Simulated watchlist write failure.");
            }
            try
            {
                return targetMethod.Invoke(_inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                throw ex.InnerException;
            }
        }
    }
}
