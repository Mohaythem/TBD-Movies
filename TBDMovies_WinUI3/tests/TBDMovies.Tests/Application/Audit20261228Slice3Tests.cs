using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Services;
using TBDMovies.Application.Trakt;
using TBDMovies.Domain.Library.Personal;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Xunit;

namespace TBDMovies.Tests.Application;

/// <summary>
/// Regression tests for the 2026-12-28 slice-3 fixes (Library /
/// CheckLibrary / AddMedia). The UI project cannot be referenced from the
/// test project (WinUI), so page-level properties are pinned in the UI
/// sources (following Audit20261227Slice4Tests), while the Trakt batch
/// pending-registration consumption and the honest RecordShowWatch count
/// are tested behaviorally.
/// </summary>
public sealed class Audit20261228Slice3Tests
{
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

    // ---------- Library H1/H2 + D-A2 (source pins) ----------

    [Fact]
    public void Library_batch_actions_share_guard_isolation_and_ordered_pushes()
    {
        var page = UiSource("Views", "LibraryPage.xaml.cs");

        // One busy guard for every batch action, not just watched.
        Assert.Contains("private bool TryClaimBatch()", page, StringComparison.Ordinal);
        Assert.Equal(5, CountOccurrences(page, "if (!TryClaimBatch())"));

        // Ordered chain + click-time pending registration, no fire-and-forget.
        Assert.Contains("private void EnqueueTraktPush(Func<Task> push)", page, StringComparison.Ordinal);
        Assert.Contains("service.RegisterPendingMovieFavorite", page, StringComparison.Ordinal);
        Assert.Contains("service.RegisterPendingShowFavorite", page, StringComparison.Ordinal);
        Assert.Contains("service.RegisterPendingMovieWatchlist", page, StringComparison.Ordinal);
        Assert.Contains("service.RegisterPendingShowWatchlist", page, StringComparison.Ordinal);
        Assert.Contains("service.RegisterPendingMovieWatched", page, StringComparison.Ordinal);
        Assert.Contains("service.RegisterPendingShowWatched", page, StringComparison.Ordinal);
        Assert.DoesNotContain("_ = Task.Run(async () =>\n            {\n                try\n                {\n                    await trakt.Push", page, StringComparison.Ordinal);

        // Honest applied-only watched push (D-A2): no-op items are neither
        // counted nor pushed.
        // 28-S17 (2026-12-30): the batch `now` is passed so local/Trakt agree.
        Assert.Contains("applied = AppServices.WatchHistory.RecordShowWatch(item.Id, now) > 0;", page, StringComparison.Ordinal);
        Assert.Contains("applied |= AppServices.WatchHistory.RemoveSeasonWatch(item.Id, season.Number) > 0;", page, StringComparison.Ordinal);
    }

    [Fact]
    public void Library_clear_selection_clears_hidden_cached_cards()
    {
        var page = UiSource("Views", "LibraryPage.xaml.cs");
        Assert.Contains("foreach (var card in _cachedMovieCards.Values)", page, StringComparison.Ordinal);
        Assert.Contains("foreach (var card in _cachedShowCards.Values)", page, StringComparison.Ordinal);
    }

    // ---------- CheckLibrary H1/H2 + D-A4/A7 (source pins) ----------

    [Fact]
    public void CheckLibrary_rebaseline_requires_attributable_revision_delta()
    {
        var page = UiSource("Views", "CheckLibraryPage.xaml.cs");
        Assert.Contains("PruneDeletedAndRebaselineAsync", page, StringComparison.Ordinal);
        Assert.Contains("_catalogRevisionAtDeleteClaim", page, StringComparison.Ordinal);
        Assert.Contains("revisionAfterPrune - revisionBeforePrune == expectedOwnDelta", page, StringComparison.Ordinal);
        Assert.DoesNotContain("RebaselineCleanupScanSnapshots", page, StringComparison.Ordinal);
    }

