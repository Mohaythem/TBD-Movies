using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Trakt;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Xunit;

namespace TBDMovies.Tests.Application;

/// <summary>
/// Regression tests for the 2026-12-24 diff-review must-fixes on
/// PushMovieWatchDateEditAsync: remove/add accounting validation and the
/// unconditional compensating pending-add after a confirmed remove.
/// </summary>
public sealed class Audit20261224ReviewBackendTests : IDisposable
{
    private const string AccountA = "acct-review-24";
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Previous = new(2026, 12, 20, 20, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Edited = new(2026, 12, 22, 20, 30, 0, TimeSpan.Zero);

    private readonly string _tempDir;
    private readonly PersonalLibraryRepository _personalRepo;
    private readonly TraktCacheRepository _cacheRepo;
    private readonly SettingsRepository _settingsRepo;

    public Audit20261224ReviewBackendTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"tbd_trakt_review24_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_tempDir, "library.db")
        }.ToString();
        new DatabaseMigrator(connectionString).Migrate();
        _personalRepo = new PersonalLibraryRepository(connectionString);
        _cacheRepo = new TraktCacheRepository(connectionString);
        _settingsRepo = new SettingsRepository(connectionString);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public async Task DateEdit_DeletedZero_AbortsAddWithoutQueueing()
    {
        var client = new HistoryClient
        {
            RemoveJson = """{"deleted":{"movies":0,"episodes":0},"not_found":{"movies":[],"episodes":[]}}"""
        };
        using var service = CreateSyncService(client);

        var ok = await service.PushMovieWatchDateEditAsync(550, Previous, Edited);

        Assert.False(ok);
        Assert.Equal(1, client.RemoveCalls);
        Assert.Equal(0, client.AddCalls); // adding would duplicate the play
        Assert.Empty(_personalRepo.ListTraktPendingWatched());
    }

    [Fact]
    public async Task DateEdit_AddAccountsZeroAfterRemove_QueuesCompensatingAddOnce()
    {
        var client = new HistoryClient
        {
            RemoveJson = """{"deleted":{"movies":1},"not_found":{"movies":[]}}""",
            AddJson = """{"added":{"movies":0},"existing":{"movies":0},"not_found":{"movies":[]}}"""
        };
        using var service = CreateSyncService(client);

        var ok = await service.PushMovieWatchDateEditAsync(550, Previous, Edited);

        Assert.False(ok);
        var pending = Assert.Single(_personalRepo.ListTraktPendingWatched());
        Assert.Equal(550, pending.TmdbId);
        Assert.True(pending.IsWatched);
        Assert.Equal(Edited, pending.WatchedAt);
    }

    [Fact]
    public async Task DateEdit_AddThrowsAfterRemove_QueuesCompensatingAddOnce()
    {
        var client = new HistoryClient
        {
            RemoveJson = """{"deleted":{"movies":1},"not_found":{"movies":[]}}""",
            AddException = new HttpRequestException("network down")
        };
        using var service = CreateSyncService(client);

        var ok = await service.PushMovieWatchDateEditAsync(550, Previous, Edited);

        Assert.False(ok);
        // Delegate catch + onError + outer finally must not triple-queue
        // (EnqueueTraktPendingWatched does not dedupe).
        Assert.Single(_personalRepo.ListTraktPendingWatched());
    }

    [Fact]
    public async Task DateEdit_CallerCancelsDuringAdd_QueuesCompensatingAddAndRethrows()
    {
        using var cts = new CancellationTokenSource();
        var client = new HistoryClient
        {
            RemoveJson = """{"deleted":{"movies":1},"not_found":{"movies":[]}}""",
            OnAdd = () =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            }
        };
        using var service = CreateSyncService(client);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.PushMovieWatchDateEditAsync(550, Previous, Edited, cts.Token));

        // ExecuteGatedPushAsync rethrows caller cancellation without onError;
        // the compensating add must already be queued.
        var pending = Assert.Single(_personalRepo.ListTraktPendingWatched());
        Assert.Equal(Edited, pending.WatchedAt);
    }

    [Fact]
    public async Task DateEdit_RemoveResponseUnaccounted_QueuesCompensatingAddWithoutDirectAdd()
    {
        var client = new HistoryClient { RemoveJson = "{}" };
        using var service = CreateSyncService(client);

        var ok = await service.PushMovieWatchDateEditAsync(550, Previous, Edited);

        Assert.False(ok);
        Assert.Equal(0, client.AddCalls);
        Assert.Single(_personalRepo.ListTraktPendingWatched());
    }

    [Fact]
    public async Task DateEdit_DeletedAndAdded_ReturnsTrueWithoutQueueing()
    {
        var client = new HistoryClient
        {
            RemoveJson = """{"deleted":{"movies":1},"not_found":{"movies":[]}}""",
            AddJson = """{"added":{"movies":1},"existing":{"movies":0},"not_found":{"movies":[]}}"""
        };
        using var service = CreateSyncService(client);

        var ok = await service.PushMovieWatchDateEditAsync(550, Previous, Edited);

        Assert.True(ok);
        Assert.Equal(1, client.RemoveCalls);
        Assert.Equal(1, client.AddCalls);
        Assert.Empty(_personalRepo.ListTraktPendingWatched());
    }

    private TraktSyncService CreateSyncService(HistoryClient client) =>
        new(new StubAuthService(), client, _cacheRepo,
            new TraktAuthConfig("client-review", "https://localhost/cb"),
            _settingsRepo, new FakeTimeProvider(FixedNow), null, _personalRepo);

    private sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StubAuthService : ITraktAuthService
    {
        private TraktAuthState _state = TraktAuthState.ConnectedState(AccountA, FixedNow.AddHours(2));
        public TraktAuthState GetAuthState() => _state;
        public Task<TraktDeviceCode> BeginDeviceAuthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new TraktDeviceCode("dev", "usr", "https://trakt.tv/activate", 600, 5, FixedNow));
        public Task<TraktAuthState> CompleteDeviceAuthAsync(TraktDeviceCode deviceCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(_state);
        public Task<string> GetAccessTokenAsync(bool forceRefresh = false, string? rejectedAccessToken = null, CancellationToken cancellationToken = default) =>
            Task.FromResult("token-1");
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
        public Task<bool> RecordVerifiedAccountAsync(string accountId, string expectedAccessToken, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private sealed class HistoryClient : TraktListWriterDataClientStubBase
    {
        public string RemoveJson { get; set; } = "{}";
        public string AddJson { get; set; } = "{}";
        public Exception? AddException { get; set; }
        public Func<JsonElement>? OnAdd { get; set; }
        public int RemoveCalls { get; private set; }
        public int AddCalls { get; private set; }

        public override Task<JsonElement> RemoveHistoryAsync(
            TraktSyncHistoryPayload payload, string clientId, string accessToken,
            CancellationToken cancellationToken = default)
        {
            RemoveCalls++;
            using var doc = JsonDocument.Parse(RemoveJson);
            return Task.FromResult(doc.RootElement.Clone());
        }

        public override Task<JsonElement> AddHistoryAsync(
            TraktSyncHistoryPayload payload, string clientId, string accessToken,
            CancellationToken cancellationToken = default)
        {
            AddCalls++;
            if (OnAdd is not null) return Task.FromResult(OnAdd());
            if (AddException is not null) throw AddException;
            using var doc = JsonDocument.Parse(AddJson);
            return Task.FromResult(doc.RootElement.Clone());
        }
    }
}
