using System.Net;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Trakt;
using TBDMovies.Domain.Core.Operations;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Personal;
using TBDMovies.Domain.Library.Shows;
using TBDMovies.Domain.Metadata.Contracts;
using TBDMovies.Infrastructure.Persistence;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using TBDMovies.Infrastructure.Trakt;
using Xunit;

namespace TBDMovies.Tests.Infrastructure;

/// <summary>
/// 2026-12-29 slice A (Infrastructure: Trakt data client + SQLite
/// repositories). See AUDIT_2026-12-29_SLICE_A_INFRA.md.
/// </summary>
public sealed class Audit20261229SliceATests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"tbdmovies_sliceA_20261229_{Guid.NewGuid():N}");
    private readonly string _cs;

    public Audit20261229SliceATests()
    {
        Directory.CreateDirectory(_dir);
        _cs = $"Data Source={Path.Combine(_dir, "library.db")}";
        new DatabaseMigrator(_cs).Migrate();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        SqliteConnections.ClearWalCache();
        try { Directory.Delete(_dir, true); } catch { }
    }

    // ---- Trakt history write accounting (High) ---------------------------

    private static TraktDataClient ClientReturning(string body, HttpStatusCode status = HttpStatusCode.Created)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent(body)
        });
        return new TraktDataClient(new HttpClient(handler));
    }

    private static TraktSyncHistoryPayload OneMovie() => new(
        Movies: [new TraktSyncMovieItem(Ids: new TraktSyncIds(Tmdb: 550), WatchedAt: Now)]);

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"added":{"movies":0,"episodes":0}}""")]
    [InlineData("""{"added":{"movies":1},"not_found":"oops"}""")]
    [InlineData("""{"added":{"movies":1},"not_found":{"movies":{}}}""")]
    public async Task HistoryAdd_UnaccountedOrMalformedBody_ThrowsInvalidResponse(string body)
    {
        using var client = ClientReturning(body);
        var ex = await Assert.ThrowsAsync<TraktClientException>(
            () => client.AddHistoryAsync(OneMovie(), "cid", "tok"));
        Assert.Equal(TraktFailureKind.InvalidResponse, ex.FailureKind);
    }

    [Fact]
    public async Task HistoryAdd_NotFoundOnly_PassesValidationForCallerToSurface()
    {
        using var client = ClientReturning(
            """{"added":{"movies":0},"not_found":{"movies":[{"ids":{"tmdb":550}}]}}""");
        var result = await client.AddHistoryAsync(OneMovie(), "cid", "tok");
        Assert.True(result.TryGetProperty("not_found", out _));
    }

    [Fact]
    public async Task HistoryRemove_ZeroDeleted_IsSuccess_EmptyObjectThrows()
    {
        using var ok = ClientReturning("""{"deleted":{"movies":0,"episodes":0}}""", HttpStatusCode.OK);
        await ok.RemoveHistoryAsync(OneMovie(), "cid", "tok");

        using var bad = ClientReturning("{}", HttpStatusCode.OK);
        await Assert.ThrowsAsync<TraktClientException>(
            () => bad.RemoveHistoryAsync(OneMovie(), "cid", "tok"));
    }

    // ---- Unpaginated snapshot ambiguity ----------------------------------

    [Fact]
    public async Task GetResource_UnpaginatedExactlyLimit_ProbesWithLimitPlusOne()
    {
        // Audit 2026-12-31 A-S2 probe semantics (review MUST-FIX 1): exactly
        // the limit with no pagination headers is ambiguous, so the client
        // probes once with limit+1. Probe returning at most the limit proves
        // the dataset really has exactly that many items (accepted); probe
        // returning limit+1 proves truncation (still fails closed). One less
        // than the limit needs no probe at all.
        static string Items(int count) =>
            "[" + string.Join(",", Enumerable.Range(0, count).Select(i => $"{{\"n\":{i}}}")) + "]";

        var limit = TraktDataConfig.DefaultPaginationLimit;

        // Complete dataset of exactly the limit: probe also returns the limit.
        var completeRequests = new List<string>();
        using (var complete = new TraktDataClient(new HttpClient(new StubHandler(request =>
        {
            completeRequests.Add(request.RequestUri!.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Items(limit))
            };
        }))))
        {
            var result = await complete.GetResourceAsync(
                TraktResourceSpec.FavoriteMovies(), "cid", "tok");
            Assert.Equal(limit, result.GetArrayLength());
        }
        Assert.Equal(2, completeRequests.Count);
        Assert.Contains($"limit={limit}", completeRequests[0]);
        Assert.DoesNotContain($"limit={limit + 1}", completeRequests[0]);
        Assert.Contains($"limit={limit + 1}", completeRequests[1]);

        // Truncated dataset: probe returns limit+1, so completeness cannot
        // be verified and the snapshot must still fail closed.
        var truncatedRequests = new List<string>();
        using (var truncated = new TraktDataClient(new HttpClient(new StubHandler(request =>
        {
            truncatedRequests.Add(request.RequestUri!.ToString());
            var isProbe = request.RequestUri!.Query.Contains($"limit={limit + 1}");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Items(isProbe ? limit + 1 : limit))
            };
        }))))
        {
            var ex = await Assert.ThrowsAsync<TraktClientException>(
                () => truncated.GetResourceAsync(TraktResourceSpec.FavoriteMovies(), "cid", "tok"));
            Assert.Equal(TraktFailureKind.InvalidResponse, ex.FailureKind);
        }
        Assert.Equal(2, truncatedRequests.Count);
        Assert.Contains($"limit={limit + 1}", truncatedRequests[1]);

        // One less than the limit is unambiguously complete: no probe.
        var underRequests = 0;
        using var under = new TraktDataClient(new HttpClient(new StubHandler(_ =>
        {
            underRequests++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Items(limit - 1))
            };
        })));
        var underResult = await under.GetResourceAsync(
            TraktResourceSpec.FavoriteMovies(), "cid", "tok");
        Assert.Equal(limit - 1, underResult.GetArrayLength());
        Assert.Equal(1, underRequests);
    }

    // ---- Create-list validation + malformed not_found + kind switch ------

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"name":"x","ids":{"slug":"x"}}""")]
    [InlineData("")]
    public async Task CreateCustomList_MissingTraktId_ThrowsInvalidResponse(string body)
    {
        using var client = ClientReturning(body);
        var ex = await Assert.ThrowsAsync<TraktClientException>(
            () => client.CreateCustomListAsync("x", null, "private", "cid", "tok"));
        Assert.Equal(TraktFailureKind.InvalidResponse, ex.FailureKind);
    }

    [Fact]
    public async Task CreateCustomList_WithTraktId_Succeeds()
    {
        using var client = ClientReturning("""{"name":"x","ids":{"trakt":42,"slug":"x"}}""");
        var result = await client.CreateCustomListAsync("x", null, "private", "cid", "tok");
        Assert.Equal(42, result.GetProperty("ids").GetProperty("trakt").GetInt64());
    }

    [Fact]
    public async Task FavoritesBatch_MalformedNotFound_IsFailureNotSuccess()
    {
        using var client = ClientReturning(
            """{"added":{"movies":1},"not_found":{"movies":"oops"}}""", HttpStatusCode.OK);
        var result = await client.AddFavoritesBatchAsync([550], null, "tok", "cid");
        Assert.False(result.Success);
    }

    [Fact]
    public async Task Favorite_EpisodeKind_FailsInsteadOfFavoritingMovie()
    {
        var calls = 0;
        var handler = new StubHandler(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"added":{"movies":1}}""")
            };
        });
        using var client = new TraktDataClient(new HttpClient(handler));
        var result = await client.AddFavoriteAsync(550, TraktMediaKind.Episode, "tok", "cid");
        Assert.False(result.Success);
        Assert.Equal(0, calls);

        var watchlist = await client.AddWatchlistAsync(550, TraktMediaKind.Season, "tok", "cid");
        Assert.False(watchlist.Success);
        Assert.Equal(0, calls);
    }

    // ---- Localized metadata clear / batch validation ----------------------

    [Fact]
    public void Localized_ClearForEntity_RemovesStaleText_BatchSkipsInvalidRecords()
    {
        var repo = new LocalizedMetadataRepository(_cs);
        repo.UpsertBilingual("movie", 7, "en",
            new LocalizedMetadataEntry("Old Title", "Old overview"),
            new LocalizedMetadataEntry("العنوان القديم", "نبذة قديمة"));
        Assert.NotNull(repo.GetOne("movie", 7, "ar"));

        repo.ClearForEntity("movie", 7);
        Assert.Null(repo.GetOne("movie", 7, "ar"));

        // One invalid record must not roll back the valid ones.
        repo.UpsertBatch(
        [
            new LocalizedMetadataRecord("bogus", 8, "en", "en", "Nope", null),
            new LocalizedMetadataRecord("movie", 8, "xx", "en", "Nope", null),
            new LocalizedMetadataRecord("movie", 8, "en", "en", "Good", null),
        ]);
        Assert.Equal("Good", repo.GetOne("movie", 8, "en")?.ActiveTitle);
    }

    [Fact]
    public void Localized_ClearForShow_RemovesShowSeasonEpisodeRows()
    {
        int showId, seasonId, episodeId;
        using (var connection = SqliteConnections.Open(_cs))
        {
            var show = new TvShowRepository(connection)
                .Create(new TvShowCatalogData("tmdb", "900", "Show", year: 2026), Now);
            showId = show.Id;
            var season = new TvSeasonRepository(connection).Create(showId, 1, "S1", null, Now);
            seasonId = season.Id;
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO tv_episodes (season_id, episode_number, created_at, updated_at)
                VALUES ($season, 1, $now, $now);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$season", seasonId);
            cmd.Parameters.AddWithValue("$now", Now.ToString("O"));
            episodeId = Convert.ToInt32(cmd.ExecuteScalar());
        }

        var repo = new LocalizedMetadataRepository(_cs);
        repo.UpsertBatch(
        [
            new LocalizedMetadataRecord("show", showId, "ar", "en", "مسلسل", null),
            new LocalizedMetadataRecord("season", seasonId, "ar", "en", "موسم", null),
            new LocalizedMetadataRecord("episode", episodeId, "ar", "en", "حلقة", null),
            new LocalizedMetadataRecord("movie", showId, "ar", "en", "فيلم", null),
        ]);

        repo.ClearForShow(showId);

        Assert.Null(repo.GetOne("show", showId, "ar"));
        Assert.Null(repo.GetOne("season", seasonId, "ar"));
        Assert.Null(repo.GetOne("episode", episodeId, "ar"));
        Assert.NotNull(repo.GetOne("movie", showId, "ar"));
    }

    // ---- FileOperationStore tolerance ------------------------------------

    [Fact]
    public void FileOperations_OneCorruptRow_DoesNotKillRecoveryList()
    {
        using (var connection = SqliteConnections.Open(_cs))
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO file_operations
                    (id, operation_type, source_path, destination_path, state,
                     source_dev, source_ino, created_at, updated_at)
                VALUES ('op-corrupt', 'MOVE', 'C:\a.mkv', 'C:\b.mkv', 'EXECUTING',
                        'not-a-number', 'also-bad', 'garbage', 'garbage'),
                       ('op-good', 'MOVE', 'C:\c.mkv', 'C:\d.mkv', 'PLANNED',
                        '123', '456', $now, $now);
                """;
            cmd.Parameters.AddWithValue("$now", Now.ToString("O"));
            cmd.ExecuteNonQuery();
        }

        var store = new FileOperationStore(_cs);
        var records = store.ListNonterminal();
        Assert.Equal(2, records.Count);
        var corrupt = records.Single(r => r.Id == "op-corrupt");
        Assert.Null(corrupt.SourceDev);
        Assert.Null(corrupt.SourceIno);
        Assert.Equal(DateTimeOffset.MinValue, corrupt.CreatedAt);
        Assert.Equal(123UL, records.Single(r => r.Id == "op-good").SourceDev);
    }

    [Fact]
    public void FileOperations_CommitVerified_RelativeDestination_GoesToRecoveryNotWedge()
    {
        int mediaFileId;
        using (var connection = SqliteConnections.Open(_cs))
        {
            mediaFileId = new MediaFileRepository(connection).Add(
                new TBDMovies.Domain.Library.Movies.VerifiedMediaFileFacts(
                    Path.Combine(_dir, "movie.mkv"), 100, ".mkv", null, null, null, Now)).Id;
        }

        // Legacy journal row inserted directly: FileOperationPlan itself
        // rejects relative destinations today, but old rows can carry one.
        using (var connection = SqliteConnections.Open(_cs))
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO file_operations
                    (id, operation_type, source_path, destination_path, state,
                     media_file_id, created_at, updated_at)
                VALUES ('op-rel-dest', 'MOVE', $source, 'relative\dest.mkv',
                        'FS_VERIFIED', $media, $now, $now);
                """;
            cmd.Parameters.AddWithValue("$source", Path.Combine(_dir, "movie.mkv"));
            cmd.Parameters.AddWithValue("$media", mediaFileId);
            cmd.Parameters.AddWithValue("$now", Now.ToString("O"));
            cmd.ExecuteNonQuery();
        }

        var store = new FileOperationStore(_cs, () => Now);

        Assert.Throws<InvalidOperationException>(() => store.CommitVerified("op-rel-dest"));
        var record = store.GetById("op-rel-dest");
        Assert.Equal(OperationState.RecoveryRequired, record!.State);
        Assert.Equal("CommitPathInvalid", record.ErrorCode);
    }

    // ---- Show watch-later stamp + external-id trim -----------------------

    [Fact]
    public void ShowWatchLater_ReassertPreservesOriginalAddedStamp()
    {
        int showId;
        using (var connection = SqliteConnections.Open(_cs))
        {
            showId = new TvShowRepository(connection)
                .Create(new TvShowCatalogData("tmdb", "901", "Show", year: 2026), Now).Id;
            // Trimmed lookup finds the show (L6).
            Assert.NotNull(new TvShowRepository(connection).GetByExternalId(" tmdb ", " 901 "));
        }

        var repo = new ShowPersonalLibraryRepository(_cs);
        repo.SetWatchLater(showId, true, Now);
        repo.SetWatchLater(showId, true, Now.AddDays(30));

        using var read = SqliteConnections.Open(_cs);
        using var cmd = read.CreateCommand();
        cmd.CommandText = "SELECT watch_later_added_at FROM tv_show_personal_state WHERE show_id = $id;";
        cmd.Parameters.AddWithValue("$id", showId);
        Assert.Equal(Now.ToString("O"), (string?)cmd.ExecuteScalar());
    }

    // ---- Trakt cache tolerance / monotonic / scalar ----------------------

    [Fact]
    public void TraktCache_CorruptTimestampDegrades_MonotonicGuard_ScalarRejected()
    {
        var repo = new TraktCacheRepository(_cs);
        repo.SaveComplete("acc", "lists", """[{"id":1}]""", Now);

        // Out-of-order older write must not regress the snapshot.
        repo.SaveComplete("acc", "lists", """[{"id":2}]""", Now.AddHours(-1));
        Assert.Contains("\"id\":1", repo.Get("acc", "lists")!.PayloadJson);

        // Scalar payloads are rejected and keep the good snapshot.
        Assert.Throws<ArgumentException>(() => repo.SaveComplete("acc", "lists", "42", Now.AddHours(1)));
        Assert.Throws<ArgumentException>(() => repo.SaveComplete("acc", "lists", "null", Now.AddHours(1)));

        // Corrupt timestamps degrade the row instead of throwing.
        using (var connection = SqliteConnections.Open(_cs))
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "UPDATE trakt_resource_cache SET succeeded_at = 'junk', attempted_at = 'junk';";
            cmd.ExecuteNonQuery();
        }
        var entry = repo.Get("acc", "lists");
        Assert.NotNull(entry);
        Assert.Null(entry!.SucceededAt);
        Assert.Equal(DateTimeOffset.MinValue, entry.AttemptedAt);
        Assert.Single(repo.List("acc"));

        // A save after corruption must land, not be silently swallowed by
        // the monotonic guard comparing against the corrupt stamp.
        repo.SaveComplete("acc", "lists", """[{"id":3}]""", Now.AddHours(2));
        var recovered = repo.Get("acc", "lists");
        Assert.Contains("\"id\":3", recovered!.PayloadJson);
        Assert.Equal(Now.AddHours(2), recovered.AttemptedAt);
    }


    // ---- PersonalLibrary: episode/show watch guards (H1/H2) --------------

    private (int ShowId, int SeasonId) SeedShow(string externalId)
    {
        using var connection = SqliteConnections.Open(_cs);
        var show = new TvShowRepository(connection)
            .Create(new TvShowCatalogData("tmdb", externalId, "Show " + externalId, year: 2026), Now);
        var season = new TvSeasonRepository(connection).Create(show.Id, 1, "S1", null, Now);
        return (show.Id, season.Id);
    }

    private int SeedEpisode(int seasonId, int number, string? airDate)
    {
        using var connection = SqliteConnections.Open(_cs);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO tv_episodes (season_id, episode_number, air_date, created_at, updated_at)
            VALUES ($season, $number, $air, $now, $now);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$season", seasonId);
        cmd.Parameters.AddWithValue("$number", number);
        cmd.Parameters.AddWithValue("$air", (object?)airDate ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$now", Now.ToString("O"));
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private long ScalarLong(string sql)
    {
        using var connection = SqliteConnections.Open(_cs);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private void Exec(string sql)
    {
        using var connection = SqliteConnections.Open(_cs);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void EpisodeWatch_HistoricalImport_KeepsActiveViewing_DuplicateAndFutureGuarded()
    {
        var (_, seasonId) = SeedShow("910");
        var episodeId = SeedEpisode(seasonId, 1, "2020-01-01");
        Exec($"""
            INSERT INTO active_viewings (media_kind, episode_id, title_snapshot, path, started_at)
            VALUES ('EPISODE', {episodeId}, 'Show', 'C:\\ep.mkv', '{Now:o}');
            """);

        var repo = new PersonalLibraryRepository(_cs);
        // Historical (Trakt-imported) watch must not wipe Continue Watching.
        var entry = repo.AddEpisodeWatchEvent(episodeId, Now.AddYears(-3), Now);
        Assert.Equal(1, ScalarLong("SELECT COUNT(*) FROM active_viewings;"));

        // Same instant again: idempotent, no duplicate event.
        var again = repo.AddEpisodeWatchEvent(episodeId, Now.AddYears(-3), Now);
        Assert.Equal(entry.Id, again.Id);
        Assert.Equal(1, ScalarLong("SELECT COUNT(*) FROM watch_events;"));

        // Future watch rejected.
        Assert.Throws<ArgumentOutOfRangeException>(
            () => repo.AddEpisodeWatchEvent(episodeId, Now.AddDays(1), Now));

        // Current watch clears the active viewing.
        repo.AddEpisodeWatchEvent(episodeId, Now, Now);
        Assert.Equal(0, ScalarLong("SELECT COUNT(*) FROM active_viewings;"));
    }

    [Fact]
    public void ShowWatch_SkipsUnairedAndUnownedSpecials_SeasonWatchSkipsUnaired()
    {
        var (showId, seasonId) = SeedShow("911");
        SeedEpisode(seasonId, 1, "2020-01-01");           // aired
        SeedEpisode(seasonId, 2, "2999-01-01");           // unaired
        int specialsSeasonId;
        using (var connection = SqliteConnections.Open(_cs))
        {
            specialsSeasonId = new TvSeasonRepository(connection).Create(showId, 0, "Specials", null, Now).Id;
        }
        SeedEpisode(specialsSeasonId, 1, "2020-01-01");   // aired special, not owned

        var repo = new PersonalLibraryRepository(_cs);
        Assert.Equal(1, repo.AddShowWatchEvents(showId, Now, Now));
        Assert.Equal(1, ScalarLong("SELECT COUNT(*) FROM watch_events;"));

        // Explicit season marking includes aired specials, still not unaired.
        Assert.Equal(1, repo.AddSeasonWatchEvents(showId, 0, Now, Now));
        Assert.Equal(0, repo.AddSeasonWatchEvents(showId, 1, Now, Now));
        Assert.Throws<KeyNotFoundException>(() => repo.AddShowWatchEvents(999999, Now, Now));
    }

    // ---- PersonalLibrary: custom-list duplicate editions (H3/H4) ---------

    private int SeedMovie(string externalId, string title)
    {
        using var connection = SqliteConnections.Open(_cs);
        return new MovieRepository(connection).Create(new MovieCatalogData(
            provider: "tmdb", externalId: externalId, title: title, originalTitle: null, year: 2026,
            overview: null, genres: ["Drama"], runtimeMinutes: 100, rating: null,
            posterReference: null, metadataStatus: MetadataStatus.Ready), Now).Id;
    }

    [Fact]
    public void CustomList_DuplicateEditions_DoNotPoisonSync_ReaddQueuesPending()
    {
        var repo = new PersonalLibraryRepository(_cs);
        var listId = repo.CreateCustomList("Editions", Now);
        repo.LinkTraktCustomList(listId, 777001, "editions", Now);
        // Two catalog editions of one TMDB title (provider case variants slip
        // past UNIQUE(provider, external_id), which is binary-collated).
        var editionA = SeedMovie("550", "Fight Club 1080p");
        int editionB;
        using (var connection = SqliteConnections.Open(_cs))
        {
            editionB = new MovieRepository(connection).Create(new MovieCatalogData(
                provider: "TMDB", externalId: "550", title: "Fight Club 4K", originalTitle: null, year: 2026,
                overview: null, genres: ["Drama"], runtimeMinutes: 100, rating: null,
                posterReference: null, metadataStatus: MetadataStatus.Ready), Now).Id;
        }

        // Edition A member carries tmdb_id; edition B member predates its
        // match (tmdb_id NULL). Setting B's tmdb_id used to violate
        // ux_custom_list_members_tmdb and poison every sync (H3).
        Exec($"""
            INSERT INTO custom_list_members (list_id, media_kind, movie_id, tmdb_id, added_at)
            VALUES ({listId}, 'MOVIE', {editionA}, 550, '{Now:o}'),
                   ({listId}, 'MOVIE', {editionB}, NULL, '{Now:o}');
            """);
        repo.UpsertLocalMediaInCustomList(listId, CustomListMediaKind.Movie, editionB, 550, Now);
        repo.DeduplicateCustomListMembers();
        Assert.Equal(1, ScalarLong(
            $"SELECT COUNT(*) FROM custom_list_members WHERE list_id = {listId} AND tmdb_id = 550;"));

        // Explicit re-add queues a pending ADD (H4), deduped on repeat.
        Exec("DELETE FROM custom_list_pending_actions WHERE action_type = 'ADD';");
        repo.AddMovieToCustomList(listId, editionB, Now);
        repo.AddMovieToCustomList(listId, editionB, Now);
        Assert.Equal(1, ScalarLong(
            "SELECT COUNT(*) FROM custom_list_pending_actions WHERE action_type = 'ADD' AND tmdb_id = 550;"));

        // Removing a non-member queues no stale REMOVE (M8).
        var other = SeedMovie("551", "Other");
        repo.RemoveMovieFromCustomList(listId, other);
        Assert.Equal(0, ScalarLong(
            "SELECT COUNT(*) FROM custom_list_pending_actions WHERE action_type = 'REMOVE';"));
    }

    [Fact]
    public void LinkTraktCustomList_DuplicateLinkAndInvalidId_Rejected()
    {
        var repo = new PersonalLibraryRepository(_cs);
        var a = repo.CreateCustomList("A", Now);
        var b = repo.CreateCustomList("B", Now);
        repo.LinkTraktCustomList(a, 777002, "a", Now);
        Assert.Throws<InvalidOperationException>(() => repo.LinkTraktCustomList(b, 777002, "b", Now));
        Assert.Throws<ArgumentOutOfRangeException>(() => repo.LinkTraktCustomList(b, 0, "b", Now));
        Assert.Throws<KeyNotFoundException>(() => repo.LinkTraktCustomList(999999, 777003, "x", Now));
    }

    // ---- PersonalLibrary: pending queue + playback progress --------------

    [Fact]
    public void EnqueuePendingAction_ValidatesAndOrdersAfterLatest()
    {
        var repo = new PersonalLibraryRepository(_cs);
        var listId = repo.CreateCustomList("Queue", Now);
        Assert.Throws<ArgumentOutOfRangeException>(
            () => repo.EnqueuePendingAction(listId, CustomListMediaKind.Movie, 550, "BOGUS", Now));

        repo.EnqueuePendingAction(listId, CustomListMediaKind.Movie, 550, "REMOVE", Now);
        // Earlier caller timestamp must still order after the REMOVE.
        repo.EnqueuePendingAction(listId, CustomListMediaKind.Movie, 550, "ADD", Now.AddHours(-2));
        var actions = repo.ListPendingActions(listId)
            .Where(a => a.ActionType is "ADD" or "REMOVE").ToList();
        Assert.Equal(["REMOVE", "ADD"], actions.Select(a => a.ActionType).ToArray());
        Assert.True(actions[1].CreatedAt > actions[0].CreatedAt);
    }

    [Fact]
    public void SavePlaybackProgress_StaleFileIsNoOp_CorruptTimestampOverwritable()
    {
        var repo = new PersonalLibraryRepository(_cs);
        // Stale/deleted media file: clean no-op instead of FK crash.
        repo.SavePlaybackProgress(999999, 120, 3600, Now);
        Assert.Equal(0, ScalarLong("SELECT COUNT(*) FROM playback_progress;"));

        int mediaFileId;
        using (var connection = SqliteConnections.Open(_cs))
        {
            mediaFileId = new MediaFileRepository(connection).Add(
                new VerifiedMediaFileFacts(Path.Combine(_dir, "p.mkv"), 100, ".mkv", null, null, null, Now)).Id;
        }
        repo.SavePlaybackProgress(mediaFileId, 100, 3600, Now);
        Exec("UPDATE playback_progress SET last_watched_at = 'junk';");
        repo.SavePlaybackProgress(mediaFileId, 200, 3600, Now.AddMinutes(1));
        Assert.Equal(200, ScalarLong("SELECT CAST(position_seconds AS INTEGER) FROM playback_progress;"));
    }

    [Fact]
    public void MarkMovieWatched_ClearsResumePoint()
    {
        var repo = new PersonalLibraryRepository(_cs);
        var movieId = SeedMovie("552", "Resume");
        int mediaFileId;
        using (var connection = SqliteConnections.Open(_cs))
        {
            mediaFileId = new MediaFileRepository(connection).Add(
                new VerifiedMediaFileFacts(Path.Combine(_dir, "r.mkv"), 100, ".mkv", null, null, null, Now),
                movieId).Id;
        }
        repo.SavePlaybackProgress(mediaFileId, 1800, 3600, Now.AddHours(-1));
        repo.AddWatchEvent(movieId, Now, Now);
        Assert.Equal(0, ScalarLong("SELECT COUNT(*) FROM playback_progress;"));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