    [Fact]
    public void CheckLibrary_keep_revalidation_checks_size_and_other_group_keep()
    {
        var page = UiSource("Views", "CheckLibraryPage.xaml.cs");
        Assert.Contains("KeepFileMatchesScan", page, StringComparison.Ordinal);
        Assert.Contains("info.Length == keep.FileSizeBytes", page, StringComparison.Ordinal);
        Assert.Contains("recommended keep of another duplicate group", page, StringComparison.Ordinal);
        Assert.Contains("identity cannot be verified", page, StringComparison.Ordinal);
        // Indexed membership instead of extras x groups x files rescans.
        Assert.Contains("var membership = new Dictionary<string, (List<int> Groups, bool IsKeep)>", page, StringComparison.Ordinal);
    }

    // ---------- AddMedia H1/M1 (source pins) ----------

    [Fact]
    public void AddMedia_only_explicitly_deselected_rows_are_ignored_after_import()
    {
        var page = UiSource("Views", "AddMediaPage.xaml.cs");
        Assert.Contains("row.CanAdd && row.TvAnalysis?.RequiresReview != true", page, StringComparison.Ordinal);
        Assert.Contains("explicitlyDeselectedPaths", page, StringComparison.Ordinal);
        Assert.Contains("result.NotProcessedCount == 0", page, StringComparison.Ordinal);
        // The old pre-import write of every excluded path is gone.
        Assert.DoesNotContain("selections.Where(s => s.IsExcluded).Select(s => s.Item.Path)", page, StringComparison.Ordinal);
        // RequiresReview rows are neither auto-selected nor auto-imported.
        Assert.Contains("row.TvAnalysis?.RequiresReview != true", page, StringComparison.Ordinal);
    }

    // ---------- Trakt batch registration consumption (behavioral) ----------

    [Fact]
    public async Task Batch_favorites_push_preserves_newer_click_pending_row()
    {
        using var harness = new TraktRegistrationHarness();
        var service = harness.Service;

        // Batch add, then batch remove, both registered before either push
        // runs (the Library chain shape). The add push must not overwrite
        // or delete the remove pending rows.
        Assert.True(service.RegisterPendingMovieFavorite(550, isFavorite: true));
        Assert.True(service.RegisterPendingShowFavorite(551, isFavorite: true));
        Assert.True(service.RegisterPendingMovieFavorite(550, isFavorite: false));
        Assert.True(service.RegisterPendingShowFavorite(551, isFavorite: false));

        Assert.True(await service.PushBatchFavoritesAsync([550], [551], isFavorite: true));
        var pending = harness.SettingsRepo.Get("trakt_pending_favorite_actions");
        Assert.Contains("\"REMOVE\"", pending, StringComparison.Ordinal);
        Assert.DoesNotContain("\"ADD\"", pending, StringComparison.Ordinal);
        // Superseded batch ADD: nothing sent in either direction — a swapped
        // add/remove call would fail here (audit 2026-12-30 H2).
        Assert.Empty(harness.Data.AddFavoritesBatchCalls);
        Assert.Empty(harness.Data.RemoveFavoritesBatchCalls);

        Assert.True(await service.PushBatchFavoritesAsync([550], [551], isFavorite: false));
        Assert.Equal("[]", harness.SettingsRepo.Get("trakt_pending_favorite_actions"));
        Assert.Empty(harness.Data.AddFavoritesBatchCalls);
        var removeFavorites = Assert.Single(harness.Data.RemoveFavoritesBatchCalls);
        Assert.Equal([550L], removeFavorites.Movies);
        Assert.Equal([551L], removeFavorites.Shows);
    }

    [Fact]
    public async Task Batch_watchlist_push_preserves_newer_click_pending_row()
    {
        using var harness = new TraktRegistrationHarness();
        var service = harness.Service;
        var repo = harness.PersonalRepo;

        Assert.True(service.RegisterPendingMovieWatchlist(550, inWatchlist: true));
        Assert.True(service.RegisterPendingShowWatchlist(551, inWatchlist: true));
        Assert.True(service.RegisterPendingMovieWatchlist(550, inWatchlist: false));
        Assert.True(service.RegisterPendingShowWatchlist(551, inWatchlist: false));
        Assert.Equal(2, repo.ListTraktPendingWatchlist().Count);
        Assert.All(repo.ListTraktPendingWatchlist(), row => Assert.Equal("REMOVE", row.Action));

        Assert.True(await service.PushBatchWatchlistAsync([550], [551], isWatchlisted: true));
        Assert.Equal(2, repo.ListTraktPendingWatchlist().Count);
        Assert.All(repo.ListTraktPendingWatchlist(), row => Assert.Equal("REMOVE", row.Action));
        Assert.Empty(harness.Data.AddWatchlistBatchCalls);
        Assert.Empty(harness.Data.RemoveWatchlistBatchCalls);

        Assert.True(await service.PushBatchWatchlistAsync([550], [551], isWatchlisted: false));
        Assert.Empty(repo.ListTraktPendingWatchlist());
        Assert.Empty(harness.Data.AddWatchlistBatchCalls);
        var removeWatchlist = Assert.Single(harness.Data.RemoveWatchlistBatchCalls);
        Assert.Equal([550L], removeWatchlist.Movies);
        Assert.Equal([551L], removeWatchlist.Shows);
    }

