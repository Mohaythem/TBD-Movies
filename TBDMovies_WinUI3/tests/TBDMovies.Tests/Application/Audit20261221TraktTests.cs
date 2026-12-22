using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Trakt;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using TBDMovies.Infrastructure.Trakt;
using Xunit;

namespace TBDMovies.Tests.Application;

/// <summary>
/// Regression tests for the 2026-12-21 Trakt audit slice B fixes:
/// (1) cross-account pending-queue drain guard, (2) pending movie unwatch must not
/// wipe remote history while local watch events remain, (3) partial not_found batch
/// responses are not full success, (N1) gated pushes superseded by a generation
/// change are queued offline / cleaned up instead of silently dropped.
/// </summary>
public sealed class Audit20261221TraktTests : IDisposable
{
    private const string AccountA = "acct-audit-a";
    private const string AccountB = "acct-audit-b";
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private readonly string _tempDir;
    private readonly string _connectionString;
    private readonly PersonalLibraryRepository _personalRepo;
    private readonly TraktCacheRepository _cacheRepo;
    private readonly SettingsRepository _settingsRepo;

    public Audit20261221TraktTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"tbd_trakt_audit_{Guid.NewGuid():N}");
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

    // -------------------------------------------------------------------------
    // (1) Cross-account pending drain
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Sync_AccountChangedSinceQueuesCreated_ClearsPendingQueuesBeforeDrain()
    {
        // Account A queued actions offline, then B connected without a successful
        // Disconnect (device auth completes with AccountId null; only the persisted
        // last-account id still says A).
        _settingsRepo.Set("trakt_last_account_id", AccountA, FixedNow);
        SeedAllPendingQueues();

        var auth = new StubAuthService(accountId: null);
        var client = new RecordingTraktClient(AccountB);
        using var service = CreateSyncService(auth, client);

        await service.SyncAsync();

        Assert.Empty(_personalRepo.ListTraktPendingWatched());
        Assert.Empty(_personalRepo.ListTraktPendingWatchlist());
        Assert.Empty(_personalRepo.ListTraktPendingRatings());
        Assert.Equal("[]", _settingsRepo.Get("trakt_pending_favorite_actions"));
        // Nothing of A's was replayed into B.
        Assert.Empty(client.AddHistoryPayloads);
        Assert.Empty(client.AddFavoriteIds);
        Assert.Empty(client.SetRatingIds);
        Assert.Empty(client.AddWatchlistIds);
    }

    [Fact]
    public async Task Sync_SameAccountReconnect_KeepsAndDrainsPendingQueues()
    {
        _settingsRepo.Set("trakt_last_account_id", AccountA, FixedNow);
        _personalRepo.EnqueueTraktPendingWatched("MOVIE", 550, null, null, FixedNow.AddDays(-1), true, FixedNow.AddDays(-1));

        var auth = new StubAuthService(accountId: null);
        var client = new RecordingTraktClient(AccountA);
        using var service = CreateSyncService(auth, client);

        await service.SyncAsync();

        Assert.Single(client.AddHistoryPayloads);
        Assert.Empty(_personalRepo.ListTraktPendingWatched());
    }

    [Fact]
    public async Task Sync_UnknownQueueOwner_ClearsPendingQueuesBeforeDrain()
    {
        // No last account ever recorded, but queues exist: owner cannot be proven.
        SeedAllPendingQueues();

        var auth = new StubAuthService(accountId: null);
        var client = new RecordingTraktClient(AccountB);
        using var service = CreateSyncService(auth, client);

        await service.SyncAsync();

        Assert.Empty(_personalRepo.ListTraktPendingWatched());
        Assert.Empty(client.AddHistoryPayloads);
        Assert.Empty(client.AddFavoriteIds);
    }

    private void SeedAllPendingQueues()
    {
        _personalRepo.EnqueueTraktPendingWatched("MOVIE", 550, null, null, FixedNow.AddDays(-1), true, FixedNow.AddDays(-1));
        _personalRepo.EnqueueTraktPendingWatchlist("MOVIE", 603, "ADD", FixedNow.AddDays(-1));
        _personalRepo.EnqueueTraktPendingRating("MOVIE", 680, null, null, 8, FixedNow.AddDays(-1), FixedNow.AddDays(-1));
        var pendingJson = JsonSerializer.Serialize(new[]
        {
            new TraktPendingFavoriteAction("MOVIE", 694, "ADD", FixedNow.AddDays(-1))
        });
        _settingsRepo.Set("trakt_pending_favorite_actions", pendingJson, FixedNow);
    }

    // -------------------------------------------------------------------------
    // (2) Pending movie unwatch vs remaining local watch events
    // -------------------------------------------------------------------------

    [Fact]
    public async Task DrainPendingUnwatch_WithRemainingLocalEvents_DoesNotWipeRemoteHistory()
    {
        SeedMovie(1, "Movie A", 2020, tmdbId: 550);
        SeedMovie(2, "Movie B", 2021, tmdbId: 603);
        // Movie A still has a local watch event; movie B has none.
        _personalRepo.AddWatchEvent(1, FixedNow.AddDays(-2), FixedNow.AddDays(-2));

        _settingsRepo.Set("trakt_last_account_id", AccountA, FixedNow);
        _personalRepo.EnqueueTraktPendingWatched("MOVIE", 550, null, null, FixedNow.AddDays(-1), false, FixedNow.AddDays(-1));
        _personalRepo.EnqueueTraktPendingWatched("MOVIE", 603, null, null, FixedNow.AddDays(-1), false, FixedNow.AddDays(-1));

        var snapshot = new TraktLocalSnapshot(
            new[]
            {
                new TraktLocalCandidate(1, TraktMediaKind.Movie, new TraktIdentity(TraktMediaKind.Movie, TmdbId: 550), TraktAvailability.Available),
                new TraktLocalCandidate(2, TraktMediaKind.Movie, new TraktIdentity(TraktMediaKind.Movie, TmdbId: 603), TraktAvailability.Available)
            },
            FixedNow);

        var auth = new StubAuthService(AccountA);
        var client = new RecordingTraktClient(AccountA);
        using var service = CreateSyncService(auth, client, snapshot);

        await service.SyncAsync();

        var removedTmdbIds = client.RemoveHistoryPayloads
            .SelectMany(p => p.Movies ?? Array.Empty<TraktSyncMovieItem>())
            .Select(m => m.Ids.Tmdb)
            .ToList();
        Assert.Equal(new int?[] { 603 }, removedTmdbIds);
        Assert.Empty(_personalRepo.ListTraktPendingWatched());
    }

    // -------------------------------------------------------------------------
    // (N1) Gated push supersede handling
    // -------------------------------------------------------------------------

    [Fact]
    public async Task GatedPush_SupersededByBeginAuth_QueuesWatchedAndRatingOffline()
    {
        var auth = new StubAuthService(AccountA);
        var pushStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new RecordingTraktClient(AccountA)
        {
            OnAddHistoryAsync = async (_, _, ct) =>
            {
                pushStarted.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
            }
        };
        using var service = CreateSyncService(auth, client);

        // First push holds the operation gate inside AddHistory.
        var watchedPush = service.PushMovieWatchedAsync(550, FixedNow, isWatched: true);
        await pushStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Second push waits on the gate, bound to the current generation.
        var ratingPush = service.PushMovieRatingAsync(603, 8, FixedNow);

        // BeginAuth bumps the generation and cancels the in-flight push.
        var begin = service.BeginAuthAsync();

        Assert.False(await watchedPush.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(await ratingPush.WaitAsync(TimeSpan.FromSeconds(5)));
        await begin.WaitAsync(TimeSpan.FromSeconds(5));

        // Neither push was silently dropped: both are queued for the next sync.
        Assert.Contains(_personalRepo.ListTraktPendingWatched(), p => p.TmdbId == 550 && p.IsWatched);
        Assert.Contains(_personalRepo.ListTraktPendingRatings(), p => p.TmdbId == 603 && p.Rating == 8);
    }

    [Fact]
    public async Task GatedPush_SucceedsButGenerationChanged_StillCleansUpPendingRow()
    {
        var auth = new StubAuthService(AccountA);
        var pushStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new RecordingTraktClient(AccountA)
        {
            OnAddWatchlistAsync = async (_, _, _, _) =>
            {
                pushStarted.TrySetResult();
                await releasePush.Task;
                return new TraktSyncWriteResult(true, 1);
            }
        };
        using var service = CreateSyncService(auth, client);

        var push = service.PushMovieWatchlistAsync(550, inWatchlist: true);
        await pushStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(_personalRepo.ListTraktPendingWatchlist());

        // Generation moves on while the remote write is in flight, then it lands.
        var begin = service.BeginAuthAsync();
        releasePush.TrySetResult();

        Assert.True(await push.WaitAsync(TimeSpan.FromSeconds(5)));
        await begin.WaitAsync(TimeSpan.FromSeconds(5));

        // onSuccess cleanup ran: the pending row cannot drain again later.
        Assert.Empty(_personalRepo.ListTraktPendingWatchlist());
    }

    // -------------------------------------------------------------------------
    // (3) Partial not_found
    // -------------------------------------------------------------------------

    [Fact]
    public async Task BatchAdd_PartialNotFound_ReportsFailureWithCountAndUnprocessedIds()
    {
        var handler = new StubHttpHandler(
            """{"added":{"movies":1,"shows":0,"episodes":0},"not_found":{"movies":[{"ids":{"tmdb":603}}],"shows":[],"episodes":[]}}""");
        using var http = new HttpClient(handler);
        using var client = new TraktDataClient(http);

        var result = await client.AddFavoritesBatchAsync(new long[] { 550, 603 }, Array.Empty<long>(), "tok", "cid");

        Assert.False(result.Success);
        Assert.Equal(1, result.AddedOrRemovedCount);
        Assert.Equal(new long[] { 603 }, result.UnprocessedMovieTmdbIds);
    }

    [Fact]
    public async Task SingleAdd_ExistingPlusNotFound_ReportsFailure()
    {
        var handler = new StubHttpHandler(
            """{"existing":{"movies":1,"shows":0,"episodes":0},"not_found":{"movies":[{"ids":{"tmdb":603}}],"shows":[],"episodes":[]}}""");
        using var http = new HttpClient(handler);
        using var client = new TraktDataClient(http);

        var result = await client.AddFavoriteAsync(603, TraktMediaKind.Movie, "tok", "cid");

        Assert.False(result.Success);
        Assert.Equal(new long[] { 603 }, result.UnprocessedMovieTmdbIds);
    }

    [Fact]
    public async Task BatchRemove_NotFound_RemainsSuccess()
    {
        var handler = new StubHttpHandler(
            """{"deleted":{"movies":1,"shows":0,"episodes":0},"not_found":{"movies":[{"ids":{"tmdb":603}}],"shows":[],"episodes":[]}}""");
        using var http = new HttpClient(handler);
        using var client = new TraktDataClient(http);

        var result = await client.RemoveFavoritesBatchAsync(new long[] { 550, 603 }, Array.Empty<long>(), "tok", "cid");

        Assert.True(result.Success);
        Assert.Equal(1, result.AddedOrRemovedCount);
    }

    // -------------------------------------------------------------------------
    // Helpers / fakes
    // -------------------------------------------------------------------------

    private TraktSyncService CreateSyncService(StubAuthService auth, RecordingTraktClient client, TraktLocalSnapshot? snapshot = null)
    {
        return new TraktSyncService(
            auth,
            client,
            _cacheRepo,
            new TraktAuthConfig("client-audit", "https://localhost/cb"),
            _settingsRepo,
            new FakeTimeProvider(FixedNow),
            snapshot is null ? null : new StaticSnapshotBuilder(snapshot),
            _personalRepo);
    }

    private void SeedMovie(int id, string title, int year, int tmdbId)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA foreign_keys = ON;";
            pragma.ExecuteNonQuery();
        }

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO movies (id, title, year, provider, external_id, created_at, updated_at, date_added)
            VALUES ($id, $title, $year, 'tmdb', $tmdbId, $now, $now, $now);
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$title", title);
        cmd.Parameters.AddWithValue("$year", year);
        cmd.Parameters.AddWithValue("$tmdbId", tmdbId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$now", FixedNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        cmd.ExecuteNonQuery();
    }

    private sealed class StaticSnapshotBuilder(TraktLocalSnapshot snapshot) : ITraktLocalSnapshotBuilder
    {
        public Task<TraktLocalSnapshot> BuildSnapshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(snapshot);
    }

    private sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StubAuthService : ITraktAuthService
    {
        private TraktAuthState _state;

        public StubAuthService(string? accountId)
        {
            _state = TraktAuthState.ConnectedState(accountId, FixedNow.AddHours(2));
        }

        public TraktAuthState GetAuthState() => _state;

        public Task<TraktDeviceCode> BeginDeviceAuthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new TraktDeviceCode("dev", "usr", "https://trakt.tv/activate", 600, 5, FixedNow));

        public Task<TraktAuthState> CompleteDeviceAuthAsync(TraktDeviceCode deviceCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(_state);

        public Task<string> GetAccessTokenAsync(bool forceRefresh = false, string? rejectedAccessToken = null, CancellationToken cancellationToken = default)
        {
            if (!_state.IsConnected || _state.RequiresReconnect)
            {
                throw new TraktAuthException("Not connected");
            }
            return Task.FromResult("token-1");
        }

        public Task RejectAccessTokenAsync(string rejectedAccessToken, CancellationToken cancellationToken = default)
        {
            _state = TraktAuthState.RequiresReconnection;
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            _state = TraktAuthState.NotConfigured;
            return Task.CompletedTask;
        }

        public Task<bool> RecordVerifiedAccountAsync(string accountId, string expectedAccessToken, CancellationToken cancellationToken = default)
        {
            if (!_state.IsConnected)
            {
                return Task.FromResult(false);
            }
            _state = TraktAuthState.ConnectedState(accountId, FixedNow.AddHours(2));
            return Task.FromResult(true);
        }
    }

    private sealed class RecordingTraktClient : TraktListWriterDataClientStubBase
    {
        private readonly string _accountId;

        public List<TraktSyncHistoryPayload> AddHistoryPayloads { get; } = new();
        public List<TraktSyncHistoryPayload> RemoveHistoryPayloads { get; } = new();
        public List<long> AddFavoriteIds { get; } = new();
        public List<long> AddWatchlistIds { get; } = new();
        public List<int> SetRatingIds { get; } = new();

        public Func<TraktSyncHistoryPayload, string, CancellationToken, Task>? OnAddHistoryAsync { get; set; }
        public Func<long, TraktMediaKind, string, CancellationToken, Task<TraktSyncWriteResult>>? OnAddWatchlistAsync { get; set; }

        public RecordingTraktClient(string accountId) => _accountId = accountId;

        public override Task<JsonElement> GetAccountAsync(string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            var json = $"{{\"user\":{{\"ids\":{{\"uuid\":\"{_accountId}\",\"slug\":\"{_accountId}\"}},\"username\":\"{_accountId}\"}}}}";
            using var doc = JsonDocument.Parse(json);
            return Task.FromResult(doc.RootElement.Clone());
        }

        public override Task<JsonElement> GetResourceAsync(TraktResourceSpec spec, string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            using var doc = JsonDocument.Parse("[]");
            return Task.FromResult(doc.RootElement.Clone());
        }

        public override async Task<JsonElement> AddHistoryAsync(TraktSyncHistoryPayload payload, string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            if (OnAddHistoryAsync is not null)
            {
                await OnAddHistoryAsync(payload, accessToken, cancellationToken);
            }
            lock (AddHistoryPayloads) AddHistoryPayloads.Add(payload);
            using var doc = JsonDocument.Parse("{}");
            return doc.RootElement.Clone();
        }

        public override Task<JsonElement> RemoveHistoryAsync(TraktSyncHistoryPayload payload, string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            lock (RemoveHistoryPayloads) RemoveHistoryPayloads.Add(payload);
            using var doc = JsonDocument.Parse("{}");
            return Task.FromResult(doc.RootElement.Clone());
        }

        public override Task<TraktSyncWriteResult> AddWatchlistAsync(long tmdbId, TraktMediaKind mediaKind, string accessToken, string? clientId = null, CancellationToken cancellationToken = default)
        {
            if (OnAddWatchlistAsync is not null)
            {
                return OnAddWatchlistAsync(tmdbId, mediaKind, accessToken, cancellationToken);
            }
            lock (AddWatchlistIds) AddWatchlistIds.Add(tmdbId);
            return Task.FromResult(new TraktSyncWriteResult(true, 1));
        }

        public override Task<TraktSyncWriteResult> AddFavoriteAsync(long tmdbId, TraktMediaKind mediaKind, string accessToken, string? clientId = null, CancellationToken cancellationToken = default)
        {
            lock (AddFavoriteIds) AddFavoriteIds.Add(tmdbId);
            return Task.FromResult(new TraktSyncWriteResult(true, 1));
        }

        public override Task<TraktSyncWriteResult> SetRatingAsync(string mediaKind, int tmdbId, int? seasonNumber, int? episodeNumber, int rating, DateTimeOffset ratedAt, string accessToken, string? clientId = null, CancellationToken cancellationToken = default)
        {
            lock (SetRatingIds) SetRatingIds.Add(tmdbId);
            return Task.FromResult(new TraktSyncWriteResult(true, 1));
        }
    }

    private sealed class StubHttpHandler(string responseJson) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            });
        }
    }
}
