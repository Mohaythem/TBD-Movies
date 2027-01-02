using System;
using System.IO;
using Xunit;

namespace TBDMovies.Tests.UI;

/// <summary>
/// Regression tests for the 2026-12-31 F2 UI fixes (28-S20, 28-S15,
/// 28-S16, D-M1, A-H1, A-M2, B-M6). The UI project cannot be referenced
/// from the test project (WinUI), so the fixes are pinned in the UI
/// sources following the Audit20261229SliceCTests convention.
/// </summary>
public sealed class Audit20261231UiTests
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

    private static string Slice(string source, string startMarker, string endMarker)
    {
        var start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Marker not found: {startMarker}");
        var end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(end > start, $"End marker not found after: {startMarker}");
        return source[start..end];
    }

    // ---------- 28-S20: TV watched toggles push only attempted mutations ----------

    [Fact]
    public void Season_unwatched_catch_pushes_nothing_when_initial_read_threw()
    {
        var page = UiSource("Views", "TVShowDetailsPage.xaml.cs");
        var season = Slice(page, "MarkSeasonWatchedButton_Click", "GenreChip_Click");

        // Attempted flag is set immediately before each mutation call.
        Assert.Contains("mutationAttempted = eligible.Length > 0;", season, StringComparison.Ordinal);
        var attemptedAt = season.IndexOf("mutationAttempted = true;", StringComparison.Ordinal);
        var removeAt = season.IndexOf("RemoveSeasonWatch(showId, seasonNumber)", StringComparison.Ordinal);
        Assert.True(attemptedAt >= 0 && removeAt > attemptedAt);

        // The catch re-read/push is gated on the attempted flag, and the
        // unwatched push is limited to episodes watched before the
        // mutation (never every currently-unwatched episode, which would
        // delete Trakt-only history after a failed read).
        Assert.Contains("if (!mutationAttempted)", season, StringComparison.Ordinal);
        Assert.Contains("watchedBeforeNumbers.Contains(ep.Number)", season, StringComparison.Ordinal);
        Assert.DoesNotContain("Where(ep => ep.Id > 0 && !ep.Watched)", season, StringComparison.Ordinal);
    }

    [Fact]
    public void Show_toggle_post_commit_throw_still_pushes_and_refreshes()
    {
        var page = UiSource("Views", "TVShowDetailsPage.xaml.cs");
        var show = Slice(page, "MarkShowWatchedItem_Click", "QueueTraktPush");

        // Attempted is recorded before the mutation calls, not only after
        // they return (mutationApplied alone lost post-commit pushes).
        var recordAt = show.IndexOf("RecordEpisodeWatchesIfUnwatched(eligibleIds)", StringComparison.Ordinal);
        var attemptedAt = show.IndexOf("mutationAttempted = true;", StringComparison.Ordinal);
        Assert.True(attemptedAt >= 0 && recordAt > attemptedAt);
        Assert.Contains("inFlightSeason = (seasonNumber,", show, StringComparison.Ordinal);
        Assert.Contains("if (mutationError is not null && mutationAttempted)", show, StringComparison.Ordinal);
        // Watched re-read confirm: no show-level push when eligible
        // episodes are still unwatched locally (pre-commit failure).
        Assert.Contains("eligibleEpisodeIds.All(watchedIds.Contains)", show, StringComparison.Ordinal);
    }

    [Fact]
    public void Show_and_season_errors_refresh_before_surfacing()
    {
        var page = UiSource("Views", "TVShowDetailsPage.xaml.cs");

        // Both handlers refresh stale rows before rethrowing mutationError.
        Assert.Equal(2, page.Split(
            "if (_show.Id == showId) RefreshEpisodeProgress();\n                throw mutationError;").Length - 1);
    }

    [Fact]
    public void Episode_and_catchup_toggles_apply_the_same_attempted_pattern()
    {
        var page = UiSource("Views", "TVShowDetailsPage.xaml.cs");

        var episode = Slice(page, "EpisodeMarkWatched_Click", "UpdateShowEpisodeWatched");
        Assert.Contains("catch (Exception error) when (mutationAttempted)", episode, StringComparison.Ordinal);
        Assert.Contains("nowWatched != targetWatched", episode, StringComparison.Ordinal);

        var catchUp = Slice(page, "MarkWatchedUpToHereCoreAsync", "ShowStatusInfoBar");
        Assert.Contains("preWatchedIds", catchUp, StringComparison.Ordinal);
        Assert.Contains("if (!mutationAttempted)", catchUp, StringComparison.Ordinal);
        Assert.Contains("!preWatchedIds.Contains(target.EpisodeId)", catchUp, StringComparison.Ordinal);
    }

    // ---------- 28-S15 / 28-S16: AddMedia ignore gating + Select-Ready ----------

    [Fact]
    public void Ignore_write_is_gated_on_registration_failures_and_cannot_skip_summary()
    {
        var page = UiSource("Views", "AddMediaPage.xaml.cs");
        var batch = Slice(page, "private async Task<int> ExecuteImportBatchAsync", "Mirrors AppSettingsStore");

        Assert.Contains("result.NotProcessedCount == 0", batch, StringComparison.Ordinal);
        Assert.Contains("result.RegistrationFailuresCount == 0", batch, StringComparison.Ordinal);
        // Bool checked and throw contained, so the summary still shows.
        Assert.Contains(
            "if (!AppSettingsStore.AddInboundIgnoredPathsIfUnderInbound(explicitlyDeselectedPaths))",
            batch, StringComparison.Ordinal);
        Assert.Contains("catch (Exception ignoreError)", batch, StringComparison.Ordinal);

        var ignoreAt = batch.IndexOf("AddInboundIgnoredPathsIfUnderInbound", StringComparison.Ordinal);
        var summaryAt = batch.IndexOf("ImportAddedFormat", StringComparison.Ordinal);
        Assert.True(ignoreAt >= 0 && summaryAt > ignoreAt);
    }

    [Fact]
    public void Select_ready_and_deselected_ignore_require_review_free_ready_rows()
    {
        var page = UiSource("Views", "AddMediaPage.xaml.cs");

        var selectReady = Slice(page, "SelectReadyButton_Click", "DeselectAllButton_Click");
        Assert.Contains("row.CanAdd && row.TvAnalysis?.RequiresReview != true", selectReady, StringComparison.Ordinal);
        Assert.DoesNotContain("row.IsTv ? row.CanAdd : row.IsReadyToAdd", page, StringComparison.Ordinal);

        var deselected = Slice(page, "explicitlyDeselectedPaths", "deselectedInboundCount");
        Assert.Contains("row.CanAdd && row.TvAnalysis?.RequiresReview != true", deselected, StringComparison.Ordinal);
        Assert.Contains("row.IsReadyToAdd", deselected, StringComparison.Ordinal);
    }

    // ---------- A-M2: AddMedia progress coalescing ----------

    [Fact]
    public void Add_media_progress_is_coalesced_not_enqueued_per_item()
    {
        var page = UiSource("Views", "AddMediaPage.xaml.cs");

        // No per-item dispatcher enqueue remains at the progress sites;
        // both scan sites and the import site go through the coalescers.
        Assert.DoesNotContain("progress: update => DispatcherQueue.TryEnqueue", page, StringComparison.Ordinal);
        Assert.Equal(2, page.Split("QueueScanProgress(scanVersion, cancellation, update)").Length - 1);
        Assert.Contains("progress: QueueAddProgress", page, StringComparison.Ordinal);
        Assert.Contains("private void QueueScanProgress(", page, StringComparison.Ordinal);
        Assert.Contains("private void QueueAddProgress(", page, StringComparison.Ordinal);
        // Latest-value + one-queued-callback state, so the final value lands.
        Assert.Contains("_pendingScanProgress", page, StringComparison.Ordinal);
        Assert.Contains("_pendingAddProgress", page, StringComparison.Ordinal);

        // Review 2026-12-31: TryEnqueue==false must not strand the final
        // tick — it drains inline on the UI thread, otherwise pending
        // and queued are cleared together.
        var scanQueue = Slice(page, "private void QueueScanProgress(", "private void DrainScanProgress(");
        Assert.Contains("DispatcherQueue.TryEnqueue(() => DrainScanProgress())", scanQueue, StringComparison.Ordinal);
        Assert.Contains("DispatcherQueue.HasThreadAccess", scanQueue, StringComparison.Ordinal);
        Assert.Contains("_pendingScanProgress = null;", scanQueue, StringComparison.Ordinal);
        var addQueue = Slice(page, "private void QueueAddProgress(", "private void DrainAddProgress(");
        Assert.Contains("DispatcherQueue.TryEnqueue(() => DrainAddProgress())", addQueue, StringComparison.Ordinal);
        Assert.Contains("DispatcherQueue.HasThreadAccess", addQueue, StringComparison.Ordinal);
        Assert.Contains("_pendingAddProgress = null;", addQueue, StringComparison.Ordinal);
        // Deactivate drops pending progress so it cannot repaint later.
        var deactivate = Slice(page, "public void Deactivate()", "protected override void OnNavigatedFrom");
        Assert.Contains("_pendingScanProgress = null;", deactivate, StringComparison.Ordinal);
        Assert.Contains("_pendingAddProgress = null;", deactivate, StringComparison.Ordinal);
    }

    // ---------- MUST-FIX 5: Add Media auto-scan ignored paths fail closed ----------

    [Fact]
    public void Inbound_auto_scan_reads_ignored_paths_fail_closed()
    {
        var page = UiSource("Views", "AddMediaPage.xaml.cs");
        var autoScan = Slice(page, "private async Task RunInboundAutoScanAsync", "private async Task AutoImportConfidentMatchesAsync");

        Assert.Contains(
            "ignoredPaths = AppSettingsStore.GetInboundIgnoredPathsOrThrow();",
            autoScan, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "ignoredPaths = AppSettingsStore.GetInboundIgnoredPaths();",
            autoScan, StringComparison.Ordinal);
    }

    [Fact]
    public void Add_inbound_ignored_paths_reads_fail_closed_and_refuses_overwrite()
    {
        var settings = UiSource("Services", "AppSettingsStore.cs");

        var add = Slice(settings, "public static bool AddInboundIgnoredPaths(", "public static bool AddInboundIgnoredPathsIfUnderInbound");
        var lockAt = add.IndexOf("lock (InboundIgnoredPathsGate)", StringComparison.Ordinal);
        var readAt = add.IndexOf("GetInboundIgnoredPathsOrThrow()", StringComparison.Ordinal);
        Assert.True(lockAt >= 0 && readAt > lockAt);
        Assert.DoesNotContain("new HashSet<string>(GetInboundIgnoredPaths(),", add, StringComparison.Ordinal);
        // Read failure returns false without writing (bool contract kept
        // for callers whose main operation already committed).
        Assert.Contains("catch (Exception ex)", add, StringComparison.Ordinal);
        Assert.Contains("return false;", add, StringComparison.Ordinal);

        var ifUnder = Slice(settings, "public static bool AddInboundIgnoredPathsIfUnderInbound", "public static bool ClearInboundIgnoredPaths");
        Assert.Contains("ReadOrThrow(InboundFolderKey)", ifUnder, StringComparison.Ordinal);
        Assert.DoesNotContain("var inboundRoot = InboundFolder;", ifUnder, StringComparison.Ordinal);
    }

    // ---------- D-M1: SubtitleDialog bounded local read + temp name ----------

    [Fact]
    public void Local_subtitle_pick_reads_bounded_and_uses_crash_swept_temp_name()
    {
        var dialog = UiSource("Views", "SubtitleDialog.cs");

        Assert.DoesNotContain("File.ReadAllBytes(canonicalSourcePath)", dialog, StringComparison.Ordinal);
        Assert.Contains("ReadLocalSubtitleBounded(canonicalSourcePath, maxSubtitleFileBytes)", dialog, StringComparison.Ordinal);
        Assert.Contains("throw new LocalSubtitleValidationException(\"SubtitleLocalFileTooLarge\")", dialog, StringComparison.Ordinal);
        // Same temp shape as SubtitleDownloadService: crash-swept by
        // CrashTempFileInspector and immune to long media filenames.
        Assert.Contains("\".tbdmovies-{Guid.NewGuid():N}.tmp\"", dialog, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "{Path.GetFileNameWithoutExtension(canonicalMediaPath)}.{Guid.NewGuid():N}.tmp",
            dialog, StringComparison.Ordinal);
    }

    // ---------- A-H1: context-menu repository work off the UI thread ----------

    [Fact]
    public void Context_menu_favorite_watchlist_exclude_run_off_ui_thread()
    {
        var menu = UiSource("Services", "MediaCardContextMenu.cs");

        // No synchronous tmdb-id resolution remains in the click handlers.
        Assert.DoesNotContain("var tmdbId = AppServices.GetMovieTmdbId", menu, StringComparison.Ordinal);
        Assert.DoesNotContain("var tmdbId = AppServices.GetShowTmdbId", menu, StringComparison.Ordinal);
        // Pending registration (a gated DB write) is backgrounded at all
        // four favorite/watchlist sites, still before the push.
        Assert.Equal(4, menu.Split("await Task.Run(() => RegisterPendingQuietly").Length - 1);

        foreach (var handler in new[]
        {
            "AddMovieFavoriteItem", "AddMovieWatchlistItem", "AddMovieExcludeItem",
            "AddShowFavoriteItem", "AddShowWatchlistItem",
        })
        {
            var start = menu.IndexOf($"private static void {handler}", StringComparison.Ordinal);
            Assert.True(start >= 0, $"Handler not found: {handler}");
            var body = menu[start..Math.Min(menu.Length, start + 4000)];
            Assert.Contains("await Task.Run(", body, StringComparison.Ordinal);
        }
    }

    // ---------- MUST-FIX 4: card actions serialized in click order ----------

    [Fact]
    public void Context_menu_card_actions_are_chained_in_click_order()
    {
        var menu = UiSource("Services", "MediaCardContextMenu.cs");

        // All five favorite/watchlist/exclude handlers (movie + show) go
        // through the action chain; the four Trakt-backed ones queue
        // their push on the push chain instead of awaiting it inline.
        Assert.Equal(5, menu.Split("QueueCardAction(owner, dispatcher, async () =>").Length - 1);
        Assert.Equal(4, menu.Split("QueueCardTraktPush(owner, dispatcher, boundAccountId,").Length - 1);
        Assert.Equal(5, menu.Split("PostCardFeedback(owner, dispatcher,").Length - 1);
        Assert.DoesNotContain("await trakt.PushMovieFavoriteAsync", menu, StringComparison.Ordinal);
        Assert.DoesNotContain("await trakt.PushMovieWatchlistAsync", menu, StringComparison.Ordinal);
        Assert.DoesNotContain("await trakt.PushShowFavoriteAsync", menu, StringComparison.Ordinal);
        Assert.DoesNotContain("await trakt.PushShowWatchlistAsync", menu, StringComparison.Ordinal);

        // Static locked ContinueWith/Unwrap chains, like the TV page.
        Assert.Contains("private static Task _cardActionChain = Task.CompletedTask;", menu, StringComparison.Ordinal);
        Assert.Contains("private static Task _cardTraktPushChain = Task.CompletedTask;", menu, StringComparison.Ordinal);
        var actionChain = Slice(menu, "private static void QueueCardAction(", "private static void QueueCardTraktPush(");
        Assert.Contains("lock (CardActionChainLock)", actionChain, StringComparison.Ordinal);
        Assert.Contains(".ContinueWith(", actionChain, StringComparison.Ordinal);
        Assert.Contains("TaskScheduler.Default", actionChain, StringComparison.Ordinal);
        Assert.Contains(".Unwrap()", actionChain, StringComparison.Ordinal);
        // Errors contained per click, never faulting the chain.
        Assert.Contains("catch (Exception error) { PostCardError(owner, dispatcher, error); }", actionChain, StringComparison.Ordinal);

        var pushChain = Slice(menu, "private static void QueueCardTraktPush(", "private static void PostCardFeedback(");
        Assert.Contains("lock (CardTraktPushChainLock)", pushChain, StringComparison.Ordinal);
        Assert.Contains(".ContinueWith(", pushChain, StringComparison.Ordinal);
        Assert.Contains("TaskScheduler.Default", pushChain, StringComparison.Ordinal);
        Assert.Contains(".Unwrap()", pushChain, StringComparison.Ordinal);
        Assert.Contains("catch (Exception error) { PostCardError(owner, dispatcher, error); }", pushChain, StringComparison.Ordinal);
        // Push stays bound to the account current at click time.
        Assert.Contains("TraktAccountStillBound(boundAccountId)", pushChain, StringComparison.Ordinal);

        // Registration still lands before its push is queued, in the
        // action chain, and only for the click-time account: the four
        // register sites precede their QueueCardTraktPush call.
        foreach (var register in new[]
        {
            "service.RegisterPendingMovieFavorite(id, willBeLiked)",
            "service.RegisterPendingMovieWatchlist(id, willBeWatchlisted)",
            "service.RegisterPendingShowFavorite(id, willBeFavorite)",
            "service.RegisterPendingShowWatchlist(id, willBeWatchLater)",
        })
        {
            var registerAt = menu.IndexOf(register, StringComparison.Ordinal);
            var pushAt = menu.IndexOf("QueueCardTraktPush(owner, dispatcher, boundAccountId,", registerAt, StringComparison.Ordinal);
            Assert.True(registerAt >= 0 && pushAt > registerAt, $"Push not queued after registration: {register}");
        }

        Assert.Equal(4, menu.Split("var boundAccountId = CaptureTraktAccountId();").Length - 1);
        // 4 handler pre-register checks + 1 push-chain check.
        Assert.Equal(5, menu.Split("TraktAccountStillBound(boundAccountId)").Length - 1);
    }

    // ---------- B-M6: Settings persist failures revert + surface ----------

    [Fact]
    public void Settings_persist_failures_revert_controls_and_surface_error()
    {
        var page = UiSource("Views", "SettingsPage.xaml.cs");

        // Player type: revert selector/panel to persisted + InfoBar.
        Assert.Contains("RevertPlayerSelectorToPersisted();", page, StringComparison.Ordinal);
        Assert.Contains("ShowPlaybackSettingsSaveFailure(ex);", page, StringComparison.Ordinal);
        Assert.Contains("DetectPlayersInfoBar.Severity = InfoBarSeverity.Error;", page, StringComparison.Ordinal);

        // Subtitle language: revert to persisted + error status.
        Assert.Contains("AppServices.Settings.CurrentPreferredSubtitleLanguage() switch", page, StringComparison.Ordinal);
        Assert.Contains("ShowSettingsStatus(\n                InfoBarSeverity.Error,", page, StringComparison.Ordinal);

        // Custom player: one persist path for both boxes, reverting both
        // to the persisted config under the syncing guard.
        Assert.Contains("private void PersistCustomPlayerConfig(TextBox editedBox)", page, StringComparison.Ordinal);
        Assert.Contains(
            "CustomPlayerPathBox.Text = AppServices.SettingsStore.Get(SettingsKeys.PlaybackPlayerCustomPath)",
            page, StringComparison.Ordinal);
        Assert.Contains(
            "CustomPlayerArgsBox.Text = AppServices.SettingsStore.Get(SettingsKeys.PlaybackPlayerCustomArgs)",
            page, StringComparison.Ordinal);
    }
}
