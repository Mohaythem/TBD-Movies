using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Dto;
using TBDMovies.Application.Trakt;
using TBDMovies.Domain.Library.Personal;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Xunit;

namespace TBDMovies.Tests.Application;

/// <summary>
/// Slice 4 (UI pages) guards for the 2026-12-27 audit. The UI project cannot be referenced
/// from the test project (WinUI), so — following Audit20261226Slice4Tests — these pin the
/// safety properties in the UI sources, plus the one DTO contract that is referenceable.
/// </summary>
public sealed class Audit20261227Slice4Tests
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

    [Fact]
    public void CustomListItem_carries_watched_and_rating_state()
    {
        // B3-H1: null means "query did not populate", never silently unwatched/unrated.
        var unpopulated = new CustomListItem(CustomListMediaKind.Movie, 1, "Film", 2020, null, false);
        Assert.Null(unpopulated.Watched);
        Assert.Null(unpopulated.Rating);

        var populated = unpopulated with { Watched = true, Rating = 8.5, WatchedEpisodeCount = 3, EpisodeCount = 10 };
        Assert.True(populated.Watched);
        Assert.Equal(8.5, populated.Rating);
        Assert.Equal(3, populated.WatchedEpisodeCount);
        Assert.Equal(10, populated.EpisodeCount);
    }

    [Fact]
    public void MyLists_custom_items_are_enriched_with_watched_and_rating()
    {
        var page = UiSource("Views", "MyListsPage.xaml.cs");
        Assert.Contains("EnrichCustomListItems", page, StringComparison.Ordinal);
        Assert.Contains("ListMoviesIncludingCloud", page, StringComparison.Ordinal);
        Assert.Contains("ListShowsIncludingCloud", page, StringComparison.Ordinal);
        Assert.Contains("Watched: item.Watched ?? catalogMovie?.Watched ?? false", page, StringComparison.Ordinal);
        Assert.Contains("catalogShow.WatchedEpisodeCount", page, StringComparison.Ordinal);
    }

    [Fact]
    public void MyLists_read_failure_is_an_error_state_not_an_empty_list()
    {
        var page = UiSource("Views", "MyListsPage.xaml.cs");
        Assert.Contains("_listReadError", page, StringComparison.Ordinal);
        Assert.Contains("_customListsReadError", page, StringComparison.Ordinal);
        // A failed custom-lists read keeps the previous tabs instead of returning empty.
        Assert.Contains("return _customLists;", page, StringComparison.Ordinal);
        // Review #23: with no retained tabs (first load) the failure renders as
        // an error + Retry — header InfoBar on every tab, EmptyState precedence
        // when the selected list is empty — not as vanished tabs / "ListEmpty".
        Assert.Contains("CustomListsFirstLoadFailed", page, StringComparison.Ordinal);
        Assert.Contains("UpdateCustomListsErrorBar();", page, StringComparison.Ordinal);
        Assert.Contains("SetEmptyStateError(_customListsReadError!)", page, StringComparison.Ordinal);
        Assert.Contains("ListFeedbackInfoBar.ActionButton = _customListsRetryButton;", page, StringComparison.Ordinal);
    }

    [Fact]
    public void MyLists_dialogs_claim_before_showing()
    {
        var page = UiSource("Views", "MyListsPage.xaml.cs");
        Assert.Contains("RunListDialogAsync(\"delete\", ShowDeleteListDialogAsync)", page, StringComparison.Ordinal);
        Assert.Contains("RunListDialogAsync(\"add\", ShowAddMediaAsync)", page, StringComparison.Ordinal);
        Assert.Contains("ContentDialogCoordinator.ShowAsync(dialog, TimeSpan.FromSeconds(5))", page, StringComparison.Ordinal);
    }

    [Fact]
    public void Trakt_pushes_are_serialized_in_click_order_on_both_pages()
    {
        var lists = UiSource("Views", "MyListsPage.xaml.cs");
        var details = UiSource("Views", "MovieDetailsPage.xaml.cs");
        Assert.Contains("EnqueueTraktPush(null, () => trakt.PushCustomListItemAsync", lists, StringComparison.Ordinal);
        Assert.Contains("service.RegisterPendingMovieFavorite", details, StringComparison.Ordinal);
        Assert.Contains("service.RegisterPendingMovieRating", details, StringComparison.Ordinal);
        // No unordered fire-and-forget Trakt push remains on either page.
        Assert.DoesNotContain("await trakt.Push", lists, StringComparison.Ordinal);
        Assert.DoesNotContain("await trakt.Push", details, StringComparison.Ordinal);

        // Review M2: pending registration runs synchronously in click order,
        // before the push waits its turn in the chain. Every watchlist/favorite
        // site on MyLists (8) and every rating/favorite/watchlist/watched site
        // on MovieDetails (5) registers; custom-list items (repository already
        // registers pending at add/remove) and watch-date edits (pending queue
        // cannot represent a timestamped remove) pass null.
        foreach (var page in new[] { lists, details })
        {
            var enqueue = page.Substring(page.IndexOf("private void EnqueueTraktPush", StringComparison.Ordinal));
            Assert.True(
                enqueue.IndexOf("registerPending?.Invoke();", StringComparison.Ordinal)
                < enqueue.IndexOf("_traktPushChain = _traktPushChain.ContinueWith", StringComparison.Ordinal),
                "pending registration must run before the chain wait");
        }
        Assert.Equal(8, CountOccurrences(lists, "RegisterPending(trakt, service =>"));
        Assert.Equal(5, CountOccurrences(details, "RegisterPending(trakt, service =>"));
        Assert.Equal(6, CountOccurrences(lists, "EnqueueTraktPush(null,"));
        Assert.Equal(2, CountOccurrences(details, "EnqueueTraktPush(null,"));
    }

    [Fact]
    public void Settings_trakt_save_warns_before_disconnecting_and_clear_ignored_confirms()
    {
        var page = UiSource("Views", "SettingsPage.xaml.cs");
        Assert.Contains("ConfirmAsync(\"ConfirmDisconnectTraktTitle\", \"ConfirmDisconnectTraktBody\")", page, StringComparison.Ordinal);
        Assert.Contains("ClearInboundIgnoredButton_Click", page, StringComparison.Ordinal);
        // Clearing the ignored list must not trigger an immediate rescan/re-import.
        var clearStart = page.IndexOf("ClearInboundIgnoredButton_Click", StringComparison.Ordinal);
        var clearBody = page.Substring(clearStart, Math.Min(1600, page.Length - clearStart));
        Assert.Contains("ConfirmTextAsync", clearBody, StringComparison.Ordinal);
        Assert.DoesNotContain("AppServices.RefreshInboundWatcher();", clearBody, StringComparison.Ordinal);
    }

    [Fact]
    public void Home_orphan_and_unmatched_cards_do_not_navigate_with_id_zero()
    {
        var page = UiSource("Views", "HomePage.xaml.cs");
        Assert.DoesNotContain("new MovieRecord(0, card.Title", page, StringComparison.Ordinal);
        Assert.DoesNotContain("new TVShowRecord(0, card.ShowTitle", page, StringComparison.Ordinal);
        Assert.DoesNotContain("new TVShowRecord(0, card.Title", page, StringComparison.Ordinal);
    }

    [Fact]
    public void MovieDetails_mark_watched_has_double_submit_window()
    {
        var page = UiSource("Views", "MovieDetailsPage.xaml.cs");
        Assert.Contains("_lastMarkWatchedMovieId == _movie.Id", page, StringComparison.Ordinal);
        Assert.Contains("TimeSpan.FromSeconds(2)", page, StringComparison.Ordinal);
    }

    [Fact]
    public void MovieDetails_availability_never_persists_missing_on_ambiguous_failure()
    {
        var page = UiSource("Views", "MovieDetailsPage.xaml.cs");
        Assert.Contains("ambiguousPaths", page, StringComparison.Ordinal);
        Assert.Contains("EnumerateFileSystemEntries(parent)", page, StringComparison.Ordinal);
        // Every listed file is probed, not only the primary.
        Assert.Contains("foreach (var file in movie.Files)", page, StringComparison.Ordinal);
    }

    [Fact]
    public void MovieDetails_dialogs_claim_busy_before_showing()
    {
        var page = UiSource("Views", "MovieDetailsPage.xaml.cs");
        Assert.Contains("_subtitleDialogOpen", page, StringComparison.Ordinal);
        var fixStart = page.IndexOf("private async Task FixMovieMatchAsync", StringComparison.Ordinal);
        var fixBody = page.Substring(fixStart, Math.Min(900, page.Length - fixStart));
        Assert.True(
            fixBody.IndexOf("SetMatchingState(true)", StringComparison.Ordinal)
            < fixBody.IndexOf("MatchMediaDialog.ShowForMovieAsync", StringComparison.Ordinal),
            "matching busy state must be claimed before the dialog shows");
    }

    [Fact]
    public void MatchDialog_stale_candidate_and_empty_area_double_tap_are_guarded()
    {
        var dialog = UiSource("Views", "MatchMediaDialog.cs");
        Assert.Contains("_appliedLinkText", dialog, StringComparison.Ordinal);
        Assert.Contains("InvalidateStaleResults", dialog, StringComparison.Ordinal);
        Assert.Contains("OnCandidateListDoubleTapped", dialog, StringComparison.Ordinal);
        Assert.Contains("ReferenceEquals(item, _candidateList.SelectedItem)", dialog, StringComparison.Ordinal);
        Assert.Contains("ContentDialogCoordinator.ShowAsync(dialog, TimeSpan.FromSeconds(5))", dialog, StringComparison.Ordinal);
        // Focus is no longer stolen to the candidate list after a search.
        Assert.DoesNotContain("_candidateList.Focus(Microsoft.UI.Xaml.FocusState.Programmatic)", dialog, StringComparison.Ordinal);
    }

    [Fact]
    public void TonightsPick_source_pins_watched_episode_exclusion()
    {
        var dialog = UiSource("Views", "TonightsPickDialog.cs");
        Assert.Contains("!sel.Episode.Watched", dialog, StringComparison.Ordinal);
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

    // Review M2 (behavioral): click-time registration must survive the earlier
    // queued push. Add -> remove in click order leaves only the REMOVE pending
    // before any push runs; the earlier ADD push then neither overwrites nor
    // deletes that row, and the REMOVE push cleans up after itself. Same for
    // favorite, rating (replace-per-key) and watched (append).
    [Fact]
    public async Task Trakt_click_time_registration_survives_earlier_queued_push()
    {
        using var harness = new TraktRegistrationHarness();
        var service = harness.Service;
        var repo = harness.PersonalRepo;
        var now = TraktRegistrationHarness.FixedNow;

        // Watchlist: add then remove, both registered before either push runs.
        Assert.True(service.RegisterPendingMovieWatchlist(550, inWatchlist: true));
        Assert.True(service.RegisterPendingMovieWatchlist(550, inWatchlist: false));
        Assert.Equal("REMOVE", Assert.Single(repo.ListTraktPendingWatchlist()).Action);

        // The superseded ADD push must not touch the network at all — in
        // particular it must not land as a REMOVE (audit 2026-12-30 H2).
        Assert.True(await service.PushMovieWatchlistAsync(550, inWatchlist: true));
        Assert.Equal("REMOVE", Assert.Single(repo.ListTraktPendingWatchlist()).Action);
        Assert.Empty(harness.Data.AddWatchlistCalls);
        Assert.Empty(harness.Data.RemoveWatchlistCalls);

        Assert.True(await service.PushMovieWatchlistAsync(550, inWatchlist: false));
        Assert.Empty(repo.ListTraktPendingWatchlist());
        Assert.Empty(harness.Data.AddWatchlistCalls);
        Assert.Equal([(550L, TraktMediaKind.Movie)], harness.Data.RemoveWatchlistCalls);

        // Favorite: same shape through the settings-JSON queue.
        Assert.True(service.RegisterPendingMovieFavorite(603, isFavorite: true));
        Assert.True(service.RegisterPendingMovieFavorite(603, isFavorite: false));
        Assert.Contains("\"REMOVE\"", harness.SettingsRepo.Get("trakt_pending_favorite_actions"));

        Assert.True(await service.PushMovieFavoriteAsync(603, isFavorite: true));
        Assert.Contains("\"REMOVE\"", harness.SettingsRepo.Get("trakt_pending_favorite_actions"));
        Assert.Empty(harness.Data.AddFavoriteCalls);
        Assert.Empty(harness.Data.RemoveFavoriteCalls);

        Assert.True(await service.PushMovieFavoriteAsync(603, isFavorite: false));
        Assert.Equal("[]", harness.SettingsRepo.Get("trakt_pending_favorite_actions"));
        Assert.Empty(harness.Data.AddFavoriteCalls);
        Assert.Equal([(603L, TraktMediaKind.Movie)], harness.Data.RemoveFavoriteCalls);

        // Rating: rate 8 then 5; the 8 push must not delete the pending 5.
        Assert.True(service.RegisterPendingMovieRating(680, 8, now));
        Assert.True(service.RegisterPendingMovieRating(680, 5, now.AddMinutes(1)));
        Assert.Equal(5, Assert.Single(repo.ListTraktPendingRatings()).Rating);

        Assert.True(await service.PushMovieRatingAsync(680, 8, now));
        Assert.Equal(5, Assert.Single(repo.ListTraktPendingRatings()).Rating);
        // The stale 8 must never reach Trakt; only the newest rating lands.
        Assert.Empty(harness.Data.SetRatingCalls);
        Assert.Empty(harness.Data.RemoveRatingCalls);

        Assert.True(await service.PushMovieRatingAsync(680, 5, now.AddMinutes(1)));
        Assert.Empty(repo.ListTraktPendingRatings());
        Assert.Equal([("MOVIE", 680, 5)], harness.Data.SetRatingCalls);
        Assert.Empty(harness.Data.RemoveRatingCalls);

        // Watched: mark watched then unwatched; the watched push deletes only
        // its own row (and its confirmed watchlist REMOVE), the unwatched row
        // survives for its push.
        Assert.True(service.RegisterPendingMovieWatched(694, now, isWatched: true));
        Assert.True(service.RegisterPendingMovieWatched(694, now, isWatched: false));
        Assert.Equal(2, repo.ListTraktPendingWatched().Count);

        Assert.True(await service.PushMovieWatchedAsync(694, now, isWatched: true));
        Assert.False(Assert.Single(repo.ListTraktPendingWatched()).IsWatched);
        Assert.Empty(repo.ListTraktPendingWatchlist());
        // Superseded watched push: no history add, and no watchlist-removal
        // side effect either (the one recorded remove is the watchlist
        // section's own REMOVE for 550 above).
        Assert.Empty(harness.Data.AddHistoryPayloads);
        Assert.Empty(harness.Data.RemoveHistoryPayloads);
        Assert.Equal([(550L, TraktMediaKind.Movie)], harness.Data.RemoveWatchlistCalls);

        Assert.True(await service.PushMovieWatchedAsync(694, now, isWatched: false));
        Assert.Empty(repo.ListTraktPendingWatched());
        Assert.Empty(harness.Data.AddHistoryPayloads);
        var removePayload = Assert.Single(harness.Data.RemoveHistoryPayloads);
        Assert.Equal(694, Assert.Single(removePayload.Movies!).Ids.Tmdb);
    }

    private sealed class TraktRegistrationHarness : IDisposable
    {
        public static readonly DateTimeOffset FixedNow = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);

        private readonly string _tempDir;
        public PersonalLibraryRepository PersonalRepo { get; }
        public SettingsRepository SettingsRepo { get; }
        public RecordingDataClient Data { get; } = new();
        public TraktSyncService Service { get; }

        public TraktRegistrationHarness()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"tbd_trakt_m2_{Guid.NewGuid():N}");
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
                new TraktAuthConfig("client-m2", "https://localhost/cb"),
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
            private TraktAuthState _state = TraktAuthState.ConnectedState("acct-m2", FixedNow.AddHours(2));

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
        // CountingDataClient pattern) so a swapped add/remove direction or
        // a wrong payload fails the test instead of silently clearing the
        // pending row.
        public sealed class RecordingDataClient : TraktDataClientStubBase
        {
            public List<TraktSyncHistoryPayload> AddHistoryPayloads { get; } = [];
            public List<TraktSyncHistoryPayload> RemoveHistoryPayloads { get; } = [];
            public List<(long TmdbId, TraktMediaKind Kind)> AddWatchlistCalls { get; } = [];
            public List<(long TmdbId, TraktMediaKind Kind)> RemoveWatchlistCalls { get; } = [];
            public List<(long TmdbId, TraktMediaKind Kind)> AddFavoriteCalls { get; } = [];
            public List<(long TmdbId, TraktMediaKind Kind)> RemoveFavoriteCalls { get; } = [];
            public List<(string MediaKind, int TmdbId, int Rating)> SetRatingCalls { get; } = [];
            public List<(string MediaKind, int TmdbId)> RemoveRatingCalls { get; } = [];

            private static Task<TraktSyncWriteResult> Ok() => Task.FromResult(new TraktSyncWriteResult(true, 1));

            private static Task<JsonElement> EmptyJson()
            {
                using var doc = JsonDocument.Parse("{}");
                return Task.FromResult(doc.RootElement.Clone());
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

            public override Task<TraktSyncWriteResult> AddWatchlistAsync(long tmdbId, TraktMediaKind mediaKind, string accessToken, string? clientId = null, CancellationToken cancellationToken = default)
            {
                AddWatchlistCalls.Add((tmdbId, mediaKind));
                return Ok();
            }

            public override Task<TraktSyncWriteResult> RemoveWatchlistAsync(long tmdbId, TraktMediaKind mediaKind, string accessToken, string? clientId = null, CancellationToken cancellationToken = default)
            {
                RemoveWatchlistCalls.Add((tmdbId, mediaKind));
                return Ok();
            }

            public override Task<TraktSyncWriteResult> AddFavoriteAsync(long tmdbId, TraktMediaKind mediaKind, string accessToken, string? clientId = null, CancellationToken cancellationToken = default)
            {
                AddFavoriteCalls.Add((tmdbId, mediaKind));
                return Ok();
            }

            public override Task<TraktSyncWriteResult> RemoveFavoriteAsync(long tmdbId, TraktMediaKind mediaKind, string accessToken, string? clientId = null, CancellationToken cancellationToken = default)
            {
                RemoveFavoriteCalls.Add((tmdbId, mediaKind));
                return Ok();
            }

            public override Task<TraktSyncWriteResult> SetRatingAsync(string mediaKind, int tmdbId, int? seasonNumber, int? episodeNumber, int rating, DateTimeOffset ratedAt, string accessToken, string? clientId = null, CancellationToken cancellationToken = default)
            {
                SetRatingCalls.Add((mediaKind, tmdbId, rating));
                return Ok();
            }

            public override Task<TraktSyncWriteResult> RemoveRatingAsync(string mediaKind, int tmdbId, int? seasonNumber, int? episodeNumber, string accessToken, string? clientId = null, CancellationToken cancellationToken = default)
            {
                RemoveRatingCalls.Add((mediaKind, tmdbId));
                return Ok();
            }
        }
    }
}
