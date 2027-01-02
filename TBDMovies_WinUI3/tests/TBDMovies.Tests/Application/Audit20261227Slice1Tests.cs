using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace TBDMovies.Tests.Application;

/// <summary>
/// Slice 1 (UI) guards for the 2026-12-27 audit should-fixes S1-S5 and S14.
/// The UI project cannot be referenced from the test project (WinUI), so —
/// following the Audit20261226Slice4 pattern — these pin the safety properties
/// in the UI sources, with ordering assertions where the bug was an ordering
/// bug (guard/push and resolve/mutate), and a call-site enumeration for S5 so
/// a new confirm-free watch-history delete surface cannot slip in unnoticed.
/// </summary>
public sealed class Audit20261227Slice1Tests
{
    private static string UiDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "src", "TBDMovies.UI");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate src/TBDMovies.UI from the test output directory.");
    }

    // Line endings normalized to \n so multiline source pins behave the
    // same on CRLF and LF checkouts (audit 2026-12-30 M4).
    private static string UiSource(params string[] parts) =>
        File.ReadAllText(Path.Combine(UiDirectory(), Path.Combine(parts))).Replace("\r\n", "\n");

    private static string Slice(string source, string startMarker, string endMarker)
    {
        var start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Marker not found: {startMarker}");
        var end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(end > start, $"End marker not found after {startMarker}: {endMarker}");
        return source.Substring(start, end - start);
    }

    private static void AssertOrder(string slice, string first, string second)
    {
        var firstIndex = slice.IndexOf(first, StringComparison.Ordinal);
        var secondIndex = slice.IndexOf(second, StringComparison.Ordinal);
        Assert.True(firstIndex >= 0, $"Not found: {first}");
        Assert.True(secondIndex >= 0, $"Not found: {second}");
        Assert.True(firstIndex < secondIndex, $"Expected '{first}' before '{second}'.");
    }

    // S1: stale QuickSearch index must not be served during/after a rebuild,
    // and a build started before invalidation must not land afterwards.
    [Fact]
    public void QuickSearch_clears_stale_index_and_invalidate_drops_inflight_build()
    {
        var mainWindow = UiSource("MainWindow.xaml.cs");

        var invalidate = Slice(mainWindow, "private void InvalidateQuickSearchCache()", "private async Task ShowDiscoverFeaturesDialogAsync()");
        Assert.Contains("_quickSearchBuildSerial++", invalidate, StringComparison.Ordinal);
        Assert.Contains("_quickSearchBuildKey = null", invalidate, StringComparison.Ordinal);
        Assert.Contains("_quickSearchEntries = Array.Empty", invalidate, StringComparison.Ordinal);

        var open = Slice(mainWindow, "private void OpenQuickSearch()", "private void StartQuickSearchIndexBuild");
        AssertOrder(open, "_quickSearchEntries = Array.Empty", "StartQuickSearchIndexBuild(currentKey)");
        AssertOrder(open, "_quickSearchPosterPaths = new()", "StartQuickSearchIndexBuild(currentKey)");
        // Review #5: the cleared index must not keep the old key, or a key
        // revert before the build lands serves the empty index forever.
        AssertOrder(open, "_quickSearchCacheKey = null", "StartQuickSearchIndexBuild(currentKey)");
    }

    // S2: async palette landings must not steal an explicit user selection.
    [Fact]
    public void QuickSearch_async_landings_preserve_explicit_selection()
    {
        var mainWindow = UiSource("MainWindow.xaml.cs");

        // Index-build landing repopulates with selection preservation.
        Assert.Contains("PopulateQuickSearchResults(QuickSearchBox.Text, preserveSelection: true)", mainWindow, StringComparison.Ordinal);
        Assert.Contains("private void PopulateQuickSearchResults(string? rawQuery, bool preserveSelection = false)", mainWindow, StringComparison.Ordinal);

        // Continue Watching landing prefers the explicit row over pre-selecting CW.
        var populate = Slice(mainWindow, "private void PopulateQuickSearchResults", "private QuickSearchRow[] BuildMatchingQuickActionRows");
        Assert.Contains("var explicitRow = QuickSearchResultsList.SelectedItem as QuickSearchRow", populate, StringComparison.Ordinal);
        Assert.Contains("FindQuickSearchRowIndex(rows, explicitRow)", populate, StringComparison.Ordinal);
        Assert.Contains("FindQuickSearchRowIndex(allRows, preservedRow)", populate, StringComparison.Ordinal);

        // Row identity covers media entries, Continue Watching items, and commands.
        var identity = Slice(mainWindow, "private static bool IsSameQuickSearchRow", "private QuickSearchRow[] BuildMatchingQuickActionRows");
        Assert.Contains("a.Entry.Kind == b.Entry.Kind && a.Entry.Id == b.Entry.Id", identity, StringComparison.Ordinal);
        Assert.Contains("a.ContinueItem.EpisodeId == b.ContinueItem.EpisodeId", identity, StringComparison.Ordinal);
        Assert.Contains("string.Equals(a.CommandId, b.CommandId, StringComparison.Ordinal)", identity, StringComparison.Ordinal);
    }

    // S3: TV show/season toggle must push to Trakt even after navigation; the
    // tmdb id is captured before the confirm, not resolved from the new page.
    [Fact]
    public void TvShow_toggle_captures_tmdb_before_confirm_and_pushes_after_mutation()
    {
        var tv = UiSource("Views", "TVShowDetailsPage.xaml.cs");

        var show = Slice(tv, "private async void MarkShowWatchedItem_Click", "private static void PushShowWatchedToTrakt");
        AssertOrder(show, "var showTmdbId = ResolveShowTmdbId();", "MarkUnwatchedConfirm.ForShowAsync");
        AssertOrder(show, "AppServices.WatchHistory.RemoveSeasonWatch(showId, seasonNumber);", "PushShowWatchedToTrakt(showTmdbId, totalEpisodes, targetWatched);");
        AssertOrder(show, "PushShowWatchedToTrakt(showTmdbId, totalEpisodes, targetWatched);", "RefreshEpisodeProgress();");
        // Exactly two navigation guards: pre-mutation and post-push (refresh/toast).
        Assert.Equal(2, CountOccurrences(show, "if (_show.Id != showId) return;"));
        // Partial loop failure still pushes what was applied.
        Assert.Contains("if (mutationApplied)", show, StringComparison.Ordinal);

        var season = Slice(tv, "private async void MarkSeasonWatchedButton_Click", "private void GenreChip_Click");
        AssertOrder(season, "var showTmdbId = ResolveShowTmdbId();", "MarkUnwatchedConfirm.ForSeasonAsync");
        AssertOrder(season, "AppServices.WatchHistory.RemoveSeasonWatch(showId, seasonNumber);", "PushSeasonWatchedToTrakt(showTmdbId, seasonNumber, episodeNumbers, targetWatched);");
        AssertOrder(season, "PushSeasonWatchedToTrakt(showTmdbId, seasonNumber, episodeNumbers, targetWatched);", "RefreshEpisodeProgress();");
        Assert.Equal(2, CountOccurrences(season, "if (_show.Id != showId) return;"));

        // Review #1: the re-read is from the DB inside the mutation Task.Run,
        // not page state (_show/_seasons are the pre-confirm snapshot).
        AssertOrder(show, "await Task.Run(() =>", "AppServices.Tv.GetShowDetails(showId)");
        AssertOrder(show, "AppServices.Tv.GetShowDetails(showId)",
            "AppServices.WatchHistory.RemoveSeasonWatch(showId, seasonNumber);");
        Assert.DoesNotContain("_show.Seasons.Select(season => season.Number)", show, StringComparison.Ordinal);
        AssertOrder(season, "await Task.Run(() =>", "AppServices.Tv.GetShowDetails(showId)");
        AssertOrder(season, "AppServices.Tv.GetShowDetails(showId)",
            "AppServices.WatchHistory.RemoveSeasonWatch(showId, seasonNumber);");
        Assert.DoesNotContain("_seasons.FirstOrDefault(s => s.Number == seasonNumber) ?? activeSeason",
            season, StringComparison.Ordinal);

        // Review #3: season + single-episode pushes queue while reconnect is
        // required, like the show version, instead of silently dropping.
        var seasonPush = Slice(tv, "private static void PushSeasonWatchedToTrakt", "private static bool AreSeasonEpisodesWatched");
        Assert.Contains("auth.RequiresReconnect", seasonPush, StringComparison.Ordinal);
        Assert.Equal(2, CountOccurrences(tv, "TraktCanPushOrQueue(trakt)"));
        Assert.DoesNotContain("trakt.GetSyncState().AuthState.IsConnected)", tv, StringComparison.Ordinal);

        // Review #20: the season-batch subtitle caller passes the known
        // season/episode instead of relying on filename inference.
        Assert.Contains("season: ep.SeasonNumber, episode: ep.EpisodeNumber", tv, StringComparison.Ordinal);
    }

    // S4: Library batch resolves tmdb ids before mutating, pushes/counts
    // partly-applied items, and keeps non-applied failures selected for retry.
    // (2026-12-28: re-selection moved into the shared FinishBatch, and the
    // collect/register step into a per-item CollectApplied local function
    // shared by the applied path and the throw-after-mutation recovery.)
    [Fact]
    public void Library_batch_resolves_tmdb_before_mutating_and_keeps_failures_selected()
    {
        var library = UiSource("Views", "LibraryPage.xaml.cs");
        var batch = Slice(library, "private async Task SetSelectedWatchedAsync", "private async Task SetSelectedExcludedAsync");

        // 28-S17 (2026-12-30): batch `now` passed to both local writes.
        AssertOrder(batch, "AppServices.GetShowTmdbId(item.Id)", "AppServices.WatchHistory.RecordShowWatch(item.Id, now)");
        AssertOrder(batch, "AppServices.GetMovieTmdbId(item.Id)", "AppServices.Personal.RecordWatch(item.Id, now);");
        Assert.Contains("var applied = false;", batch, StringComparison.Ordinal);
        Assert.Contains("failedKeys.Add((item.IsShow, item.Id));", batch, StringComparison.Ordinal);
        // Applied items collect their id for the Trakt push, and a throw
        // after the mutation fully landed is recovered by re-reading the
        // state instead of stranding the item unpushed (review R1).
        Assert.Contains("(item.IsShow ? showTmdbIds : movieTmdbIds).Add(tmdbId.Value);", batch, StringComparison.Ordinal);
        Assert.Contains("mutationAttempted && IsNowAtTarget()", batch, StringComparison.Ordinal);
        // Failed items are re-selected after the refresh rebuilds the cards
        // (shared FinishBatch continuation).
        var finish = Slice(library, "private void FinishBatch(", "private async Task SetSelectedFavoritesAsync");
        AssertOrder(finish, "Refresh();", "failedKeys.Contains((card.IsShow, card.Id))");
        Assert.Contains("card.IsSelected = true;", finish, StringComparison.Ordinal);
    }

    // S5: Watch Diary delete confirms (inline two-step; a nested ContentDialog
    // would deadlock behind the diary in the ContentDialogCoordinator), and the
    // full set of watch-history delete call sites in the UI is enumerated so a
    // new surface must be classified here (confirm, or a deliberate exemption
    // like the movie-details per-event remove and the single-episode toggle,
    // which are moha's open single-date exemption decision).
    [Fact]
    public void WatchDiary_delete_confirms_and_delete_call_sites_are_enumerated()
    {
        var diary = UiSource("Views", "WatchDiaryDialog.cs");
        Assert.Contains("OnDeleteEntryClicked(entry, deleteBtn)", diary, StringComparison.Ordinal);
        Assert.Contains("_armedDeleteEventId == entry.EventId", diary, StringComparison.Ordinal);
        Assert.Contains("LocalizationService.Text(\"Delete\")", diary, StringComparison.Ordinal);
        // DeleteEntry is only reachable from the armed second click.
        Assert.Equal(1, CountOccurrences(diary, "DeleteEntry(entry);"));

        var invocationMarkers = new[]
        {
            ".RemoveWatchEvent(",
            ".DeleteWatchEvent(",
            ".RemoveSeasonWatch(",
            // D-A6: the single-episode toggle is exactly an exemption
            // candidate; a new confirm-free surface using it must be
            // classified here too (TVShowDetailsPage already expected).
            ".RemoveEpisodeWatch(",
            ".ClearWatchHistory(",
        };
        var uiDir = UiDirectory();
        var actual = Directory.EnumerateFiles(uiDir, "*.cs", SearchOption.AllDirectories)
            .Where(path => invocationMarkers.Any(marker =>
                File.ReadAllText(path).Contains(marker, StringComparison.Ordinal)))
            .Select(path => Path.GetRelativePath(uiDir, path).Replace('\\', '/'))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

        var expected = new[]
        {
            "Services/AppServices.cs",          // facade, no UI surface
            "Services/MediaCardContextMenu.cs", // confirms via MarkUnwatchedConfirm
            "Views/LibraryPage.xaml.cs",        // confirms via MarkUnwatchedConfirm.ForBatchAsync
            "Views/MovieDetailsPage.xaml.cs",   // per-event remove: disclosed exemption candidate
            "Views/SettingsPage.xaml.cs",       // clear-history confirm (pre-existing)
            "Views/TVShowDetailsPage.xaml.cs",  // show/season confirm; single-episode toggle exemption candidate
            "Views/WatchDiaryDialog.cs",        // inline two-step confirm (S5)
        };
        Assert.Equal(expected, actual);
    }

    // S14: all four CheckLibrary cleanup deletes use scan identity, the orphan
    // stat-failure sentinel maps to unknown size, and duplicate extras are
    // revalidated against a surviving keep file at delete time.
    [Fact]
    public void CheckLibrary_cleanup_deletes_use_scan_identity_and_keep_revalidation()
    {
        var checkLibrary = UiSource("Views", "CheckLibraryPage.xaml.cs");

        Assert.Equal(4, CountOccurrences(checkLibrary, "SmartCleanupService.DeleteCandidatesSafelyAsync("));
        Assert.DoesNotContain("DeleteFilesSafelyAsync(", checkLibrary, StringComparison.Ordinal);

        // Orphan sentinel: SizeBytes=0 + no mtime means stat failed -> unknown.
        Assert.Contains(
            "subtitle.SizeBytes == 0 && subtitle.LastWriteTimeUtc is null ? null : subtitle.SizeBytes",
            checkLibrary, StringComparison.Ordinal);
        // Temps carry size+mtime; duplicates size-only, non-positive = unknown.
        Assert.Contains("new(temp.FilePath, temp.SizeBytes, temp.LastModifiedUtc.UtcDateTime)", checkLibrary, StringComparison.Ordinal);
        Assert.Contains("file.FileSizeBytes > 0 ? file.FileSizeBytes : null", checkLibrary, StringComparison.Ordinal);
        Assert.Contains("row.FileSizeBytes > 0 ? row.FileSizeBytes : null", checkLibrary, StringComparison.Ordinal);

        // Keep revalidation: definition + batch + single call sites. Since
        // 2026-12-28 the keep-survival check stats the file and compares its
        // length with the scan-recorded size (existence alone could keep a
        // replaced/truncated file), so pin that instead of File.Exists.
        Assert.True(CountOccurrences(checkLibrary, "KeepOnlyExtrasWithSurvivingKeep(") >= 3);
        Assert.Contains("file.IsRecommendedToKeep", checkLibrary, StringComparison.Ordinal);
        Assert.Contains("KeepFileMatchesScan", checkLibrary, StringComparison.Ordinal);
        Assert.Contains("info.Exists && info.Length == keep.FileSizeBytes", checkLibrary, StringComparison.Ordinal);
        Assert.Contains("Keep file no longer exists, duplicate not deleted", checkLibrary, StringComparison.Ordinal);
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
}
