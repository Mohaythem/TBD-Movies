using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Trakt;
using TBDMovies.Domain.Library.Personal;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Xunit;

namespace TBDMovies.Tests.Application;

/// <summary>
/// Discriminating regression tests for Phase 1 Trakt sync data-loss and sync-reversal fixes:
/// C1 (unlinked custom list survival), C2 (offline custom-list ADD/REMOVE survival),
/// H1 (offline unwatched non-resurrection), H2 (compaction trailing REMOVE replay),
/// and H5 (single post-drain watchlist fetch).
/// </summary>
public sealed class TraktPhase1SyncRegressionTests : IDisposable
{
    private const string AccountId = "acct-phase1";
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    private readonly string _tempDir;
    private readonly string _connectionString;
    private readonly PersonalLibraryRepository _personalRepo;
    private readonly TraktCacheRepository _cacheRepo;
    private readonly SettingsRepository _settingsRepo;

    public TraktPhase1SyncRegressionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"tbd_trakt_p1_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "library.db");
        _connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString();
        new DatabaseMigrator(_connectionString).Migrate();

        _personalRepo = new PersonalLibraryRepository(_connectionString);
        _cacheRepo = new TraktCacheRepository(_connectionString);
        _settingsRepo = new SettingsRepository(_connectionString);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup
        }
    }

    [Fact]
    public async Task C1_SyncAsync_PreservesNewlyCreatedUnlinkedCustomList_AlongsideExistingLists()
    {
        // Seed local movies (multi-item collection) so local custom list has a real member with TMDB ID
        SeedMovie(1, "Fight Club", 1999, tmdbId: 550);
        SeedMovie(2, "The Matrix", 1999, tmdbId: 603);

        // Pre-existing linked list that still exists on Trakt
        _personalRepo.UpsertTraktCustomList("Remote Existing A", traktListId: 1001, traktSlug: "remote-existing-a", FixedNow);

        // Pre-existing linked list that was genuinely deleted on Trakt (discriminating negative control)
        _personalRepo.UpsertTraktCustomList("Deleted On Trakt", traktListId: 9999, traktSlug: "deleted-on-trakt", FixedNow);

        // Newly created unlinked local custom list with a local movie member
        var newLocalListId = _personalRepo.CreateCustomList("My New Local List", FixedNow);
        _personalRepo.UpsertLocalMediaInCustomList(newLocalListId, CustomListMediaKind.Movie, localId: 1, tmdbId: 550, FixedNow);
        _personalRepo.EnqueuePendingAction(newLocalListId, null, null, "CREATE_LIST", FixedNow);

        var server = new StatefulTraktServerFake(AccountId);
        server.AddRemoteList(1001, "Remote Existing A", "remote-existing-a");
        server.AddRemoteList(1002, "Remote Existing B", "remote-existing-b");

        var snapshot = BuildSnapshot(
            movies: new[] { (1, 550), (2, 603) });

        using var service = CreateSyncService(server, snapshot);
        var result = await service.SyncAsync();

        Assert.True(result.Success);

        var lists = _personalRepo.ListCustomLists();
        var names = lists.Select(l => l.Name).ToHashSet(StringComparer.Ordinal);

        // Both existing remote lists and the newly created local list must survive
        Assert.Contains("Remote Existing A", names);
        Assert.Contains("Remote Existing B", names);
        Assert.Contains("My New Local List", names);

        // Genuinely remotely deleted list must still be cascade-deleted (discriminating check)
        Assert.DoesNotContain("Deleted On Trakt", names);

        // Newly created list must be linked to Trakt and keep its local member
        var created = Assert.Single(lists, l => l.Name == "My New Local List");
        Assert.True(created.TraktListId.HasValue && created.TraktListId.Value >= 5000);
        var members = _personalRepo.ListLocalMembersWithTmdb(created.Id);
        Assert.Contains(members, m => m.Kind == CustomListMediaKind.Movie && m.TmdbId == 550);
    }

    [Fact]
    public async Task C2_SyncAsync_DoesNotRevertReplayedOfflineCustomListAddAndRemoveActions()
    {
        // Multi-item setup covering all 4 states:
        // 101: already in list both locally and remotely (stays)
        // 102: added offline locally, pending ADD (must survive, NOT be pruned by stale cache)
        // 103: removed offline locally, pending REMOVE (must stay removed, NOT be re-upserted by stale cache)
        // 104: present remotely only, no pending action (must be synced downstream into local list)
        SeedMovie(1, "Movie Keep", 2020, tmdbId: 101);
        SeedMovie(2, "Movie Offline Add", 2021, tmdbId: 102);
        SeedMovie(3, "Movie Offline Remove", 2022, tmdbId: 103);
        SeedMovie(4, "Movie Remote Only", 2023, tmdbId: 104);

        var localListId = _personalRepo.UpsertTraktCustomList("Sci-Fi", traktListId: 2001, traktSlug: "sci-fi", FixedNow);
        _personalRepo.UpsertLocalMediaInCustomList(localListId, CustomListMediaKind.Movie, localId: 1, tmdbId: 101, FixedNow);
        _personalRepo.UpsertLocalMediaInCustomList(localListId, CustomListMediaKind.Movie, localId: 2, tmdbId: 102, FixedNow);

        _personalRepo.EnqueuePendingAction(localListId, CustomListMediaKind.Movie, 102, "ADD", FixedNow.AddMinutes(-2));
        _personalRepo.EnqueuePendingAction(localListId, CustomListMediaKind.Movie, 103, "REMOVE", FixedNow.AddMinutes(-1));

        var server = new StatefulTraktServerFake(AccountId);
        server.AddRemoteList(2001, "Sci-Fi", "sci-fi");
        server.AddRemoteListItem(2001, CustomListMediaKind.Movie, 101, "Movie Keep", 2020);
        server.AddRemoteListItem(2001, CustomListMediaKind.Movie, 103, "Movie Offline Remove", 2022);
        server.AddRemoteListItem(2001, CustomListMediaKind.Movie, 104, "Movie Remote Only", 2023);

        var snapshot = BuildSnapshot(
            movies: new[] { (1, 101), (2, 102), (3, 103), (4, 104) });

        using var service = CreateSyncService(server, snapshot);
        var result = await service.SyncAsync();

        Assert.True(result.Success);
        Assert.Empty(_personalRepo.ListPendingActions(localListId));

        var localTmdbIds = _personalRepo.ListLocalMembersWithTmdb(localListId)
            .Where(m => m.Kind == CustomListMediaKind.Movie)
            .Select(m => m.TmdbId)
            .ToHashSet();

        Assert.Contains(101, localTmdbIds);
        Assert.Contains(102, localTmdbIds);
        Assert.Contains(104, localTmdbIds);
        Assert.DoesNotContain(103, localTmdbIds);

        var remoteTmdbIds = server.GetRemoteListMovieTmdbIds(2001);
        Assert.Contains(101, remoteTmdbIds);
        Assert.Contains(102, remoteTmdbIds);
        Assert.Contains(104, remoteTmdbIds);
        Assert.DoesNotContain(103, remoteTmdbIds);
    }

    [Fact]
    public async Task H1_SyncAsync_DoesNotResurrectOfflineUnwatchedMovieOrEpisodeFromStaleWatchedCache()
    {
        // Multi-item setup for both movies and TV episodes:
        // Movie 1 (tmdb 550): unwatched offline -> pending isWatched=false -> must NOT be resurrected
        // Movie 2 (tmdb 603): watched on Trakt, no pending action -> MUST be marked watched downstream
        // Show 10 (tmdb 1399):
        //   Ep 100 (S01E01): unwatched offline -> pending isWatched=false -> must NOT be resurrected
        //   Ep 101 (S01E02): watched on Trakt, no pending action -> MUST be marked watched downstream
        SeedMovie(1, "Unwatched Offline Movie", 1999, tmdbId: 550);
        SeedMovie(2, "Remote Watched Movie", 1999, tmdbId: 603);
        SeedShowWithEpisodes(showId: 10, seasonId: 100, showTitle: "Test Show", episodes: new[] { (100, 1, "Pilot"), (101, 2, "Second") });

        _personalRepo.EnqueueTraktPendingWatched("MOVIE", tmdbId: 550, seasonNumber: null, episodeNumber: null, watchedAt: FixedNow.AddMinutes(-5), isWatched: false, now: FixedNow.AddMinutes(-5));
        _personalRepo.EnqueueTraktPendingWatched("EPISODE", tmdbId: 1399, seasonNumber: 1, episodeNumber: 1, watchedAt: FixedNow.AddMinutes(-4), isWatched: false, now: FixedNow.AddMinutes(-4));

        var server = new StatefulTraktServerFake(AccountId);
        server.AddRemoteWatchedMovie(550, "Unwatched Offline Movie", 1999, FixedNow.AddDays(-2));
        server.AddRemoteWatchedMovie(603, "Remote Watched Movie", 1999, FixedNow.AddDays(-1));
        server.AddRemoteWatchedEpisode(1399, "Test Show", 2020, seasonNumber: 1, episodeNumber: 1, FixedNow.AddDays(-2));
        server.AddRemoteWatchedEpisode(1399, "Test Show", 2020, seasonNumber: 1, episodeNumber: 2, FixedNow.AddDays(-1));

        var snapshot = BuildSnapshot(
            movies: new[] { (1, 550), (2, 603) },
            shows: new[] { (10, 1399) },
            episodes: new[] { (100, 1399, 1, 1), (101, 1399, 1, 2) });

        using var service = CreateSyncService(server, snapshot);
        var result = await service.SyncAsync();

        Assert.True(result.Success);
        Assert.Empty(_personalRepo.ListTraktPendingWatched());

        // Offline unwatched movie must NOT be resurrected; control movie MUST be marked watched
        Assert.Empty(_personalRepo.GetWatchEvents(1));
        Assert.NotEmpty(_personalRepo.GetWatchEvents(2));

        // Offline unwatched episode must NOT be resurrected; control episode MUST be marked watched
        var watchedEpisodeIds = _personalRepo.GetWatchedEpisodeIds(10);
        Assert.DoesNotContain(100, watchedEpisodeIds);
        Assert.Contains(101, watchedEpisodeIds);
    }

    [Fact]
    public async Task H2_SyncAsync_CustomListQueueCompaction_ReplaysTrailingRemoveInsteadOfDroppingAsNoOp()
    {
        // Multi-item compaction scenarios on a linked list (traktId 3001):
        // 701: already on Trakt; offline ADD -> REMOVE (2 actions ending in REMOVE) -> MUST replay REMOVE
        // 702: not on Trakt; offline REMOVE -> ADD (2 actions ending in ADD) -> MUST replay ADD (control)
        // 703: already on Trakt; offline ADD -> REMOVE -> ADD -> REMOVE (4 actions ending in REMOVE) -> MUST replay REMOVE
        SeedMovie(1, "Movie AddThenRemove", 2020, tmdbId: 701);
        SeedMovie(2, "Movie RemoveThenAdd", 2021, tmdbId: 702);
        SeedMovie(3, "Movie FourStepRemove", 2022, tmdbId: 703);

        var localListId = _personalRepo.UpsertTraktCustomList("Action", traktListId: 3001, traktSlug: "action", FixedNow);
        // Local end state reflects user's latest offline intent: only 702 is in the list
        _personalRepo.UpsertLocalMediaInCustomList(localListId, CustomListMediaKind.Movie, localId: 2, tmdbId: 702, FixedNow);

        _personalRepo.EnqueuePendingAction(localListId, CustomListMediaKind.Movie, 701, "ADD", FixedNow.AddMinutes(-10));
        _personalRepo.EnqueuePendingAction(localListId, CustomListMediaKind.Movie, 701, "REMOVE", FixedNow.AddMinutes(-9));

        _personalRepo.EnqueuePendingAction(localListId, CustomListMediaKind.Movie, 702, "REMOVE", FixedNow.AddMinutes(-8));
        _personalRepo.EnqueuePendingAction(localListId, CustomListMediaKind.Movie, 702, "ADD", FixedNow.AddMinutes(-7));

        _personalRepo.EnqueuePendingAction(localListId, CustomListMediaKind.Movie, 703, "ADD", FixedNow.AddMinutes(-6));
        _personalRepo.EnqueuePendingAction(localListId, CustomListMediaKind.Movie, 703, "REMOVE", FixedNow.AddMinutes(-5));
        _personalRepo.EnqueuePendingAction(localListId, CustomListMediaKind.Movie, 703, "ADD", FixedNow.AddMinutes(-4));
        _personalRepo.EnqueuePendingAction(localListId, CustomListMediaKind.Movie, 703, "REMOVE", FixedNow.AddMinutes(-3));

        var server = new StatefulTraktServerFake(AccountId);
        server.AddRemoteList(3001, "Action", "action");
        server.AddRemoteListItem(3001, CustomListMediaKind.Movie, 701, "Movie AddThenRemove", 2020);
        server.AddRemoteListItem(3001, CustomListMediaKind.Movie, 703, "Movie FourStepRemove", 2022);

        var snapshot = BuildSnapshot(
            movies: new[] { (1, 701), (2, 702), (3, 703) });

        using var service = CreateSyncService(server, snapshot);
        var result = await service.SyncAsync();

        Assert.True(result.Success);
        Assert.Empty(_personalRepo.ListPendingActions(localListId));

        // Trailing REMOVE must be replayed for 701 and 703; trailing ADD replayed for 702
        Assert.Contains((3001L, 701L), server.RemovedMoviesFromLists);
        Assert.DoesNotContain((3001L, 701L), server.AddedMoviesToLists);
        Assert.Contains((3001L, 703L), server.RemovedMoviesFromLists);
        Assert.DoesNotContain((3001L, 703L), server.AddedMoviesToLists);
        Assert.Contains((3001L, 702L), server.AddedMoviesToLists);
        Assert.DoesNotContain((3001L, 702L), server.RemovedMoviesFromLists);

        // Both local DB and remote Trakt must reflect only 702 remaining
        var localTmdbIds = _personalRepo.ListLocalMembersWithTmdb(localListId)
            .Select(m => m.TmdbId)
            .ToHashSet();
        Assert.Contains(702, localTmdbIds);
        Assert.DoesNotContain(701, localTmdbIds);
        Assert.DoesNotContain(703, localTmdbIds);

        var remoteTmdbIds = server.GetRemoteListMovieTmdbIds(3001);
        Assert.Contains(702, remoteTmdbIds);
        Assert.DoesNotContain(701, remoteTmdbIds);
        Assert.DoesNotContain(703, remoteTmdbIds);
    }

    [Fact]
    public async Task H5_SyncAsync_FetchesWatchlistAtMostOnce_AfterDrainingPendingWatchlistActions()
    {
        // Mark initial watchlist sync complete so full two-way reconciliation + prune runs
        _settingsRepo.Set($"trakt_initial_sync_{AccountId}_watchlist", "true", FixedNow);

        // Multi-item watchlist setup:
        // 801: on remote watchlist, removed offline locally -> pending REMOVE
        // 802: not on remote watchlist, added offline locally -> pending ADD
        // 803: on remote watchlist, no pending action -> control item synced downstream
        SeedMovie(1, "Watchlist Remove Offline", 2020, tmdbId: 801);
        SeedMovie(2, "Watchlist Add Offline", 2021, tmdbId: 802);
        SeedMovie(3, "Watchlist Remote Control", 2022, tmdbId: 803);

        _personalRepo.AddToWatchlist(2, FixedNow);
        _personalRepo.EnqueueTraktPendingWatchlist("MOVIE", 801, "REMOVE", FixedNow.AddMinutes(-2));
        _personalRepo.EnqueueTraktPendingWatchlist("MOVIE", 802, "ADD", FixedNow.AddMinutes(-1));

        var server = new StatefulTraktServerFake(AccountId);
        server.AddRemoteWatchlistMovie(801, "Watchlist Remove Offline", 2020);
        server.AddRemoteWatchlistMovie(803, "Watchlist Remote Control", 2022);

        var snapshot = BuildSnapshot(
            movies: new[] { (1, 801), (2, 802), (3, 803) });

        using var service = CreateSyncService(server, snapshot);
        var result = await service.SyncAsync();

        Assert.True(result.Success);
        Assert.Empty(_personalRepo.ListTraktPendingWatchlist());

        // Watchlist must be fetched at most once (specifically exactly once) per SyncAsync cycle
        Assert.Equal(1, server.WatchlistFetchCount);

        // And that single fetch must happen AFTER pending watchlist drain mutations
        var removeIdx = server.OperationLog.IndexOf("REMOVE_WATCHLIST:801");
        var addIdx = server.OperationLog.IndexOf("ADD_WATCHLIST:802");
        var fetchIdx = server.OperationLog.IndexOf("GET_WATCHLIST");
        Assert.True(removeIdx >= 0, "Expected pending REMOVE_WATCHLIST:801 to be drained.");
        Assert.True(addIdx >= 0, "Expected pending ADD_WATCHLIST:802 to be drained.");
        Assert.True(fetchIdx > removeIdx && fetchIdx > addIdx,
            $"Expected GET_WATCHLIST (index {fetchIdx}) to occur after draining pending watchlist mutations (remove={removeIdx}, add={addIdx}).");

        // Post-drain freshness in local DB
        Assert.False(_personalRepo.GetState(1).IsWatchlisted);
        Assert.True(_personalRepo.GetState(2).IsWatchlisted);
        Assert.True(_personalRepo.GetState(3).IsWatchlisted);

        // Post-drain freshness in cached watchlist snapshot
        var cachedWatchlist = service.GetWatchlist(AccountId);
        var cachedTmdbIds = cachedWatchlist
            .Select(w => w.GetTmdbId())
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .ToHashSet();
        Assert.DoesNotContain(801, cachedTmdbIds);
        Assert.Contains(802, cachedTmdbIds);
        Assert.Contains(803, cachedTmdbIds);
    }

    // --- Seed & Service Helpers ---

    private void SeedMovie(int movieId, string title, int year, int tmdbId)
    {
        using var conn = TestDb.OpenForeignKeysOn(_connectionString);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO movies (id, title, year, provider, external_id, created_at, updated_at, date_added)
            VALUES ($id, $title, $year, 'tmdb', $ext, $now, $now, $now);
            """;
        cmd.Parameters.AddWithValue("$id", movieId);
        cmd.Parameters.AddWithValue("$title", title);
        cmd.Parameters.AddWithValue("$year", year);
        cmd.Parameters.AddWithValue("$ext", tmdbId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$now", FixedNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        cmd.ExecuteNonQuery();
    }

    private void SeedShowWithEpisodes(int showId, int seasonId, string showTitle, (int EpisodeId, int EpisodeNumber, string Title)[] episodes)
    {
        using var conn = TestDb.OpenForeignKeysOn(_connectionString);
        using var cmd = conn.CreateCommand();
        var nowStr = FixedNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        cmd.CommandText = """
            INSERT INTO tv_shows (id, provider, external_id, title, sort_title, year, date_added, created_at, updated_at, genres, metadata_status)
            VALUES ($showId, 'tmdb', '1399', $title, $sortTitle, 2020, $now, $now, $now, '[]', 'READY');
            INSERT INTO tv_seasons (id, show_id, season_number, created_at, updated_at)
            VALUES ($seasonId, $showId, 1, $now, $now);
            """;
        cmd.Parameters.AddWithValue("$showId", showId);
        cmd.Parameters.AddWithValue("$seasonId", seasonId);
        cmd.Parameters.AddWithValue("$title", showTitle);
        cmd.Parameters.AddWithValue("$sortTitle", showTitle.ToLowerInvariant());
        cmd.Parameters.AddWithValue("$now", nowStr);
        cmd.ExecuteNonQuery();

        foreach (var ep in episodes)
        {
            using var epCmd = conn.CreateCommand();
            epCmd.CommandText = """
                INSERT INTO tv_episodes (id, season_id, episode_number, title, created_at, updated_at)
                VALUES ($epId, $seasonId, $epNum, $epTitle, $now, $now);
                """;
            epCmd.Parameters.AddWithValue("$epId", ep.EpisodeId);
            epCmd.Parameters.AddWithValue("$seasonId", seasonId);
            epCmd.Parameters.AddWithValue("$epNum", ep.EpisodeNumber);
            epCmd.Parameters.AddWithValue("$epTitle", ep.Title);
            epCmd.Parameters.AddWithValue("$now", nowStr);
            epCmd.ExecuteNonQuery();
        }
    }

    private static TraktLocalSnapshot BuildSnapshot(
        (int LocalId, int TmdbId)[]? movies = null,
        (int LocalId, int TmdbId)[]? shows = null,
        (int LocalId, int ShowTmdbId, int Season, int Episode)[]? episodes = null)
    {
        var candidates = new List<TraktLocalCandidate>();
        if (movies is not null)
        {
            foreach (var (localId, tmdbId) in movies)
            {
                candidates.Add(new TraktLocalCandidate(
                    localId,
                    TraktMediaKind.Movie,
                    new TraktIdentity(TraktMediaKind.Movie, TmdbId: tmdbId),
                    TraktAvailability.Available));
            }
        }

        if (shows is not null)
        {
            foreach (var (localId, tmdbId) in shows)
            {
                candidates.Add(new TraktLocalCandidate(
                    localId,
                    TraktMediaKind.Show,
                    new TraktIdentity(TraktMediaKind.Show, TmdbId: tmdbId),
                    TraktAvailability.Available));
            }
        }

        if (episodes is not null)
        {
            foreach (var (localId, showTmdbId, season, episode) in episodes)
            {
                candidates.Add(new TraktLocalCandidate(
                    localId,
                    TraktMediaKind.Episode,
                    new TraktIdentity(
                        TraktMediaKind.Episode,
                        ShowTmdbId: showTmdbId,
                        SeasonNumber: season,
                        EpisodeNumber: episode),
                    TraktAvailability.Available));
            }
        }

        return new TraktLocalSnapshot(candidates, FixedNow);
    }

    private TraktSyncService CreateSyncService(StatefulTraktServerFake server, TraktLocalSnapshot snapshot)
    {
        var auth = new FakeAuthService(AccountId);
        return new TraktSyncService(
            auth,
            server,
            _cacheRepo,
            new TraktAuthConfig("test-client", "https://localhost/callback"),
            _settingsRepo,
            new FixedTimeProvider(FixedNow),
            new FixedSnapshotBuilder(snapshot),
            _personalRepo,
            watchHistoryRepository: _personalRepo);
    }

    // --- Fakes ---

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class FixedSnapshotBuilder(TraktLocalSnapshot snapshot) : ITraktLocalSnapshotBuilder
    {
        public Task<TraktLocalSnapshot> BuildSnapshotAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(snapshot);
    }

    private sealed class FakeAuthService(string accountId) : ITraktAuthService
    {
        private TraktAuthState _state = TraktAuthState.ConnectedState(accountId, FixedNow.AddHours(2));

        public TraktAuthState GetAuthState() => _state;

        public Task<TraktDeviceCode> BeginDeviceAuthAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new TraktDeviceCode("dev", "CODE", "https://trakt.tv/activate", 600, 5, FixedNow));

        public Task<TraktAuthState> CompleteDeviceAuthAsync(TraktDeviceCode deviceCode, CancellationToken cancellationToken = default)
            => Task.FromResult(_state);

        public Task<string> GetAccessTokenAsync(bool forceRefresh = false, string? rejectedAccessToken = null, CancellationToken cancellationToken = default)
            => Task.FromResult("access-token");

        public Task<bool> RecordVerifiedAccountAsync(string verifiedAccountId, string expectedAccessToken, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task RejectAccessTokenAsync(string rejectedAccessToken, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            _state = TraktAuthState.NotConfigured;
            return Task.CompletedTask;
        }
    }

    private sealed class StatefulTraktServerFake(string accountId) : TraktListWriterDataClientStubBase
    {
        private long _nextCreatedListId = 5000;
        private readonly Dictionary<long, (string Name, string Slug)> _lists = new();
        private readonly Dictionary<long, List<(CustomListMediaKind Kind, int TmdbId, string Title, int Year)>> _listItems = new();
        private readonly Dictionary<int, (string Title, int Year, DateTimeOffset WatchedAt)> _watchedMovies = new();
        private readonly Dictionary<int, (string Title, int Year, Dictionary<(int Season, int Episode), DateTimeOffset> Episodes)> _watchedShows = new();
        private readonly Dictionary<int, (string Title, int Year)> _watchlistMovies = new();

        public int WatchlistFetchCount { get; private set; }
        public List<string> OperationLog { get; } = new();
        public List<(long ListId, long TmdbId)> AddedMoviesToLists { get; } = new();
        public List<(long ListId, long TmdbId)> RemovedMoviesFromLists { get; } = new();

        public void AddRemoteList(long traktId, string name, string slug)
        {
            _lists[traktId] = (name, slug);
            if (!_listItems.ContainsKey(traktId))
            {
                _listItems[traktId] = new();
            }
        }

        public void AddRemoteListItem(long listId, CustomListMediaKind kind, int tmdbId, string title, int year)
        {
            if (!_listItems.TryGetValue(listId, out var items))
            {
                items = new();
                _listItems[listId] = items;
            }
            if (!items.Any(i => i.Kind == kind && i.TmdbId == tmdbId))
            {
                items.Add((kind, tmdbId, title, year));
            }
        }

        public HashSet<int> GetRemoteListMovieTmdbIds(long listId)
        {
            return _listItems.TryGetValue(listId, out var items)
                ? items.Where(i => i.Kind == CustomListMediaKind.Movie).Select(i => i.TmdbId).ToHashSet()
                : new HashSet<int>();
        }

        public void AddRemoteWatchedMovie(int tmdbId, string title, int year, DateTimeOffset watchedAt)
            => _watchedMovies[tmdbId] = (title, year, watchedAt);

        public void AddRemoteWatchedEpisode(int showTmdbId, string showTitle, int year, int seasonNumber, int episodeNumber, DateTimeOffset watchedAt)
        {
            if (!_watchedShows.TryGetValue(showTmdbId, out var show))
            {
                show = (showTitle, year, new Dictionary<(int, int), DateTimeOffset>());
                _watchedShows[showTmdbId] = show;
            }
            show.Episodes[(seasonNumber, episodeNumber)] = watchedAt;
        }

        public void AddRemoteWatchlistMovie(int tmdbId, string title, int year)
            => _watchlistMovies[tmdbId] = (title, year);

        public override Task<JsonElement> GetAccountAsync(string clientId, string accessToken, CancellationToken cancellationToken = default)
            => Task.FromResult(ParseJson(JsonSerializer.Serialize(new { user = new { ids = new { uuid = accountId } } })));

        public override Task<JsonElement> GetResourceAsync(TraktResourceSpec resource, string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            return resource.ResourceType switch
            {
                TraktResourceType.UserLists => Task.FromResult(SerializeLists()),
                TraktResourceType.ListItems => Task.FromResult(SerializeListItems(resource.CustomListId!.Value)),
                TraktResourceType.Watchlist => Task.FromResult(SerializeWatchlist()),
                TraktResourceType.WatchedMovies => Task.FromResult(SerializeWatchedMovies()),
                TraktResourceType.WatchedShows => Task.FromResult(SerializeWatchedShows()),
                _ => Task.FromResult(ParseJson("[]"))
            };
        }

        public override Task<JsonElement> AddHistoryAsync(TraktSyncHistoryPayload payload, string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            if (payload.Movies is not null)
            {
                foreach (var m in payload.Movies)
                {
                    if (m.Ids.Tmdb is > 0)
                    {
                        _watchedMovies[(int)m.Ids.Tmdb.Value] = ($"Movie {m.Ids.Tmdb.Value}", 2020, m.WatchedAt ?? FixedNow);
                    }
                }
            }
            if (payload.Shows is not null)
            {
                foreach (var s in payload.Shows)
                {
                    if (s.Ids.Tmdb is > 0 && s.Seasons is not null)
                    {
                        foreach (var season in s.Seasons)
                        {
                            if (season.Episodes is null) continue;
                            foreach (var ep in season.Episodes)
                            {
                                if (ep.Number is > 0)
                                {
                                    AddRemoteWatchedEpisode((int)s.Ids.Tmdb.Value, $"Show {s.Ids.Tmdb.Value}", 2020, season.Number, ep.Number.Value, ep.WatchedAt ?? FixedNow);
                                }
                            }
                        }
                    }
                }
            }
            return Task.FromResult(ParseJson("""{"added":{"movies":1,"episodes":0}}"""));
        }

        public override Task<JsonElement> RemoveHistoryAsync(TraktSyncHistoryPayload payload, string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            if (payload.Movies is not null)
            {
                foreach (var m in payload.Movies)
                {
                    if (m.Ids.Tmdb is > 0)
                    {
                        _watchedMovies.Remove((int)m.Ids.Tmdb.Value);
                    }
                }
            }
            if (payload.Shows is not null)
            {
                foreach (var s in payload.Shows)
                {
                    if (s.Ids.Tmdb is > 0 && _watchedShows.TryGetValue((int)s.Ids.Tmdb.Value, out var show) && s.Seasons is not null)
                    {
                        foreach (var season in s.Seasons)
                        {
                            if (season.Episodes is null) continue;
                            foreach (var ep in season.Episodes)
                            {
                                if (ep.Number is > 0)
                                {
                                    show.Episodes.Remove((season.Number, ep.Number.Value));
                                }
                            }
                        }
                    }
                }
            }
            return Task.FromResult(ParseJson("""{"deleted":{"movies":1,"episodes":0}}"""));
        }

        public override Task<TraktSyncWriteResult> AddWatchlistAsync(long tmdbId, TraktMediaKind kind, string token, string? clientId = null, CancellationToken ct = default)
        {
            OperationLog.Add($"ADD_WATCHLIST:{tmdbId}");
            if (kind == TraktMediaKind.Movie)
            {
                _watchlistMovies[(int)tmdbId] = ($"Movie {tmdbId}", 2021);
            }
            return Task.FromResult(new TraktSyncWriteResult(true, 1));
        }

        public override Task<TraktSyncWriteResult> RemoveWatchlistAsync(long tmdbId, TraktMediaKind kind, string token, string? clientId = null, CancellationToken ct = default)
        {
            OperationLog.Add($"REMOVE_WATCHLIST:{tmdbId}");
            if (kind == TraktMediaKind.Movie)
            {
                _watchlistMovies.Remove((int)tmdbId);
            }
            return Task.FromResult(new TraktSyncWriteResult(true, 1));
        }

        public override Task<JsonElement> CreateCustomListAsync(string name, string? description, string privacy, string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            var id = _nextCreatedListId++;
            var slug = name.ToLowerInvariant().Replace(' ', '-');
            AddRemoteList(id, name, slug);
            return Task.FromResult(ParseJson(JsonSerializer.Serialize(new
            {
                name,
                ids = new { trakt = id, slug }
            })));
        }

        public override Task DeleteCustomListAsync(long listId, string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            _lists.Remove(listId);
            _listItems.Remove(listId);
            return Task.CompletedTask;
        }

        public override Task<JsonElement> AddMovieToListAsync(long? listId, long tmdbId, string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            if (listId.HasValue)
            {
                AddedMoviesToLists.Add((listId.Value, tmdbId));
                AddRemoteListItem(listId.Value, CustomListMediaKind.Movie, (int)tmdbId, $"Movie {tmdbId}", 2020);
            }
            return Task.FromResult(ParseJson("""{"added":{"movies":1},"existing":{"movies":0},"not_found":{"movies":[]}}"""));
        }

        public override Task<JsonElement> RemoveMovieFromListAsync(long? listId, long tmdbId, string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            if (listId.HasValue)
            {
                RemovedMoviesFromLists.Add((listId.Value, tmdbId));
                if (_listItems.TryGetValue(listId.Value, out var items))
                {
                    items.RemoveAll(i => i.Kind == CustomListMediaKind.Movie && i.TmdbId == (int)tmdbId);
                }
            }
            return Task.FromResult(ParseJson("""{"deleted":{"movies":1},"not_found":{"movies":[]}}"""));
        }

        public override Task<JsonElement> AddShowToListAsync(long? listId, long tmdbId, string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            if (listId.HasValue)
            {
                AddRemoteListItem(listId.Value, CustomListMediaKind.Show, (int)tmdbId, $"Show {tmdbId}", 2020);
            }
            return Task.FromResult(ParseJson("""{"added":{"shows":1},"existing":{"shows":0},"not_found":{"shows":[]}}"""));
        }

        public override Task<JsonElement> RemoveShowFromListAsync(long? listId, long tmdbId, string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            if (listId.HasValue && _listItems.TryGetValue(listId.Value, out var items))
            {
                items.RemoveAll(i => i.Kind == CustomListMediaKind.Show && i.TmdbId == (int)tmdbId);
            }
            return Task.FromResult(ParseJson("""{"deleted":{"shows":1},"not_found":{"shows":[]}}"""));
        }

        private JsonElement SerializeLists()
        {
            var payload = _lists.Select(kvp => new
            {
                name = kvp.Value.Name,
                ids = new { trakt = kvp.Key, slug = kvp.Value.Slug }
            }).ToArray();
            return ParseJson(JsonSerializer.Serialize(payload));
        }

        private JsonElement SerializeListItems(long listId)
        {
            if (!_listItems.TryGetValue(listId, out var items))
            {
                return ParseJson("[]");
            }

            var payload = items.Select(item => item.Kind == CustomListMediaKind.Movie
                ? (object)new
                {
                    type = "movie",
                    movie = new { title = item.Title, year = item.Year, ids = new { tmdb = item.TmdbId, trakt = item.TmdbId } }
                }
                : new
                {
                    type = "show",
                    show = new { title = item.Title, year = item.Year, ids = new { tmdb = item.TmdbId, trakt = item.TmdbId } }
                }).ToArray();

            return ParseJson(JsonSerializer.Serialize(payload));
        }

        private JsonElement SerializeWatchlist()
        {
            WatchlistFetchCount++;
            OperationLog.Add("GET_WATCHLIST");
            var payload = _watchlistMovies.Select(kvp => new
            {
                type = "movie",
                movie = new { title = kvp.Value.Title, year = kvp.Value.Year, ids = new { tmdb = kvp.Key, trakt = kvp.Key } }
            }).ToArray();
            return ParseJson(JsonSerializer.Serialize(payload));
        }

        private JsonElement SerializeWatchedMovies()
        {
            var payload = _watchedMovies.Select(kvp => new
            {
                plays = 1,
                last_watched_at = kvp.Value.WatchedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                movie = new { title = kvp.Value.Title, year = kvp.Value.Year, ids = new { tmdb = kvp.Key, trakt = kvp.Key } }
            }).ToArray();
            return ParseJson(JsonSerializer.Serialize(payload));
        }

        private JsonElement SerializeWatchedShows()
        {
            var payload = _watchedShows.Select(kvp => new
            {
                plays = kvp.Value.Episodes.Count,
                last_watched_at = kvp.Value.Episodes.Values.DefaultIfEmpty(FixedNow).Max().ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                show = new { title = kvp.Value.Title, year = kvp.Value.Year, ids = new { tmdb = kvp.Key, trakt = kvp.Key } },
                seasons = kvp.Value.Episodes
                    .GroupBy(e => e.Key.Season)
                    .Select(g => new
                    {
                        number = g.Key,
                        episodes = g.Select(e => new
                        {
                            number = e.Key.Episode,
                            plays = 1,
                            last_watched_at = e.Value.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
                        }).ToArray()
                    }).ToArray()
            }).ToArray();
            return ParseJson(JsonSerializer.Serialize(payload));
        }

        private static JsonElement ParseJson(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
    }
}
