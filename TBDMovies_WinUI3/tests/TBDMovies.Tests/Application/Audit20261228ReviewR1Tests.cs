using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Trakt;
using TBDMovies.Domain.Library.Personal;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Xunit;

namespace TBDMovies.Tests.Application;

/// <summary>
/// Regression tests for the 2026-12-28 diff-review must-fix round 1:
/// unregistered Trakt pushes suppressed by someone else's registration,
/// drain replaying rows with a live registration, and the cloud pending
/// ADD dedupe ignoring a later REMOVE. UI-only properties (context-menu
/// registration, Library batch recovery, CheckLibrary re-baseline stamp)
/// are source-pinned following the Audit20261227Slice1 pattern.
/// </summary>
public sealed class Audit20261228ReviewR1Tests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

    // Line endings normalized to \n so multiline source pins behave the
    // same on CRLF and LF checkouts (audit 2026-12-30 M4).
    private static string UiSource(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "src", "TBDMovies.UI");
            if (Directory.Exists(candidate))
            {
                return File.ReadAllText(Path.Combine(candidate, Path.Combine(parts))).Replace("\r\n", "\n");
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate src/TBDMovies.UI from the test output directory.");
    }

    [Fact]
    public async Task UnregisteredShowUnwatched_NotSuppressedByBatchRegistration()
    {
        using var harness = new Harness();
        var service = harness.Service;
        var repo = harness.PersonalRepo;

        // Library batch registers show-watched; its push is still queued.
        Assert.True(service.RegisterPendingShowWatched(694, Now, isWatched: true));

        // TV-details/context-menu style push: never registers, and offline.
        harness.Auth.State = TraktAuthState.RequiresReconnection;
        Assert.False(await service.PushShowWatchedAsync(694, Now.AddMinutes(1), isWatched: false));

        // The unwatched click queued its own pending row instead of being
        // suppressed by the batch registration.
        var pending = repo.ListTraktPendingWatched();
        Assert.Equal(2, pending.Count);
        Assert.Contains(pending, row => !row.IsWatched && row.MediaKind == "SHOW");

        // The queued batch push is now superseded by the newer click: it
        // skips the network call and retires only its own watched row.
        harness.Auth.State = TraktAuthState.ConnectedState("acct-r1", Now.AddHours(2));
        Assert.True(await service.PushShowWatchedAsync(694, Now, isWatched: true));
        Assert.Equal(0, harness.Data.AddHistoryCount);
        var remaining = Assert.Single(repo.ListTraktPendingWatched());
        Assert.False(remaining.IsWatched);
    }

    [Fact]
    public async Task UnregisteredFavoriteRemove_NotSuppressedByBatchAdd_AndBatchSkips()
    {
        using var harness = new Harness();
        var service = harness.Service;

        // Library batch registers favorite ADD; push still queued.
        Assert.True(service.RegisterPendingMovieFavorite(550, isFavorite: true));

        // Unregistered REMOVE push (context menu before R1 / TV details).
        Assert.True(await service.PushMovieFavoriteAsync(550, isFavorite: false));
        Assert.Equal(1, harness.Data.RemoveFavoriteCount);

        // Batch ADD push must not land after the newer REMOVE.
        Assert.True(await service.PushBatchFavoritesAsync([550], [], isFavorite: true));
        Assert.Equal(0, harness.Data.AddFavoritesBatchCount);
        Assert.Equal("[]", harness.SettingsRepo.Get("trakt_pending_favorite_actions"));
    }

    [Fact]
    public async Task BatchWatchlistItemOvertakenByNewerClick_IsNotSent()
    {
        using var harness = new Harness();
        var service = harness.Service;
        var repo = harness.PersonalRepo;

        Assert.True(service.RegisterPendingShowWatchlist(551, inWatchlist: true));
        Assert.True(service.RegisterPendingShowWatchlist(551, inWatchlist: false));

        // The ADD batch is superseded by the newer REMOVE registration.
        Assert.True(await service.PushBatchWatchlistAsync([], [551], isWatchlisted: true));
        Assert.Equal(0, harness.Data.AddWatchlistBatchCount);
        var pending = Assert.Single(repo.ListTraktPendingWatchlist());
        Assert.Equal("REMOVE", pending.Action);

        Assert.True(await service.PushBatchWatchlistAsync([], [551], isWatchlisted: false));
        Assert.Equal(1, harness.Data.RemoveWatchlistBatchCount);
        Assert.Empty(repo.ListTraktPendingWatchlist());
    }

    [Fact]
    public async Task OlderPushArrivingAfterNewerExecuted_Skips()
    {
        using var harness = new Harness();
        var service = harness.Service;

        // REMOVE click registered first, ADD click second, but the ADD push
        // runs first (different surfaces/chains).
        Assert.True(service.RegisterPendingMovieFavorite(550, isFavorite: false));
        Assert.True(service.RegisterPendingMovieFavorite(550, isFavorite: true));
        Assert.True(await service.PushMovieFavoriteAsync(550, isFavorite: true));
        Assert.Equal(1, harness.Data.AddFavoriteCount);

        // The older REMOVE push must not resurrect the removal afterwards.
        Assert.True(await service.PushMovieFavoriteAsync(550, isFavorite: false));
        Assert.Equal(0, harness.Data.RemoveFavoriteCount);
    }

    [Fact]
    public async Task DrainSkipsWatchedAddWithLiveRegistration_PushLandsItOnce()
    {
        using var harness = new Harness();
        var service = harness.Service;
        var repo = harness.PersonalRepo;

        Assert.True(service.RegisterPendingShowWatched(694, Now, isWatched: true));
        Assert.Single(repo.ListTraktPendingWatched());

        // Sync drain runs while the push is queued behind the gate: it must
        // not replay the row (the push would land the same play again).
        await DrainPendingWatchedAsync(service);
        Assert.Equal(0, harness.Data.AddHistoryCount);
        Assert.Single(repo.ListTraktPendingWatched());

        Assert.True(await service.PushShowWatchedAsync(694, Now, isWatched: true));
        Assert.Equal(1, harness.Data.AddHistoryCount);
        Assert.Empty(repo.ListTraktPendingWatched());
    }

    [Fact]
    public async Task DrainStillReplaysUnwatchWithLiveRegistration()
    {
        using var harness = new Harness();
        var service = harness.Service;
        var repo = harness.PersonalRepo;

        // Removal is idempotent and must land before the watched pull, so
        // the drain does not skip unwatched rows.
        Assert.True(service.RegisterPendingShowWatched(694, Now, isWatched: false));
        await DrainPendingWatchedAsync(service);
        Assert.Equal(1, harness.Data.RemoveHistoryCount);
        Assert.Empty(repo.ListTraktPendingWatched());
    }

    [Fact]
    public void CloudAddRemoveReAdd_QueuesFreshAddAsLastAction()
    {
        using var harness = new Harness();
        var repo = harness.PersonalRepo;
        var listId = repo.UpsertTraktCustomList("Synced", 424242, "synced", Now);

        repo.AddCloudMediaToCustomList(listId, CustomListMediaKind.Movie, 550, Now, "Fight Club", 1999);
        repo.RemoveCloudMediaFromCustomList(listId, CustomListMediaKind.Movie, 550);
        // Re-add with the same caller timestamp: dedupe must not swallow it
        // just because an older ADD is still queued behind the REMOVE.
        repo.AddCloudMediaToCustomList(listId, CustomListMediaKind.Movie, 550, Now, "Fight Club", 1999);

        var pending = repo.ListPendingActions(listId)
            .Where(action => action.TmdbId == 550)
            .ToList();
        Assert.Equal(["ADD", "REMOVE", "ADD"], pending.Select(action => action.ActionType).ToArray());
        // Compaction replays the last action by (created_at, id): the fresh
        // ADD must win even though its caller timestamp predates the REMOVE.
        var last = pending.OrderBy(action => action.CreatedAt).ThenBy(action => action.Id).Last();
        Assert.Equal("ADD", last.ActionType);
        Assert.Single(repo.ListCustomListItems(listId));
    }

    [Fact]
    public void ContextMenuRegistersPendingBeforePush()
    {
        var menu = UiSource("Services", "MediaCardContextMenu.cs");
        Assert.Contains("service.RegisterPendingMovieWatched(id, watchedAt, willBeWatched)", menu, StringComparison.Ordinal);
        Assert.Contains("service.RegisterPendingShowWatched(id, watchedAt, willBeWatched)", menu, StringComparison.Ordinal);
        Assert.Contains("service.RegisterPendingMovieFavorite(id, willBeLiked)", menu, StringComparison.Ordinal);
        Assert.Contains("service.RegisterPendingShowFavorite(id, willBeFavorite)", menu, StringComparison.Ordinal);
        Assert.Contains("service.RegisterPendingMovieWatchlist(id, willBeWatchlisted)", menu, StringComparison.Ordinal);
        Assert.Contains("service.RegisterPendingShowWatchlist(id, willBeWatchLater)", menu, StringComparison.Ordinal);
        Assert.Contains("service.RegisterPendingMovieRating(id, rating, ratedAt)", menu, StringComparison.Ordinal);
        Assert.Contains("service.RegisterPendingShowRating(id, rating, ratedAt)", menu, StringComparison.Ordinal);
    }

    [Fact]
    public void LibraryBatchesRecoverThrowAfterMutationLanded()
    {
        var library = UiSource("Views", "LibraryPage.xaml.cs");
        // All four batch actions re-read state in the catch and collect a
        // fully-landed mutation instead of stranding it unpushed.
        Assert.Equal(4, CountOccurrences(library, "mutationAttempted && IsNowAtTarget()"));
    }

    [Fact]
    public void CheckLibraryRebaselineStampsWithAttributionSnapshot()
    {
        var page = UiSource("Views", "CheckLibraryPage.xaml.cs");
        var start = page.IndexOf("PruneDeletedAndRebaselineAsync", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var slice = page.Substring(start, Math.Min(4000, page.Length - start));
        Assert.Contains("var snapshotAfterPrune = AppServices.LibrarySnapshot;", slice, StringComparison.Ordinal);
        Assert.Contains("_cleanupScanSnapshot = snapshotAfterPrune;", slice, StringComparison.Ordinal);
        Assert.Contains("_deepScanSnapshot = snapshotAfterPrune;", slice, StringComparison.Ordinal);
        Assert.DoesNotContain("var current = AppServices.LibrarySnapshot;", slice, StringComparison.Ordinal);
    }

    private static async Task DrainPendingWatchedAsync(TraktSyncService service)
    {
        var method = typeof(TraktSyncService).GetMethod(
            "DrainPendingWatchedActionsAsync",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);
        var task = (Task)method!.Invoke(service, [CancellationToken.None])!;
        await task;
    }

    private static int CountOccurrences(string source, string marker)
    {
        var count = 0;
        var index = 0;
        while ((index = source.IndexOf(marker, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += marker.Length;
        }

        return count;
    }

    private sealed class Harness : IDisposable
    {
        private readonly string _tempDir;
        public PersonalLibraryRepository PersonalRepo { get; }
        public SettingsRepository SettingsRepo { get; }
        public StubAuthService Auth { get; } = new();
        public CountingDataClient Data { get; } = new();
        public TraktSyncService Service { get; }

        public Harness()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"tbd_trakt_r1_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(_tempDir, "library.db"),
            }.ToString();
            new DatabaseMigrator(connectionString).Migrate();
            PersonalRepo = new PersonalLibraryRepository(connectionString);
            SettingsRepo = new SettingsRepository(connectionString);
            Service = new TraktSyncService(
                Auth,
                Data,
                new TraktCacheRepository(connectionString),
                new TraktAuthConfig("client-r1", "https://localhost/cb"),
                SettingsRepo,
                new FakeTimeProvider(Now),
                snapshotBuilder: null,
                PersonalRepo);
        }

        public void Dispose()
        {
            Service.Dispose();
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }

        private sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => now;
        }
    }

    private sealed class StubAuthService : ITraktAuthService
    {
        public TraktAuthState State { get; set; } =
            TraktAuthState.ConnectedState("acct-r1", Now.AddHours(2));

        public TraktAuthState GetAuthState() => State;

        public Task<TraktDeviceCode> BeginDeviceAuthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new TraktDeviceCode("dev", "usr", "https://trakt.tv/activate", 600, 5, Now));

        public Task<TraktAuthState> CompleteDeviceAuthAsync(TraktDeviceCode deviceCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(State);

        public Task<string> GetAccessTokenAsync(bool forceRefresh = false, string? rejectedAccessToken = null, CancellationToken cancellationToken = default) =>
            Task.FromResult("token-1");

        public Task RejectAccessTokenAsync(string rejectedAccessToken, CancellationToken cancellationToken = default)
        {
            State = TraktAuthState.RequiresReconnection;
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            State = TraktAuthState.NotConfigured;
            return Task.CompletedTask;
        }

        public Task<bool> RecordVerifiedAccountAsync(string accountId, string expectedAccessToken, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private sealed class CountingDataClient : TraktDataClientStubBase
    {
        public int AddHistoryCount { get; private set; }
        public int RemoveHistoryCount { get; private set; }
        public int AddFavoriteCount { get; private set; }
        public int RemoveFavoriteCount { get; private set; }
        public int AddFavoritesBatchCount { get; private set; }
        public int AddWatchlistBatchCount { get; private set; }
        public int RemoveWatchlistBatchCount { get; private set; }

        private static Task<JsonElement> EmptyJson()
        {
            using var doc = JsonDocument.Parse("{}");
            return Task.FromResult(doc.RootElement.Clone());
        }

        public override Task<JsonElement> AddHistoryAsync(TraktSyncHistoryPayload payload, string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            AddHistoryCount++;
            return EmptyJson();
        }

        public override Task<JsonElement> RemoveHistoryAsync(TraktSyncHistoryPayload payload, string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            RemoveHistoryCount++;
            return EmptyJson();
        }

        public override Task<TraktSyncWriteResult> AddFavoriteAsync(long tmdbId, TraktMediaKind kind, string token, string? clientId = null, CancellationToken ct = default)
        {
            AddFavoriteCount++;
            return Task.FromResult(new TraktSyncWriteResult(true, 1));
        }

        public override Task<TraktSyncWriteResult> RemoveFavoriteAsync(long tmdbId, TraktMediaKind kind, string token, string? clientId = null, CancellationToken ct = default)
        {
            RemoveFavoriteCount++;
            return Task.FromResult(new TraktSyncWriteResult(true, 1));
        }

        public override Task<TraktSyncWriteResult> AddFavoritesBatchAsync(IReadOnlyList<long>? movieTmdbIds, IReadOnlyList<long>? showTmdbIds, string token, string? clientId = null, CancellationToken ct = default)
        {
            AddFavoritesBatchCount++;
            return Task.FromResult(new TraktSyncWriteResult(true, 1));
        }

        public override Task<TraktSyncWriteResult> AddWatchlistBatchAsync(IReadOnlyList<long>? movieTmdbIds, IReadOnlyList<long>? showTmdbIds, string token, string? clientId = null, CancellationToken ct = default)
        {
            AddWatchlistBatchCount++;
            return Task.FromResult(new TraktSyncWriteResult(true, 1));
        }

        public override Task<TraktSyncWriteResult> RemoveWatchlistBatchAsync(IReadOnlyList<long>? movieTmdbIds, IReadOnlyList<long>? showTmdbIds, string token, string? clientId = null, CancellationToken ct = default)
        {
            RemoveWatchlistBatchCount++;
            return Task.FromResult(new TraktSyncWriteResult(true, 1));
        }
    }
}
