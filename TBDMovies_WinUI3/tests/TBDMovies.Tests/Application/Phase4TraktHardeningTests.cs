using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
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
/// Discriminating unit tests for Phase 4 Trakt auth and push hardening:
/// H3 (shared gated push helper: disconnect/account-switch races, _activeNetworkCts,
///     SyncCompleted only on success, tmdbId range validation, PushMovieWatchedAsync watchlist fallback),
/// H4 (uniform Unauthorized abort across Steps 5-12 &amp; drain loops + MutateWithAuthRetryAsync on custom-list writes),
/// H6 (TraktInvalidGrantException persists RequiresReconnect marker, bumps generation, clears AccountId),
/// H7 (_authGate released around HTTP I/O in TraktAuthService with generation re-check).
/// </summary>
public sealed class Phase4TraktHardeningTests : IDisposable
{
    private const string AccountId = "acct-p4-alpha";
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 20, 14, 0, 0, TimeSpan.Zero);

    private readonly string _tempDir;
    private readonly string _connectionString;
    private readonly PersonalLibraryRepository _personalRepo;
    private readonly TraktCacheRepository _cacheRepo;
    private readonly SettingsRepository _settingsRepo;

    public Phase4TraktHardeningTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"tbd_trakt_p4_{Guid.NewGuid():N}");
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
    // H3 Tests
    // -------------------------------------------------------------------------

    [Fact]
    public async Task H3_PushMovieWatchedAsync_OnError_EnqueuesPendingWatchedAndWatchlistRemove_WithoutFiringSyncCompleted()
    {
        SeedMovie(1, "Movie A", 2020, tmdbId: 550);
        SeedMovie(2, "Movie B", 2021, tmdbId: 603);

        var auth = new StubAuthService(AccountId, "token-1");
        var client = new HardeningTraktClientFake(AccountId)
        {
            OnAddHistoryAsync = (_, _, _) => throw new HttpRequestException("Network down")
        };

        using var service = CreateSyncService(auth, client);
        var syncCompletedCount = 0;
        service.SyncCompleted += (_, _) => Interlocked.Increment(ref syncCompletedCount);

        var ok = await service.PushMovieWatchedAsync(550, FixedNow, isWatched: true);

        Assert.False(ok);
        Assert.Equal(0, syncCompletedCount);

        var pendingWatched = _personalRepo.ListTraktPendingWatched();
        Assert.Contains(pendingWatched, p => p.MediaKind == "MOVIE" && p.TmdbId == 550 && p.IsWatched);
        Assert.DoesNotContain(pendingWatched, p => p.TmdbId == 603);

        var pendingWatchlist = _personalRepo.ListTraktPendingWatchlist();
        Assert.Contains(pendingWatchlist, p => p.MediaKind == "MOVIE" && p.TmdbId == 550 && p.Action == "REMOVE");
        Assert.DoesNotContain(pendingWatchlist, p => p.TmdbId == 603);
    }

    [Fact]
    public async Task H3_PushMethods_RejectOutOfRangeTmdbId_AndFilterBatchWithoutOverflow()
    {
        var listId = _personalRepo.UpsertTraktCustomList("Favorites", traktListId: 4001, traktSlug: "favorites", FixedNow);
        var auth = new StubAuthService(AccountId, "token-1");
        var client = new HardeningTraktClientFake(AccountId);

        using var service = CreateSyncService(auth, client);
        var syncCompletedCount = 0;
        service.SyncCompleted += (_, _) => Interlocked.Increment(ref syncCompletedCount);

        long overflowId = (long)int.MaxValue + 42L;

        Assert.False(await service.PushMovieWatchlistAsync(overflowId, inWatchlist: true));
        Assert.False(await service.PushShowWatchlistAsync(overflowId, inWatchlist: true));
        Assert.False(await service.PushMovieFavoriteAsync(overflowId, isFavorite: true));
        Assert.False(await service.PushShowFavoriteAsync(overflowId, isFavorite: true));
        Assert.False(await service.PushCustomListItemAsync(listId, TraktMediaKind.Movie, overflowId, isAdd: true));
        Assert.Equal(0, syncCompletedCount);
        Assert.Empty(_personalRepo.ListTraktPendingWatchlist());

        // Batch push with one valid ID and one overflowing ID must push only the valid ID and fire SyncCompleted once
        var batchOk = await service.PushBatchWatchlistAsync(
            new[] { 550L, overflowId },
            new[] { 1399L, -5L },
            isWatchlisted: true);

        Assert.True(batchOk);
        Assert.Equal(1, syncCompletedCount);
        Assert.Equal(new[] { 550L }, client.LastWatchlistBatchMovies);
        Assert.Equal(new[] { 1399L }, client.LastWatchlistBatchShows);
    }

    [Fact]
    public async Task H3_PushInFlight_CancelledByDisconnectAsync_DoesNotEnqueueOrFireSyncCompleted()
    {
        var auth = new StubAuthService(AccountId, "token-1");
        var pushStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new HardeningTraktClientFake(AccountId)
        {
            OnAddHistoryAsync = async (_, _, ct) =>
            {
                pushStarted.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }
        };

        using var service = CreateSyncService(auth, client);
        var syncCompletedCount = 0;
        service.SyncCompleted += (_, _) => Interlocked.Increment(ref syncCompletedCount);

        var pushTask = service.PushMovieWatchedAsync(550, FixedNow, isWatched: true);
        await pushStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // DisconnectAsync cancels _activeNetworkCts, immediately aborting the in-flight push
        await service.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var pushResult = await pushTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(pushResult);
        Assert.Equal(0, syncCompletedCount);
        Assert.Empty(_personalRepo.ListTraktPendingWatched());
        Assert.Empty(_personalRepo.ListTraktPendingWatchlist());
    }

    [Fact]
    public async Task H3_PushFailure_DoesNotFireSyncCompleted_WhileSubsequentSuccessDoes()
    {
        var auth = new StubAuthService(AccountId, "token-1");
        var failNext = true;
        var client = new HardeningTraktClientFake(AccountId)
        {
            OnAddWatchlistAsync = (_, _, _, _) =>
                Task.FromResult(failNext ? new TraktSyncWriteResult(false, 0, "503") : new TraktSyncWriteResult(true, 1))
        };

        using var service = CreateSyncService(auth, client);
        var syncCompletedCount = 0;
        service.SyncCompleted += (_, _) => Interlocked.Increment(ref syncCompletedCount);

        var failed = await service.PushMovieWatchlistAsync(550, inWatchlist: true);
        Assert.False(failed);
        Assert.Equal(0, syncCompletedCount);
        Assert.Single(_personalRepo.ListTraktPendingWatchlist());

        failNext = false;
        var succeeded = await service.PushMovieWatchlistAsync(550, inWatchlist: true);
        Assert.True(succeeded);
        Assert.Equal(1, syncCompletedCount);
        Assert.Empty(_personalRepo.ListTraktPendingWatchlist());
    }

    // -------------------------------------------------------------------------
    // H4 Tests
    // -------------------------------------------------------------------------

    [Fact]
    public async Task H4_SyncAsync_Step7FavoritesDrainUnauthorized_AbortsWithUnauthorized()
    {
        var auth = new StubAuthService(AccountId, "token-1", rejectRefresh: true);
        var client = new HardeningTraktClientFake(AccountId)
        {
            OnAddFavoriteAsync = (_, _, _, _) =>
                throw new TraktClientException(TraktFailureKind.Unauthorized, "401 Unauthorized", "sync/favorites", HttpStatusCode.Unauthorized)
        };

        // Pre-seed two pending favorite actions in settings
        var pendingJson = JsonSerializer.Serialize(new[]
        {
            new TraktPendingFavoriteAction("MOVIE", 550, "ADD", FixedNow.AddMinutes(-2)),
            new TraktPendingFavoriteAction("MOVIE", 603, "ADD", FixedNow.AddMinutes(-1))
        });
        _settingsRepo.Set("trakt_pending_favorite_actions", pendingJson, FixedNow);

        using var service = CreateSyncService(auth, client);
        var result = await service.SyncAsync();

        Assert.False(result.Success);
        Assert.Equal(TraktSyncFailureKind.Unauthorized, result.FailureKind);
        Assert.Equal(TraktSyncFailureKind.Unauthorized, service.GetSyncState().LastFailureKind);
    }

    [Fact]
    public async Task H4_SyncAsync_Step10RatingsDrainUnauthorized_AbortsWithUnauthorized()
    {
        var auth = new StubAuthService(AccountId, "token-1", rejectRefresh: true);
        var client = new HardeningTraktClientFake(AccountId)
        {
            OnSetRatingAsync = (_, _, _, _, _, _, _, _) =>
                throw new TraktClientException(TraktFailureKind.Unauthorized, "401 Unauthorized", "sync/ratings", HttpStatusCode.Unauthorized)
        };

        _personalRepo.EnqueueTraktPendingRating("MOVIE", 550, null, null, 8, FixedNow.AddMinutes(-2), FixedNow.AddMinutes(-2));
        _personalRepo.EnqueueTraktPendingRating("MOVIE", 603, null, null, 9, FixedNow.AddMinutes(-1), FixedNow.AddMinutes(-1));

        using var service = CreateSyncService(auth, client);
        var result = await service.SyncAsync();

        Assert.False(result.Success);
        Assert.Equal(TraktSyncFailureKind.Unauthorized, result.FailureKind);
        Assert.Equal(TraktSyncFailureKind.Unauthorized, service.GetSyncState().LastFailureKind);
    }

    [Fact]
    public async Task H4_SyncAsync_Step12PlaybackProgressUnauthorized_AbortsWithUnauthorized()
    {
        SeedMovie(1, "Movie A", 2020, tmdbId: 550);
        SeedMovie(2, "Movie B", 2021, tmdbId: 603);

        var auth = new StubAuthService(AccountId, "token-1", rejectRefresh: true);
        var client = new HardeningTraktClientFake(AccountId)
        {
            FailResourceWithUnauthorized = TraktResourceSpec.PlaybackProgress().ToCacheResourceKey()
        };

        var snapshot = BuildSnapshot(new[] { (1, 550), (2, 603) });
        using var service = CreateSyncService(
            auth,
            client,
            snapshot,
            resolvePlaybackFile: (_, localId) => (localId, 7200.0));

        var result = await service.SyncAsync();

        Assert.False(result.Success);
        Assert.Equal(TraktSyncFailureKind.Unauthorized, result.FailureKind);
        Assert.Equal(TraktSyncFailureKind.Unauthorized, service.GetSyncState().LastFailureKind);
    }

    [Fact]
    public async Task H4_DrainUpstreamCustomListMutations_RetriesOn401ViaMutateWithAuthRetryAsync()
    {
        SeedMovie(1, "Movie A", 2020, tmdbId: 550);
        SeedMovie(2, "Movie B", 2021, tmdbId: 603);

        // 1. Unlinked local list with an existing member (tests CreateCustomListAsync + AddMovieToListAsync retry)
        var newListId = _personalRepo.CreateCustomList("Retry Created List", FixedNow);
        _personalRepo.UpsertLocalMediaInCustomList(newListId, CustomListMediaKind.Movie, localId: 1, tmdbId: 550, FixedNow);

        // 2. Linked list with a pending ADD action (tests pending action AddMovieToListAsync retry)
        var linkedListId = _personalRepo.UpsertTraktCustomList("Existing Linked", traktListId: 3001, traktSlug: "existing-linked", FixedNow);
        _personalRepo.UpsertLocalMediaInCustomList(linkedListId, CustomListMediaKind.Movie, localId: 2, tmdbId: 603, FixedNow);
        _personalRepo.EnqueuePendingAction(linkedListId, CustomListMediaKind.Movie, 603, "ADD", FixedNow);

        // 3. Locally deleted list (tests DeleteCustomListAsync retry)
        var deletedListId = _personalRepo.UpsertTraktCustomList("To Delete", traktListId: 3002, traktSlug: "to-delete", FixedNow);
        _personalRepo.DeleteCustomList(deletedListId);

        var auth = new StubAuthService(AccountId, initialToken: "expired-token", refreshedToken: "fresh-token");
        var client = new HardeningTraktClientFake(AccountId)
        {
            RequireFreshTokenForListWrites = true,
            ExpectedFreshToken = "fresh-token"
        };
        client.AddRemoteList(3001, "Existing Linked", "existing-linked");

        var snapshot = BuildSnapshot(new[] { (1, 550), (2, 603) });
        using var service = CreateSyncService(auth, client, snapshot);

        var result = await service.SyncAsync();

        Assert.True(result.Success);
        Assert.True(auth.RefreshCount >= 1);
        Assert.Contains(3002L, client.DeletedListIds);

        var lists = _personalRepo.ListCustomLists();
        var created = Assert.Single(lists, l => l.Name == "Retry Created List");
        Assert.True(created.TraktListId.HasValue && created.TraktListId.Value > 0);
        Assert.DoesNotContain(lists, l => l.Name == "To Delete");
        Assert.Empty(_personalRepo.ListPendingActions(linkedListId));
    }

    // -------------------------------------------------------------------------
    // H6 & H7 Tests (TraktAuthService)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task H6_InvalidGrant_PersistsRequiresReconnectMarker_BumpsGeneration_AndClearsAccountId()
    {
        var time = new FakeTimeProvider(FixedNow);
        var store = new InMemoryCredentialStore();
        var config = new TraktAuthConfig("client-p4", "https://localhost/cb");

        store.Write(new TraktCredentialPayload(
            config.ClientId,
            "expiring-access",
            "revoked-refresh",
            "bearer",
            60,
            "public",
            FixedNow.ToUnixTimeSeconds(),
            AccountId: "acct-old",
            RequiresReconnect: false));

        var authClient = new BlockingTraktAuthClient
        {
            OnRefreshAsync = (_, _, _, _) => throw new TraktInvalidGrantException("invalid_grant")
        };

        var service = new TraktAuthService(authClient, store, config, time);
        Assert.Equal("acct-old", service.GetAuthState().AccountId);

        await Assert.ThrowsAsync<TraktAuthException>(() => service.GetAccessTokenAsync());

        var persisted = store.Read();
        Assert.NotNull(persisted);
        Assert.True(persisted.RequiresReconnect);
        Assert.Equal(string.Empty, persisted.AccessToken);
        Assert.Equal(string.Empty, persisted.RefreshToken);
        Assert.Null(persisted.AccountId);

        var state = service.GetAuthState();
        Assert.False(state.IsConnected);
        Assert.True(state.RequiresReconnect);
        Assert.Null(state.AccountId);

        // Late account verification with old token must be rejected
        Assert.False(await service.RecordVerifiedAccountAsync("acct-old", "expiring-access"));

        // Fail-closed across restart
        var restarted = new TraktAuthService(authClient, store, config, time);
        Assert.True(restarted.GetAuthState().RequiresReconnect);
        Assert.False(restarted.GetAuthState().IsConnected);
        Assert.Null(restarted.GetAuthState().AccountId);
    }

    [Fact]
    public async Task H7_DisconnectAsync_DoesNotBlockWhileRefreshHttpInFlight_AndStaleRefreshDoesNotOverwriteState()
    {
        var time = new FakeTimeProvider(FixedNow);
        var store = new InMemoryCredentialStore();
        var config = new TraktAuthConfig("client-p4", "https://localhost/cb");

        store.Write(new TraktCredentialPayload(
            config.ClientId,
            "access-old",
            "refresh-old",
            "bearer",
            3600,
            "public",
            FixedNow.ToUnixTimeSeconds(),
            AccountId: "acct-1",
            RequiresReconnect: false));

        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource<TraktTokenPair>(TaskCreationOptions.RunContinuationsAsynchronously);

        var authClient = new BlockingTraktAuthClient
        {
            OnRefreshAsync = async (_, _, _, _) =>
            {
                refreshStarted.TrySetResult();
                return await releaseRefresh.Task;
            }
        };

        var service = new TraktAuthService(authClient, store, config, time);

        var refreshTask = service.GetAccessTokenAsync(forceRefresh: true);
        await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // DisconnectAsync MUST NOT block on _authGate while RefreshTokenAsync HTTP call is in flight
        await service.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(service.GetAuthState().IsConnected);
        Assert.False(service.GetAuthState().RequiresReconnect);
        Assert.Null(store.Read());

        // Now complete the stale refresh HTTP call
        releaseRefresh.SetResult(new TraktTokenPair("stale-new-access", "stale-new-refresh", "bearer", 7200, "public", FixedNow.ToUnixTimeSeconds()));

        var ex = await Assert.ThrowsAsync<TraktAuthException>(() => refreshTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("superseded", ex.Message, StringComparison.OrdinalIgnoreCase);

        // Disconnected state and empty store must remain untouched
        Assert.Null(store.Read());
        Assert.False(service.GetAuthState().IsConnected);
        Assert.False(service.GetAuthState().RequiresReconnect);
    }

    [Fact]
    public async Task H7_DisconnectAsync_ReleasesAuthGateBeforeRevokeHttp_SoBeginDeviceAuthDoesNotBlock()
    {
        var time = new FakeTimeProvider(FixedNow);
        var store = new InMemoryCredentialStore();
        var config = new TraktAuthConfig("client-p4", "https://localhost/cb");

        store.Write(new TraktCredentialPayload(
            config.ClientId,
            "access-to-revoke",
            "refresh-1",
            "bearer",
            3600,
            "public",
            FixedNow.ToUnixTimeSeconds(),
            AccountId: "acct-1",
            RequiresReconnect: false));

        var revokeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRevoke = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var authClient = new BlockingTraktAuthClient
        {
            OnRevokeAsync = async (_, _, _) =>
            {
                revokeStarted.TrySetResult();
                await releaseRevoke.Task;
            }
        };

        var service = new TraktAuthService(authClient, store, config, time);

        var disconnectTask = service.DisconnectAsync();
        await revokeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Local state is already cleared and BeginDeviceAuthAsync can proceed without waiting for RevokeTokenAsync
        Assert.False(service.GetAuthState().IsConnected);
        Assert.Null(store.Read());

        var deviceCode = await service.BeginDeviceAuthAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(string.IsNullOrWhiteSpace(deviceCode.DeviceCode));

        releaseRevoke.SetResult();
        await disconnectTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // -------------------------------------------------------------------------
    // Helpers & Fakes
    // -------------------------------------------------------------------------

    private TraktSyncService CreateSyncService(
        ITraktAuthService auth,
        ITraktDataClient client,
        TraktLocalSnapshot? snapshot = null,
        Func<TraktMediaKind, int, (int MediaFileId, double? DurationSeconds)?>? resolvePlaybackFile = null)
    {
        return new TraktSyncService(
            auth,
            client,
            _cacheRepo,
            new TraktAuthConfig("client-p4", "https://localhost/cb"),
            _settingsRepo,
            new FakeTimeProvider(FixedNow),
            snapshot is null ? null : new StaticSnapshotBuilder(snapshot),
            _personalRepo,
            resolvePlaybackFile: resolvePlaybackFile);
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

    private static TraktLocalSnapshot BuildSnapshot(IReadOnlyList<(int LocalId, int TmdbId)> movies)
    {
        var candidates = movies.Select(m => new TraktLocalCandidate(
            LocalId: m.LocalId,
            Kind: TraktMediaKind.Movie,
            Identity: new TraktIdentity(TraktMediaKind.Movie, TmdbId: m.TmdbId),
            Availability: TraktAvailability.Available)).ToList();
        return new TraktLocalSnapshot(candidates, FixedNow);
    }

    private sealed class StaticSnapshotBuilder(TraktLocalSnapshot snapshot) : ITraktLocalSnapshotBuilder
    {
        public Task<TraktLocalSnapshot> BuildSnapshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(snapshot);
    }

    private sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class InMemoryCredentialStore : ITraktCredentialStore
    {
        private TraktCredentialPayload? _payload;
        public TraktCredentialPayload? Read() => _payload;
        public void Write(TraktCredentialPayload payload) => _payload = payload;
        public void Delete() => _payload = null;
    }

    private sealed class BlockingTraktAuthClient : ITraktAuthClient
    {
        public Func<string, string, string, CancellationToken, Task<TraktTokenPair>>? OnRefreshAsync { get; set; }
        public Func<string, string, CancellationToken, Task>? OnRevokeAsync { get; set; }

        public Task<TraktDeviceCode> GenerateDeviceCodeAsync(string clientId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TraktDeviceCode("dev-code-1", "USER-1", "https://trakt.tv/activate", 600, 5, FixedNow));

        public Task<TraktPollResponse> PollDeviceTokenAsync(string deviceCode, string clientId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TraktPollResponse(TraktPollStatus.Pending));

        public Task<TraktTokenPair> RefreshTokenAsync(string clientId, string redirectUri, string refreshToken, CancellationToken cancellationToken = default)
        {
            if (OnRefreshAsync is not null)
            {
                return OnRefreshAsync(clientId, redirectUri, refreshToken, cancellationToken);
            }
            return Task.FromResult(new TraktTokenPair("refreshed-access", "refreshed-refresh", "bearer", 7200, "public", FixedNow.ToUnixTimeSeconds()));
        }

        public Task RevokeTokenAsync(string clientId, string token, CancellationToken cancellationToken = default)
        {
            if (OnRevokeAsync is not null)
            {
                return OnRevokeAsync(clientId, token, cancellationToken);
            }
            return Task.CompletedTask;
        }
    }

    private sealed class StubAuthService : ITraktAuthService
    {
        private readonly string _refreshedToken;
        private readonly bool _rejectRefresh;
        private string _activeToken;
        private TraktAuthState _state;

        public int RefreshCount { get; private set; }

        public StubAuthService(string accountId, string initialToken, string refreshedToken = "refreshed-token", bool rejectRefresh = false)
        {
            _activeToken = initialToken;
            _refreshedToken = refreshedToken;
            _rejectRefresh = rejectRefresh;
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

            if (forceRefresh)
            {
                RefreshCount++;
                if (_rejectRefresh)
                {
                    _state = TraktAuthState.RequiresReconnection;
                    throw new TraktInvalidGrantException("invalid_grant");
                }
                _activeToken = _refreshedToken;
            }
            return Task.FromResult(_activeToken);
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
            if (!_state.IsConnected || !string.Equals(_activeToken, expectedAccessToken, StringComparison.Ordinal))
            {
                return Task.FromResult(false);
            }
            _state = TraktAuthState.ConnectedState(accountId, FixedNow.AddHours(2));
            return Task.FromResult(true);
        }
    }

    private sealed class HardeningTraktClientFake : TraktListWriterDataClientStubBase
    {
        private readonly string _accountId;
        private readonly List<(long Id, string Name, string Slug)> _remoteLists = new();
        private long _nextListId = 6000;

        public Func<TraktSyncHistoryPayload, string, CancellationToken, Task>? OnAddHistoryAsync { get; set; }
        public Func<long, TraktMediaKind, string, CancellationToken, Task<TraktSyncWriteResult>>? OnAddWatchlistAsync { get; set; }
        public Func<long, TraktMediaKind, string, CancellationToken, Task<TraktSyncWriteResult>>? OnAddFavoriteAsync { get; set; }
        public Func<string, int, int?, int?, int, DateTimeOffset, string, CancellationToken, Task<TraktSyncWriteResult>>? OnSetRatingAsync { get; set; }
        public string? FailResourceWithUnauthorized { get; set; }
        public bool RequireFreshTokenForListWrites { get; set; }
        public string ExpectedFreshToken { get; set; } = "fresh-token";
        public IReadOnlyList<long> LastWatchlistBatchMovies { get; private set; } = Array.Empty<long>();
        public IReadOnlyList<long> LastWatchlistBatchShows { get; private set; } = Array.Empty<long>();
        public List<long> DeletedListIds { get; } = new();

        public HardeningTraktClientFake(string accountId) => _accountId = accountId;

        public void AddRemoteList(long id, string name, string slug) => _remoteLists.Add((id, name, slug));

        public override Task<JsonElement> GetAccountAsync(string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            var json = $"{{\"user\":{{\"ids\":{{\"uuid\":\"{_accountId}\",\"slug\":\"{_accountId}\"}},\"username\":\"{_accountId}\"}}}}";
            using var doc = JsonDocument.Parse(json);
            return Task.FromResult(doc.RootElement.Clone());
        }

        public override Task<JsonElement> GetResourceAsync(TraktResourceSpec spec, string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            var key = spec.ToCacheResourceKey();
            if (!string.IsNullOrEmpty(FailResourceWithUnauthorized) &&
                string.Equals(key, FailResourceWithUnauthorized, StringComparison.OrdinalIgnoreCase))
            {
                throw new TraktClientException(TraktFailureKind.Unauthorized, "401 Unauthorized", key, HttpStatusCode.Unauthorized);
            }

            if (key == TraktCacheResourceKeys.Lists)
            {
                var items = _remoteLists.Select(l => new { name = l.Name, ids = new { trakt = l.Id, slug = l.Slug } });
                using var doc = JsonDocument.Parse(JsonSerializer.Serialize(items));
                return Task.FromResult(doc.RootElement.Clone());
            }

            using var emptyDoc = JsonDocument.Parse("[]");
            return Task.FromResult(emptyDoc.RootElement.Clone());
        }

        public override async Task<JsonElement> AddHistoryAsync(TraktSyncHistoryPayload payload, string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            if (OnAddHistoryAsync is not null)
            {
                await OnAddHistoryAsync(payload, accessToken, cancellationToken);
            }
            using var doc = JsonDocument.Parse("{}");
            return doc.RootElement.Clone();
        }

        public override Task<JsonElement> RemoveHistoryAsync(TraktSyncHistoryPayload payload, string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            using var doc = JsonDocument.Parse("{}");
            return Task.FromResult(doc.RootElement.Clone());
        }

        public override Task<TraktSyncWriteResult> AddWatchlistAsync(long tmdbId, TraktMediaKind mediaKind, string accessToken, string? clientId = null, CancellationToken cancellationToken = default)
        {
            if (OnAddWatchlistAsync is not null)
            {
                return OnAddWatchlistAsync(tmdbId, mediaKind, accessToken, cancellationToken);
            }
            return Task.FromResult(new TraktSyncWriteResult(true, 1));
        }

        public override Task<TraktSyncWriteResult> RemoveWatchlistAsync(long tmdbId, TraktMediaKind mediaKind, string accessToken, string? clientId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TraktSyncWriteResult(true, 1));

        public override Task<TraktSyncWriteResult> AddWatchlistBatchAsync(IReadOnlyList<long>? movieTmdbIds, IReadOnlyList<long>? showTmdbIds, string accessToken, string? clientId = null, CancellationToken cancellationToken = default)
        {
            LastWatchlistBatchMovies = movieTmdbIds?.ToArray() ?? Array.Empty<long>();
            LastWatchlistBatchShows = showTmdbIds?.ToArray() ?? Array.Empty<long>();
            return Task.FromResult(new TraktSyncWriteResult(true, LastWatchlistBatchMovies.Count + LastWatchlistBatchShows.Count));
        }

        public override Task<TraktSyncWriteResult> RemoveWatchlistBatchAsync(IReadOnlyList<long>? movieTmdbIds, IReadOnlyList<long>? showTmdbIds, string accessToken, string? clientId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TraktSyncWriteResult(true, 0));

        public override Task<TraktSyncWriteResult> AddFavoriteAsync(long tmdbId, TraktMediaKind mediaKind, string accessToken, string? clientId = null, CancellationToken cancellationToken = default)
        {
            if (OnAddFavoriteAsync is not null)
            {
                return OnAddFavoriteAsync(tmdbId, mediaKind, accessToken, cancellationToken);
            }
            return Task.FromResult(new TraktSyncWriteResult(true, 1));
        }

        public override Task<TraktSyncWriteResult> RemoveFavoriteAsync(long tmdbId, TraktMediaKind mediaKind, string accessToken, string? clientId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TraktSyncWriteResult(true, 1));

        public override Task<TraktSyncWriteResult> AddFavoritesBatchAsync(IReadOnlyList<long>? movieTmdbIds, IReadOnlyList<long>? showTmdbIds, string accessToken, string? clientId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TraktSyncWriteResult(true, 0));

        public override Task<TraktSyncWriteResult> RemoveFavoritesBatchAsync(IReadOnlyList<long>? movieTmdbIds, IReadOnlyList<long>? showTmdbIds, string accessToken, string? clientId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TraktSyncWriteResult(true, 0));

        public override Task<TraktSyncWriteResult> AddCollectionBatchAsync(IReadOnlyList<long>? movieTmdbIds, IReadOnlyList<long>? showTmdbIds, string accessToken, string? clientId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TraktSyncWriteResult(true, 0));

        public override Task<TraktSyncWriteResult> SetRatingAsync(string mediaKind, int tmdbId, int? seasonNumber, int? episodeNumber, int rating, DateTimeOffset ratedAt, string accessToken, string? clientId = null, CancellationToken cancellationToken = default)
        {
            if (OnSetRatingAsync is not null)
            {
                return OnSetRatingAsync(mediaKind, tmdbId, seasonNumber, episodeNumber, rating, ratedAt, accessToken, cancellationToken);
            }
            return Task.FromResult(new TraktSyncWriteResult(true, 1));
        }

        public override Task<TraktSyncWriteResult> RemoveRatingAsync(string mediaKind, int tmdbId, int? seasonNumber, int? episodeNumber, string accessToken, string? clientId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TraktSyncWriteResult(true, 1));

        private void CheckListWriteToken(string accessToken, string endpoint)
        {
            if (RequireFreshTokenForListWrites && !string.Equals(accessToken, ExpectedFreshToken, StringComparison.Ordinal))
            {
                throw new TraktClientException(TraktFailureKind.Unauthorized, "401 Unauthorized", endpoint, HttpStatusCode.Unauthorized);
            }
        }

        public override Task<JsonElement> CreateCustomListAsync(string name, string? description, string privacy, string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            CheckListWriteToken(accessToken, "users/me/lists");
            var id = ++_nextListId;
            var slug = name.ToLowerInvariant().Replace(' ', '-');
            _remoteLists.Add((id, name, slug));
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { name, ids = new { trakt = id, slug } }));
            return Task.FromResult(doc.RootElement.Clone());
        }

        public override Task DeleteCustomListAsync(long traktListId, string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            CheckListWriteToken(accessToken, $"users/me/lists/{traktListId}");
            DeletedListIds.Add(traktListId);
            _remoteLists.RemoveAll(l => l.Id == traktListId);
            return Task.CompletedTask;
        }

        public override Task<JsonElement> AddMovieToListAsync(long? traktListId, long tmdbId, string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            CheckListWriteToken(accessToken, $"users/me/lists/{traktListId}/items");
            using var doc = JsonDocument.Parse("{}");
            return Task.FromResult(doc.RootElement.Clone());
        }

        public override Task<JsonElement> RemoveMovieFromListAsync(long? traktListId, long tmdbId, string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            CheckListWriteToken(accessToken, $"users/me/lists/{traktListId}/items/remove");
            using var doc = JsonDocument.Parse("{}");
            return Task.FromResult(doc.RootElement.Clone());
        }

        public override Task<JsonElement> AddShowToListAsync(long? traktListId, long tmdbId, string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            CheckListWriteToken(accessToken, $"users/me/lists/{traktListId}/items");
            using var doc = JsonDocument.Parse("{}");
            return Task.FromResult(doc.RootElement.Clone());
        }

        public override Task<JsonElement> RemoveShowFromListAsync(long? traktListId, long tmdbId, string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            CheckListWriteToken(accessToken, $"users/me/lists/{traktListId}/items/remove");
            using var doc = JsonDocument.Parse("{}");
            return Task.FromResult(doc.RootElement.Clone());
        }
    }
}