    [Fact]
    public async Task Show_watched_registration_survives_until_its_push()
    {
        using var harness = new TraktRegistrationHarness();
        var service = harness.Service;
        var repo = harness.PersonalRepo;
        var now = TraktRegistrationHarness.FixedNow;

        // Mark watched then unwatched before either push runs: the watched
        // push deletes only its own pending row, and does not enqueue a
        // duplicate (which the drain would replay as a second play).
        Assert.True(service.RegisterPendingShowWatched(694, now, isWatched: true));
        Assert.True(service.RegisterPendingShowWatched(694, now, isWatched: false));
        Assert.Equal(2, repo.ListTraktPendingWatched().Count);

        Assert.True(await service.PushShowWatchedAsync(694, now, isWatched: true));
        var remaining = Assert.Single(repo.ListTraktPendingWatched());
        Assert.False(remaining.IsWatched);
        Assert.Equal("SHOW", remaining.MediaKind);
        // Superseded watched push sends no history in either direction.
        Assert.Empty(harness.Data.AddHistoryPayloads);
        Assert.Empty(harness.Data.RemoveHistoryPayloads);

        Assert.True(await service.PushShowWatchedAsync(694, now, isWatched: false));
        Assert.Empty(repo.ListTraktPendingWatched());
        Assert.Empty(harness.Data.AddHistoryPayloads);
        var removePayload = Assert.Single(harness.Data.RemoveHistoryPayloads);
        Assert.Equal(694, Assert.Single(removePayload.Shows!).Ids.Tmdb);
    }

    [Fact]
    public void RecordShowWatch_returns_inserted_count()
    {
        var repo = new FakeWatchHistoryRepository { ShowWatchInsertCount = 0 };
        var service = new WatchHistoryService(repo);
        Assert.Equal(0, service.RecordShowWatch(7));
        repo.ShowWatchInsertCount = 12;
        Assert.Equal(12, service.RecordShowWatch(7));
    }

    private static int CountOccurrences(string text, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }

    private sealed class FakeWatchHistoryRepository : IWatchHistoryRepository
    {
        public int ShowWatchInsertCount { get; set; }

        public WatchHistoryEntry AddEpisodeWatchEvent(int episodeId, DateTimeOffset watchedAt, DateTimeOffset createdAt) =>
            throw new NotImplementedException();
        public int AddShowWatchEvents(int showId, DateTimeOffset watchedAt, DateTimeOffset createdAt) =>
            ShowWatchInsertCount;
        public int DeleteEpisodeWatchEvents(int episodeId) => 0;
        public IReadOnlyList<WatchHistoryEntry> ListRecent(int limit = 50, int offset = 0) => [];
        public IReadOnlyList<WatchHistoryEntry> ListRecentlyWatchedMedia(int limit = 50, int offset = 0) => [];
        public IReadOnlySet<int> GetWatchedEpisodeIds(int showId) => new HashSet<int>();
        public int ClearWatchHistory() => 0;
    }

    private sealed class TraktRegistrationHarness : IDisposable
    {
        public static readonly DateTimeOffset FixedNow = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

        private readonly string _tempDir;
        public PersonalLibraryRepository PersonalRepo { get; }
        public SettingsRepository SettingsRepo { get; }
        public RecordingDataClient Data { get; } = new();
        public TraktSyncService Service { get; }

