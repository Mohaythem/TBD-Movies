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
/// Audit 2026-12-31 fixer F1 (Trakt): B-H1 sync must not report success
/// while pending drains/reconciles fail, A-M1 connect-time auto-sync must
/// not be dropped by the operation gate, A-S2 exactly-250 unpaginated
/// snapshot probes with limit=251 instead of throwing forever.
/// </summary>
public sealed class Audit20261231TraktTests : IDisposable
{
    private const string Account = "acct-audit-31";
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    private readonly string _tempDir;
    private readonly string _connectionString;
    private readonly PersonalLibraryRepository _personalRepo;
    private readonly TraktCacheRepository _cacheRepo;
    private readonly SettingsRepository _settingsRepo;

    public Audit20261231TraktTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"tbd_trakt_audit31_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_tempDir, "library.db")
        }.ToString();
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

    // ------------------------------------------------------------- B-H1

    [Fact]
    public async Task Sync_CleanQueues_ReportsSuccess()
    {
        _settingsRepo.Set("trakt_last_account_id", Account, FixedNow);
        using var service = CreateSyncService(new StubAuthService(Account), new StubDataClient());

        var result = await service.SyncAsync();

        Assert.True(result.Success);
        Assert.Equal(0, result.FailedResources);
        Assert.NotNull(service.GetSyncState().LastSyncSuccessAt);
    }

    [Fact]
    public async Task Sync_PendingWatchlistWriteNotApplied_ReportsFailureAndKeepsRow()
    {
        _settingsRepo.Set("trakt_last_account_id", Account, FixedNow);
        _personalRepo.EnqueueTraktPendingWatchlist("MOVIE", 550, "ADD", FixedNow);
        var client = new StubDataClient
        {
            WatchlistWriteResult = new TraktSyncWriteResult(false, 0, "boom")
        };
        using var service = CreateSyncService(new StubAuthService(Account), client);

        var result = await service.SyncAsync();

        // B-H1: the undrained row must fail the sync, not hide under success.
        Assert.False(result.Success);
        Assert.True(result.FailedResources >= 1);
        Assert.Null(service.GetSyncState().LastSyncSuccessAt);
        Assert.Single(_personalRepo.ListTraktPendingWatchlist());
    }

    [Fact]
    public async Task Sync_QuarantinedWatchedRow_ReportsFailureAndKeepsRow()
    {
        _settingsRepo.Set("trakt_last_account_id", Account, FixedNow);
        // Episode row without coordinates is quarantined forever; that must
        // be visible as a failed sync instead of silent success.
        _personalRepo.EnqueueTraktPendingWatched("EPISODE", 603, null, null, FixedNow, true, FixedNow);
        using var service = CreateSyncService(new StubAuthService(Account), new StubDataClient());

        var result = await service.SyncAsync();

        Assert.False(result.Success);
        Assert.True(result.FailedResources >= 1);
        Assert.Single(_personalRepo.ListTraktPendingWatched());
    }

    [Fact]
    public async Task ReconcileCustomLists_UnprotectedMember_IsNotPruned_GuardedControlIs()
    {
        // B-H1 protective-ADD guard: a member whose pending ADD could not be
        // enqueued this cycle must survive downstream pruning even though it
        // is absent remotely; an unguarded absent member is still pruned.
        var guardedListId = _personalRepo.UpsertTraktCustomList("Guarded", 777, "guarded", FixedNow);
        _personalRepo.AddCloudMediaToCustomList(
            guardedListId, CustomListMediaKind.Movie, 550, FixedNow, "Movie", 2020, recordPending: false);
        var controlListId = _personalRepo.UpsertTraktCustomList("Control", 888, "control", FixedNow);
        _personalRepo.AddCloudMediaToCustomList(
            controlListId, CustomListMediaKind.Movie, 551, FixedNow, "Other", 2021, recordPending: false);

        _cacheRepo.SaveComplete(Account, TraktCacheResourceKeys.Lists,
            """[{"name":"Guarded","ids":{"trakt":777,"slug":"guarded"}},{"name":"Control","ids":{"trakt":888,"slug":"control"}}]""",
            FixedNow);
        _cacheRepo.SaveComplete(Account, TraktCacheResourceKeys.ListItems("777"), "[]", FixedNow);
        _cacheRepo.SaveComplete(Account, TraktCacheResourceKeys.ListItems("888"), "[]", FixedNow);

        using var service = CreateSyncService(new StubAuthService(Account), new StubDataClient());
        var ok = await service.ReconcileCustomListsAsync(
            Account,
            userListsSuccess: true,
            new Dictionary<long, bool> { [777] = true, [888] = true },
            new HashSet<long>(),
            CancellationToken.None,
            prebuiltSnapshot: null,
            unprotectedListMembers: new HashSet<(long, CustomListMediaKind, int)>
            {
                (777, CustomListMediaKind.Movie, 550)
            });

        Assert.True(ok);
        Assert.Contains(_personalRepo.ListLocalMembersWithTmdb(guardedListId), m => m.TmdbId == 550);
        Assert.DoesNotContain(_personalRepo.ListLocalMembersWithTmdb(controlListId), m => m.TmdbId == 551);
    }

    [Fact]
    public async Task Sync_UnprotectedMember_SecondCycleRetriesEnqueueAndDoesNotPrune()
    {
        // Review MUST-FIX 2: cycle 1 created+linked list 777 but the member
        // push and its protective enqueue both failed, persisting the member
        // as unprotected. Cycle 2 (this sync) must re-attempt the enqueue
        // and push instead of pruning the member as remotely absent; cycle 3
        // recovers fully once the push lands.
        _settingsRepo.Set("trakt_last_account_id", Account, FixedNow);
        var listId = _personalRepo.UpsertTraktCustomList("Guarded", 777, "guarded", FixedNow);
        _personalRepo.AddCloudMediaToCustomList(
            listId, CustomListMediaKind.Movie, 550, FixedNow, "Movie", 2020, recordPending: false);
        _settingsRepo.Set(
            "trakt_unprotected_list_members",
            """[{"TraktListId":777,"Kind":"Movie","TmdbId":550}]""",
            FixedNow);

        var memberRemote = false;
        var client = new StubDataClient
        {
            ListAddThrows = true,
            ResourceResponder = spec => spec.ResourceType switch
            {
                TraktResourceType.UserLists =>
                    """[{"name":"Guarded","ids":{"trakt":777,"slug":"guarded"}}]""",
                TraktResourceType.ListItems => memberRemote
                    ? """[{"type":"movie","movie":{"title":"Movie","year":2020,"ids":{"tmdb":550}}}]"""
                    : "[]",
                _ => "[]"
            }
        };
        using var service = CreateSyncService(new StubAuthService(Account), client);

        // Cycle 2: enqueue retried, push still fails -> pending ADD row now
        // carries the protection, member survives the absent-remote prune,
        // and the sync honestly reports failure.
        var second = await service.SyncAsync();

        Assert.False(second.Success);
        Assert.True(second.FailedResources >= 1);
        Assert.Contains(client.ListAddCalls, c => c.ListId == 777 && c.TmdbId == 550);
        Assert.Contains(_personalRepo.ListLocalMembersWithTmdb(listId), m => m.TmdbId == 550);
        Assert.Contains(_personalRepo.ListPendingActions(listId),
            a => a.ActionType == "ADD" && a.TmdbId == 550);
        Assert.Null(_settingsRepo.Get("trakt_unprotected_list_members"));

        // Cycle 3: push lands and the fetched items show the member; the
        // pending row drains and the sync succeeds with the member kept.
        client.ListAddThrows = false;
        memberRemote = true;
        var third = await service.SyncAsync();

        Assert.True(third.Success);
        Assert.Contains(_personalRepo.ListLocalMembersWithTmdb(listId), m => m.TmdbId == 550);
        Assert.Empty(_personalRepo.ListPendingActions(listId));
    }

    // ------------------------------------------- B-H1 completion (review)

    [Fact]
    public async Task Sync_PendingFavoriteWriteNotApplied_ReportsFailureAndKeepsQueue()
    {
        _settingsRepo.Set("trakt_last_account_id", Account, FixedNow);
        _settingsRepo.Set(
            "trakt_pending_favorite_actions",
            """[{"MediaKind":"MOVIE","TmdbId":550,"Action":"ADD","CreatedAt":"2026-12-31T12:00:00+00:00"}]""",
            FixedNow);
        var client = new StubDataClient
        {
            FavoriteWriteResult = new TraktSyncWriteResult(false, 0, "boom")
        };
        using var service = CreateSyncService(new StubAuthService(Account), client);

        var result = await service.SyncAsync();

        Assert.False(result.Success);
        Assert.True(result.FailedResources >= 1);
        Assert.Contains("550", _settingsRepo.Get("trakt_pending_favorite_actions") ?? string.Empty);
    }

    [Fact]
    public async Task Sync_QuarantinedPendingFavorite_ReportsFailureAndKeepsQueue()
    {
        _settingsRepo.Set("trakt_last_account_id", Account, FixedNow);
        // Unknown kind is quarantined (never defaulted to MOVIE); that must
        // be visible as a failed sync instead of silent success.
        _settingsRepo.Set(
            "trakt_pending_favorite_actions",
            """[{"MediaKind":"EPISODE","TmdbId":550,"Action":"ADD","CreatedAt":"2026-12-31T12:00:00+00:00"}]""",
            FixedNow);
        using var service = CreateSyncService(new StubAuthService(Account), new StubDataClient());

        var result = await service.SyncAsync();

        Assert.False(result.Success);
        Assert.True(result.FailedResources >= 1);
        Assert.Contains("EPISODE", _settingsRepo.Get("trakt_pending_favorite_actions") ?? string.Empty);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sync_PendingRatingNotApplied_ReportsFailureAndKeepsRow(bool writeThrows)
    {
        _settingsRepo.Set("trakt_last_account_id", Account, FixedNow);
        _personalRepo.EnqueueTraktPendingRating("MOVIE", 550, null, null, 8, FixedNow, FixedNow);
        var client = new StubDataClient
        {
            RatingWriteResult = new TraktSyncWriteResult(false, 0, "boom"),
            RatingWriteThrows = writeThrows
        };
        using var service = CreateSyncService(new StubAuthService(Account), client);

        var result = await service.SyncAsync();

        Assert.False(result.Success);
        Assert.True(result.FailedResources >= 1);
        Assert.Single(_personalRepo.ListTraktPendingRatings());
    }

    [Fact]
    public async Task Sync_CollectionBatchNotApplied_ReportsFailure()
    {
        _settingsRepo.Set("trakt_last_account_id", Account, FixedNow);
        var client = new StubDataClient
        {
            CollectionWriteResult = new TraktSyncWriteResult(false, 0, "boom")
        };
        var snapshotBuilder = new StubSnapshotBuilder(new TraktLocalCandidate(
            LocalId: 1,
            Kind: TraktMediaKind.Movie,
            Identity: new TraktIdentity(TraktMediaKind.Movie, TmdbId: 550),
            Availability: TraktAvailability.Available));
        using var service = CreateSyncService(
            new StubAuthService(Account), client, snapshotBuilder);

        var result = await service.SyncAsync();

        Assert.False(result.Success);
        Assert.True(result.FailedResources >= 1);
        Assert.Equal(1, client.CollectionBatchCalls);
    }

    // ------------------------------------------------------------- A-M1

    [Fact]
    public async Task CompleteAuth_AutoSyncRunsAfterGateRelease()
    {
        var auth = new StubAuthService(null);
        var client = new StubDataClient();
        using var service = CreateSyncService(auth, client);

        var state = await service.CompleteAuthAsync(
            new TraktDeviceCode("dev", "usr", "https://trakt.tv/activate", 600, 5, FixedNow));
        Assert.True(state.IsConnected);

        // The auto-sync spawned on connect must actually run (previously it
        // raced the still-held operation gate and was usually dropped).
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && service.GetSyncState().LastSyncSuccessAt is null)
        {
            await Task.Delay(25);
        }

        Assert.NotNull(service.GetSyncState().LastSyncSuccessAt);
        Assert.True(client.ResourceCalls > 0);
    }

    // ------------------------------------------------------------- A-S2

    [Fact]
    public async Task GetResource_Exactly250Unpaginated_ProbeConfirmsComplete()
    {
        var handler = new QueueHandler(250, 250);
        using var http = new HttpClient(handler);
        using var client = new TraktDataClient(http);

        var result = await client.GetResourceAsync(
            TraktResourceSpec.UserLists(), "client-id", "access-token");

        Assert.Equal(250, result.GetArrayLength());
        Assert.Equal(2, handler.RequestUris.Count);
        Assert.Contains("limit=250", handler.RequestUris[0]);
        Assert.Contains("limit=251", handler.RequestUris[1]);
    }

    [Fact]
    public async Task GetResource_Exactly250Unpaginated_ProbeFinds251_Throws()
    {
        var handler = new QueueHandler(250, 251);
        using var http = new HttpClient(handler);
        using var client = new TraktDataClient(http);

        var failure = await Assert.ThrowsAsync<TraktClientException>(() =>
            client.GetResourceAsync(TraktResourceSpec.UserLists(), "client-id", "access-token"));

        Assert.Equal(TraktFailureKind.InvalidResponse, failure.FailureKind);
        Assert.Equal(2, handler.RequestUris.Count);
        Assert.Contains("limit=251", handler.RequestUris[1]);
    }

    // ------------------------------------------------------------- fakes

    private TraktSyncService CreateSyncService(
        StubAuthService auth, StubDataClient client,
        ITraktLocalSnapshotBuilder? snapshotBuilder = null) =>
        new(auth, client, _cacheRepo, new TraktAuthConfig("client-audit", "https://localhost/cb"),
            _settingsRepo, new FakeTimeProvider(FixedNow), snapshotBuilder: snapshotBuilder,
            personalLibraryRepository: _personalRepo);

    private sealed class StubSnapshotBuilder(params TraktLocalCandidate[] candidates)
        : ITraktLocalSnapshotBuilder
    {
        public Task<TraktLocalSnapshot> BuildSnapshotAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new TraktLocalSnapshot(candidates, FixedNow));
    }

    private sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StubAuthService : ITraktAuthService
    {
        private TraktAuthState _state;

        public StubAuthService(string? accountId) =>
            _state = accountId is null
                ? TraktAuthState.NotConfigured
                : TraktAuthState.ConnectedState(accountId, FixedNow.AddHours(2));

        public TraktAuthState GetAuthState() => _state;

        public Task<TraktDeviceCode> BeginDeviceAuthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new TraktDeviceCode("dev", "usr", "https://trakt.tv/activate", 600, 5, FixedNow));

        public Task<TraktAuthState> CompleteDeviceAuthAsync(
            TraktDeviceCode deviceCode, CancellationToken cancellationToken = default)
        {
            _state = TraktAuthState.ConnectedState(Account, FixedNow.AddHours(2));
            return Task.FromResult(_state);
        }

        public Task<string> GetAccessTokenAsync(
            bool forceRefresh = false, string? rejectedAccessToken = null,
            CancellationToken cancellationToken = default) =>
            _state.IsConnected && !_state.RequiresReconnect
                ? Task.FromResult("token-1")
                : throw new TraktAuthException("Not connected");

        public Task RejectAccessTokenAsync(
            string rejectedAccessToken, CancellationToken cancellationToken = default)
        {
            _state = TraktAuthState.RequiresReconnection;
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            _state = TraktAuthState.NotConfigured;
            return Task.CompletedTask;
        }

        public Task<bool> RecordVerifiedAccountAsync(
            string accountId, string expectedAccessToken, CancellationToken cancellationToken = default)
        {
            if (!_state.IsConnected) return Task.FromResult(false);
            _state = TraktAuthState.ConnectedState(accountId, FixedNow.AddHours(2));
            return Task.FromResult(true);
        }
    }

    private sealed class StubDataClient : TraktListWriterDataClientStubBase
    {
        public TraktSyncWriteResult WatchlistWriteResult { get; set; } = new(true, 1);
        public TraktSyncWriteResult FavoriteWriteResult { get; set; } = new(true, 1);
        public TraktSyncWriteResult RatingWriteResult { get; set; } = new(true, 1);
        public bool RatingWriteThrows { get; set; }
        public TraktSyncWriteResult CollectionWriteResult { get; set; } = new(true, 1);
        public int CollectionBatchCalls { get; private set; }
        public bool ListAddThrows { get; set; }
        public List<(long? ListId, long TmdbId)> ListAddCalls { get; } = new();
        public Func<TraktResourceSpec, string>? ResourceResponder { get; set; }
        public int ResourceCalls { get; private set; }

        public override Task<JsonElement> GetAccountAsync(
            string clientId, string accessToken, CancellationToken cancellationToken = default) =>
            Task.FromResult(JsonDocument.Parse(
                "{\"user\":{\"ids\":{\"uuid\":\"" + Account + "\"}}}").RootElement.Clone());

        public override Task<JsonElement> GetResourceAsync(
            TraktResourceSpec resource, string clientId, string accessToken,
            CancellationToken cancellationToken = default)
        {
            ResourceCalls++;
            var body = ResourceResponder?.Invoke(resource) ?? "[]";
            return Task.FromResult(JsonDocument.Parse(body).RootElement.Clone());
        }

        public override Task<TraktSyncWriteResult> AddWatchlistAsync(
            long tmdbId, TraktMediaKind kind, string token,
            string? clientId = null, CancellationToken ct = default) =>
            Task.FromResult(WatchlistWriteResult);

        public override Task<TraktSyncWriteResult> AddFavoriteAsync(
            long tmdbId, TraktMediaKind kind, string token,
            string? clientId = null, CancellationToken ct = default) =>
            Task.FromResult(FavoriteWriteResult);

        public override Task<TraktSyncWriteResult> SetRatingAsync(
            string mediaKind, int tmdbId, int? seasonNumber, int? episodeNumber,
            int rating, DateTimeOffset ratedAt, string token,
            string? clientId = null, CancellationToken ct = default) =>
            RatingWriteThrows
                ? throw new InvalidOperationException("rating write failed")
                : Task.FromResult(RatingWriteResult);

        public override Task<TraktSyncWriteResult> AddCollectionBatchAsync(
            IReadOnlyList<long>? movieTmdbIds, IReadOnlyList<long>? showTmdbIds,
            string token, string? clientId = null, CancellationToken ct = default)
        {
            CollectionBatchCalls++;
            return Task.FromResult(CollectionWriteResult);
        }

        public override Task<JsonElement> AddMovieToListAsync(
            long? listId, long tmdbId, string clientId, string accessToken,
            CancellationToken cancellationToken = default)
        {
            ListAddCalls.Add((listId, tmdbId));
            if (ListAddThrows)
                throw new InvalidOperationException("list add failed");
            return Task.FromResult(JsonDocument.Parse("{}").RootElement.Clone());
        }
    }

    /// <summary>Returns unpaginated JSON arrays of the queued sizes.</summary>
    private sealed class QueueHandler(params int[] counts) : HttpMessageHandler
    {
        private readonly Queue<int> _counts = new(counts);

        public List<string> RequestUris { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUris.Add(request.RequestUri!.ToString());
            var count = _counts.Dequeue();
            var body = new StringBuilder("[");
            for (var i = 1; i <= count; i++)
            {
                if (i > 1) body.Append(',');
                body.Append("{\"name\":\"L" + i + "\",\"ids\":{\"trakt\":" + i + ",\"slug\":\"l" + i + "\"}}");
            }
            body.Append(']');
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body.ToString(), Encoding.UTF8, "application/json")
            });
        }
    }
}
