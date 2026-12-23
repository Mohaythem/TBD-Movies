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
using TBDMovies.Domain.Library.Personal;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using TBDMovies.Infrastructure.Trakt;
using Xunit;

namespace TBDMovies.Tests.Application;

/// <summary>
/// Regression tests for the 2026-12-22 Trakt audit slice C fixes:
/// (N2) refresh coalescing detached from the first caller's cancellation,
/// (H-3) downstream watched only from a fresh fetch, (M-5) history not_found,
/// (M-8) unknown queue kind/action quarantine, custom-list batch not_found +
/// chunk aggregation, refresh error-code discrimination.
/// </summary>
public sealed class Audit20261222TraktTests : IDisposable
{
    private const string AccountA = "acct-audit-22";
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

    private readonly string _tempDir;
    private readonly string _connectionString;
    private readonly PersonalLibraryRepository _personalRepo;
    private readonly TraktCacheRepository _cacheRepo;
    private readonly SettingsRepository _settingsRepo;

    public Audit20261222TraktTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"tbd_trakt_audit22_{Guid.NewGuid():N}");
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
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best effort */ }
    }

    // ------------------------------------------------------------------ N2

    [Fact]
    public async Task Refresh_OwnerCancels_CoalescedCallerStillGetsRotatedTokenAndItPersists()
    {
        var store = new MemoryCredentialStore();
        store.Write(new TraktCredentialPayload("cid", "old-access", "old-refresh", "bearer",
            60, "public", FixedNow.ToUnixTimeSeconds(), AccountA));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var authClient = new BlockingRefreshAuthClient(started, release,
            new TraktTokenPair("new-access", "new-refresh", "bearer", 7200, "public",
                FixedNow.ToUnixTimeSeconds()));
        var service = new TraktAuthService(authClient, store,
            new TraktAuthConfig("cid", "https://localhost/cb"), new FakeTimeProvider(FixedNow));

        using var ownerCts = new CancellationTokenSource();
        var owner = service.GetAccessTokenAsync(cancellationToken: ownerCts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var coalesced = service.GetAccessTokenAsync();

        // Cancelling the first caller must not fault the coalesced waiter nor
        // discard the rotated pair.
        ownerCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => owner.WaitAsync(TimeSpan.FromSeconds(5)));

        release.TrySetResult();
        Assert.Equal("new-access", await coalesced.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("new-refresh", store.Read()?.RefreshToken);
        Assert.Equal(1, authClient.RefreshCalls);
    }

    // ------------------------------------------------------------------ H-3

    [Fact]
    public async Task DownstreamWatched_FetchFails_StaleCacheDoesNotResurrect_ThenFreshFetchApplies()
    {
        SeedMovie(1, 550);
        const string watchedJson =
            """[{"plays":1,"last_watched_at":"2026-12-20T12:00:00.000Z","movie":{"title":"M","year":2020,"ids":{"trakt":1,"tmdb":550}}}]""";
        _cacheRepo.SaveComplete(AccountA,
            TraktResourceSpec.WatchedMovies().ToCacheResourceKey(), watchedJson, FixedNow);

        var snapshot = new TraktLocalSnapshot(
            new[]
            {
                new TraktLocalCandidate(1, TraktMediaKind.Movie,
                    new TraktIdentity(TraktMediaKind.Movie, TmdbId: 550), TraktAvailability.Available)
            }, FixedNow);
        var client = new RecordingClient(AccountA) { FailWatchedMovies = true, WatchedMoviesJson = watchedJson };
        using var service = CreateSyncService(new StubAuthService(AccountA), client, snapshot);

        await service.SyncAsync();
        Assert.Empty(_personalRepo.GetWatchEvents(1));

        client.FailWatchedMovies = false;
        await service.SyncAsync();
        Assert.Single(_personalRepo.GetWatchEvents(1));
    }

    // ------------------------------------------------------------------ M-5

    [Fact]
    public async Task PushMovieWatched_NotFound_QueuesOfflineInsteadOfReportingSuccess()
    {
        var client = new RecordingClient(AccountA)
        {
            HistoryResponseJson = """{"added":{"movies":0},"not_found":{"movies":[{"ids":{"tmdb":550}}],"shows":[],"episodes":[]}}"""
        };
        using var service = CreateSyncService(new StubAuthService(AccountA), client);

        var ok = await service.PushMovieWatchedAsync(550, FixedNow, isWatched: true);

        Assert.False(ok);
        Assert.Contains(_personalRepo.ListTraktPendingWatched(), p => p.TmdbId == 550 && p.IsWatched);
    }

    [Fact]
    public async Task DrainWatched_NotFound_KeepsPendingRow()
    {
        _settingsRepo.Set("trakt_last_account_id", AccountA, FixedNow);
        _personalRepo.EnqueueTraktPendingWatched("MOVIE", 550, null, null, FixedNow, true, FixedNow);
        var client = new RecordingClient(AccountA)
        {
            HistoryResponseJson = """{"added":{"movies":0},"not_found":{"movies":[{"ids":{"tmdb":550}}],"shows":[],"episodes":[]}}"""
        };
        using var service = CreateSyncService(new StubAuthService(AccountA), client);

        await service.SyncAsync();

        Assert.Single(_personalRepo.ListTraktPendingWatched());
    }

    // ------------------------------------------------------------------ M-8

    [Fact]
    public async Task Drain_UnknownKindOrAction_QuarantinesInsteadOfRemoving()
    {
        _settingsRepo.Set("trakt_last_account_id", AccountA, FixedNow);
        // Watchlist table enforces valid media_kind/action at the schema CHECK level.
        Assert.Throws<SqliteException>(() =>
            _personalRepo.EnqueueTraktPendingWatchlist("MOVIE", 550, "ADDD", FixedNow));
        _personalRepo.EnqueueTraktPendingWatched("EPISODE", 603, null, null, FixedNow, true, FixedNow);
        var pendingJson = JsonSerializer.Serialize(new[]
        {
            new TraktPendingFavoriteAction("MOVIE", 694, "ADDD", FixedNow)
        });
        _settingsRepo.Set("trakt_pending_favorite_actions", pendingJson, FixedNow);

        var client = new RecordingClient(AccountA);
        using var service = CreateSyncService(new StubAuthService(AccountA), client);

        await service.SyncAsync();

        // Nothing was removed anywhere; every corrupt row survives for inspection.
        Assert.Empty(client.RemoveWatchlistIds);
        Assert.Empty(client.RemoveFavoriteIds);
        Assert.Single(_personalRepo.ListTraktPendingWatched());
        Assert.Contains("694", _settingsRepo.Get("trakt_pending_favorite_actions"));
    }

    // ------------------------------------------------------- custom list batch

    [Fact]
    public async Task PushBatchCustomListItems_NotFound_FailsAndKeepsPendingAction()
    {
        var listId = _personalRepo.CreateCustomList("Audit list", FixedNow);
        using (var conn = new SqliteConnection(_connectionString))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE custom_lists SET trakt_list_id = 4242 WHERE id = $id;
                DELETE FROM custom_list_pending_actions WHERE list_id = $id AND action_type = 'CREATE_LIST';
                """;
            cmd.Parameters.AddWithValue("$id", listId);
            cmd.ExecuteNonQuery();
        }
        _personalRepo.EnqueuePendingAction(listId, CustomListMediaKind.Movie, 550, "ADD", FixedNow);

        var client = new RecordingClient(AccountA)
        {
            ListItemsResponseJson = """{"added":{"movies":0,"shows":0},"existing":{"movies":0,"shows":0},"not_found":{"movies":[{"ids":{"tmdb":550}}],"shows":[]}}"""
        };
        using var service = CreateSyncService(new StubAuthService(AccountA), client);

        var ok = await service.PushBatchCustomListItemsAsync(
            listId, new long[] { 550 }, Array.Empty<long>(), isAdd: true);

        Assert.False(ok);
        Assert.Single(_personalRepo.ListPendingActions(listId));
    }

    [Fact]
    public async Task AddItemsToList_MultiChunk_AggregatesNotFoundFromEarlierChunk()
    {
        var handler = new SequenceHttpHandler(
            """{"added":{"movies":99,"shows":0},"not_found":{"movies":[{"ids":{"tmdb":1}}],"shows":[]}}""",
            """{"added":{"movies":50,"shows":0},"not_found":{"movies":[],"shows":[]}}""");
        using var http = new HttpClient(handler);
        using var client = new TraktDataClient(http);

        var ids = Enumerable.Range(1, 150).Select(i => (long)i).ToArray();
        var result = await client.AddItemsToListAsync(4242, ids, Array.Empty<long>(), "cid", "tok");

        Assert.Equal(149, result.GetProperty("added").GetProperty("movies").GetInt32());
        Assert.Equal(1, result.GetProperty("not_found").GetProperty("movies").GetArrayLength());
    }

    // ------------------------------------------------------------- auth client

    [Fact]
    public async Task RefreshToken_InvalidRequest400_IsNotInvalidGrant()
    {
        var handler = new FixedHttpHandler(HttpStatusCode.BadRequest,
            """{"error":"invalid_request","error_description":"bad redirect"}""");
        using var http = new HttpClient(handler);
        using var client = new TraktAuthClient(http);

        var ex = await Assert.ThrowsAsync<TraktAuthException>(
            () => client.RefreshTokenAsync("cid", "https://localhost/cb", "refresh"));
        Assert.IsNotType<TraktInvalidGrantException>(ex);
    }

    [Fact]
    public async Task RefreshToken_OversizedBody_FailsBounded()
    {
        var handler = new FixedHttpHandler(HttpStatusCode.OK, new string('x', 200_000));
        using var http = new HttpClient(handler);
        using var client = new TraktAuthClient(http);

        await Assert.ThrowsAsync<TraktAuthException>(
            () => client.RefreshTokenAsync("cid", "https://localhost/cb", "refresh"));
    }

    // ------------------------------------------------------------ helpers

    private TraktSyncService CreateSyncService(
        StubAuthService auth, RecordingClient client, TraktLocalSnapshot? snapshot = null) =>
        new(auth, client, _cacheRepo, new TraktAuthConfig("client-audit", "https://localhost/cb"),
            _settingsRepo, new FakeTimeProvider(FixedNow),
            snapshot is null ? null : new StaticSnapshotBuilder(snapshot), _personalRepo);

    private void SeedMovie(int id, int tmdbId)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO movies (id, title, year, provider, external_id, created_at, updated_at, date_added)
            VALUES ($id, 'M', 2020, 'tmdb', $tmdbId, $now, $now, $now);
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$tmdbId", tmdbId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$now", FixedNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        cmd.ExecuteNonQuery();
    }

    private sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StaticSnapshotBuilder(TraktLocalSnapshot snapshot) : ITraktLocalSnapshotBuilder
    {
        public Task<TraktLocalSnapshot> BuildSnapshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(snapshot);
    }

    private sealed class MemoryCredentialStore : ITraktCredentialStore
    {
        private TraktCredentialPayload? _payload;
        public TraktCredentialPayload? Read() => _payload;
        public void Write(TraktCredentialPayload payload) => _payload = payload;
        public void Delete() => _payload = null;
    }

    private sealed class BlockingRefreshAuthClient(
        TaskCompletionSource started, TaskCompletionSource release, TraktTokenPair result) : ITraktAuthClient
    {
        public int RefreshCalls { get; private set; }

        public async Task<TraktTokenPair> RefreshTokenAsync(
            string clientId, string redirectUri, string refreshToken, CancellationToken cancellationToken = default)
        {
            RefreshCalls++;
            started.TrySetResult();
            await release.Task;
            return result;
        }

        public Task<TraktDeviceCode> GenerateDeviceCodeAsync(string clientId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TraktDeviceCode("dev", "usr", "https://trakt.tv/activate", 600, 5, FixedNow));

        public Task<TraktPollResponse> PollDeviceTokenAsync(string deviceCode, string clientId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TraktPollResponse(TraktPollStatus.Pending));

        public Task RevokeTokenAsync(string clientId, string token, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class StubAuthService : ITraktAuthService
    {
        private TraktAuthState _state;
        public StubAuthService(string? accountId) =>
            _state = TraktAuthState.ConnectedState(accountId, FixedNow.AddHours(2));
        public TraktAuthState GetAuthState() => _state;
        public Task<TraktDeviceCode> BeginDeviceAuthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new TraktDeviceCode("dev", "usr", "https://trakt.tv/activate", 600, 5, FixedNow));
        public Task<TraktAuthState> CompleteDeviceAuthAsync(TraktDeviceCode deviceCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(_state);
        public Task<string> GetAccessTokenAsync(bool forceRefresh = false, string? rejectedAccessToken = null, CancellationToken cancellationToken = default) =>
            _state.IsConnected && !_state.RequiresReconnect
                ? Task.FromResult("token-1")
                : throw new TraktAuthException("Not connected");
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
            if (!_state.IsConnected) return Task.FromResult(false);
            _state = TraktAuthState.ConnectedState(accountId, FixedNow.AddHours(2));
            return Task.FromResult(true);
        }
    }

    private sealed class RecordingClient(string accountId) : TraktListWriterDataClientStubBase
    {
        public bool FailWatchedMovies { get; set; }
        public string WatchedMoviesJson { get; set; } = "[]";
        public string HistoryResponseJson { get; set; } = "{}";
        public string ListItemsResponseJson { get; set; } = "{}";
        public List<long> RemoveWatchlistIds { get; } = new();
        public List<long> RemoveFavoriteIds { get; } = new();

        public override Task<JsonElement> GetAccountAsync(string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            using var doc = JsonDocument.Parse(
                "{\"user\":{\"ids\":{\"uuid\":\"" + accountId + "\",\"slug\":\"" + accountId
                + "\"},\"username\":\"" + accountId + "\"}}");
            return Task.FromResult(doc.RootElement.Clone());
        }

        public override Task<JsonElement> GetResourceAsync(TraktResourceSpec spec, string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            if (spec.ResourceType == TraktResourceType.WatchedMovies)
            {
                if (FailWatchedMovies) throw new HttpRequestException("network down");
                using var watched = JsonDocument.Parse(WatchedMoviesJson);
                return Task.FromResult(watched.RootElement.Clone());
            }
            using var doc = JsonDocument.Parse("[]");
            return Task.FromResult(doc.RootElement.Clone());
        }

        public override Task<JsonElement> AddHistoryAsync(TraktSyncHistoryPayload payload, string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            using var doc = JsonDocument.Parse(HistoryResponseJson);
            return Task.FromResult(doc.RootElement.Clone());
        }

        public override Task<TraktSyncWriteResult> RemoveWatchlistAsync(long tmdbId, TraktMediaKind mediaKind, string token, string? clientId = null, CancellationToken ct = default)
        {
            RemoveWatchlistIds.Add(tmdbId);
            return Task.FromResult(new TraktSyncWriteResult(true, 1));
        }

        public override Task<TraktSyncWriteResult> RemoveFavoriteAsync(long tmdbId, TraktMediaKind mediaKind, string token, string? clientId = null, CancellationToken ct = default)
        {
            RemoveFavoriteIds.Add(tmdbId);
            return Task.FromResult(new TraktSyncWriteResult(true, 1));
        }

        public override Task<JsonElement> AddItemsToListAsync(long? listId, IReadOnlyList<long>? movieTmdbIds, IReadOnlyList<long>? showTmdbIds, string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            using var doc = JsonDocument.Parse(ListItemsResponseJson);
            return Task.FromResult(doc.RootElement.Clone());
        }
    }

    private sealed class SequenceHttpHandler(params string[] responses) : HttpMessageHandler
    {
        private int _index;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var json = responses[Math.Min(_index++, responses.Length - 1)];
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class FixedHttpHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
    }
}