        public TraktRegistrationHarness()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"tbd_trakt_slice3_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(_tempDir, "library.db"),
            }.ToString();
            new DatabaseMigrator(connectionString).Migrate();
            PersonalRepo = new PersonalLibraryRepository(connectionString);
            SettingsRepo = new SettingsRepository(connectionString);
            Service = new TraktSyncService(
                new StubAuthService(),
                Data,
                new TraktCacheRepository(connectionString),
                new TraktAuthConfig("client-slice3", "https://localhost/cb"),
                SettingsRepo,
                new FakeTimeProvider(FixedNow),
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

        private sealed class StubAuthService : ITraktAuthService
        {
            private TraktAuthState _state = TraktAuthState.ConnectedState("acct-slice3", FixedNow.AddHours(2));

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

        // Records every call (audit 2026-12-30 H2, following the R1
        // CountingDataClient pattern) so a swapped batch add/remove
        // direction or a wrong payload fails instead of silently clearing
        // the pending rows.
        public sealed class RecordingDataClient : TraktDataClientStubBase
        {
            public List<TraktSyncHistoryPayload> AddHistoryPayloads { get; } = [];
            public List<TraktSyncHistoryPayload> RemoveHistoryPayloads { get; } = [];
            public List<(long[] Movies, long[] Shows)> AddFavoritesBatchCalls { get; } = [];
            public List<(long[] Movies, long[] Shows)> RemoveFavoritesBatchCalls { get; } = [];
            public List<(long[] Movies, long[] Shows)> AddWatchlistBatchCalls { get; } = [];
            public List<(long[] Movies, long[] Shows)> RemoveWatchlistBatchCalls { get; } = [];

            private static Task<JsonElement> EmptyJson()
            {
                using var doc = JsonDocument.Parse("{}");
                return Task.FromResult(doc.RootElement.Clone());
            }

            private static Task<TraktSyncWriteResult> OkBatch(
                List<(long[] Movies, long[] Shows)> calls,
                IReadOnlyList<long>? movieTmdbIds,
                IReadOnlyList<long>? showTmdbIds)
            {
                calls.Add((movieTmdbIds?.ToArray() ?? Array.Empty<long>(),
                    showTmdbIds?.ToArray() ?? Array.Empty<long>()));
                return Task.FromResult(new TraktSyncWriteResult(
                    true, (movieTmdbIds?.Count ?? 0) + (showTmdbIds?.Count ?? 0)));
            }

            public override Task<JsonElement> AddHistoryAsync(TraktSyncHistoryPayload payload, string clientId, string accessToken, CancellationToken cancellationToken = default)
            {
                AddHistoryPayloads.Add(payload);
                return EmptyJson();
            }

            public override Task<JsonElement> RemoveHistoryAsync(TraktSyncHistoryPayload payload, string clientId, string accessToken, CancellationToken cancellationToken = default)
            {
                RemoveHistoryPayloads.Add(payload);
                return EmptyJson();
            }

            public override Task<TraktSyncWriteResult> AddFavoritesBatchAsync(IReadOnlyList<long>? movieTmdbIds, IReadOnlyList<long>? showTmdbIds, string token, string? clientId = null, CancellationToken ct = default) =>
                OkBatch(AddFavoritesBatchCalls, movieTmdbIds, showTmdbIds);

            public override Task<TraktSyncWriteResult> RemoveFavoritesBatchAsync(IReadOnlyList<long>? movieTmdbIds, IReadOnlyList<long>? showTmdbIds, string token, string? clientId = null, CancellationToken ct = default) =>
                OkBatch(RemoveFavoritesBatchCalls, movieTmdbIds, showTmdbIds);

            public override Task<TraktSyncWriteResult> AddWatchlistBatchAsync(IReadOnlyList<long>? movieTmdbIds, IReadOnlyList<long>? showTmdbIds, string token, string? clientId = null, CancellationToken ct = default) =>
                OkBatch(AddWatchlistBatchCalls, movieTmdbIds, showTmdbIds);

            public override Task<TraktSyncWriteResult> RemoveWatchlistBatchAsync(IReadOnlyList<long>? movieTmdbIds, IReadOnlyList<long>? showTmdbIds, string token, string? clientId = null, CancellationToken ct = default) =>
                OkBatch(RemoveWatchlistBatchCalls, movieTmdbIds, showTmdbIds);
        }
    }
}
