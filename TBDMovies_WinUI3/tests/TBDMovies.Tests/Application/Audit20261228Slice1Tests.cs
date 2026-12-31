using System;
using System.IO;
using Xunit;

namespace TBDMovies.Tests.Application;

/// <summary>
/// Slice 1 (TV details) guards for the 2026-12-28 audit Highs H1-H4 and the
/// clearly-safe Mediums. The UI project cannot be referenced from the test
/// project (WinUI), so — following the Audit20261227Slice1 pattern — these pin
/// the safety properties in the UI sources, with ordering assertions where the
/// bug was an ordering/guard bug.
/// </summary>
public sealed class Audit20261228Slice1Tests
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

    private static string Tv() => UiSource("Views", "TVShowDetailsPage.xaml.cs");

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

    // H1: a queued PlaybackEnded callback / UpNext countdown must not act on a
    // deactivated page or a different show.
    [Fact]
    public void H1_playback_ended_and_countdown_are_activation_guarded()
    {
        var tv = Tv();

        var deactivate = Slice(tv, "public void Deactivate()", "private void EnsurePlaybackTrackingSubscribed()");
        Assert.Contains("_isActive = false;", deactivate, StringComparison.Ordinal);
        Assert.Contains("_activationGeneration++;", deactivate, StringComparison.Ordinal);

        var activate = Slice(tv, "public void Activate()", "private void RefreshEpisodeProgress");
        Assert.Contains("_isActive = true;", activate, StringComparison.Ordinal);

        var ended = Slice(tv, "private void OnPlaybackEnded", "private void ShowUpNextStrip");
        AssertOrder(ended, "var capturedGeneration = _activationGeneration;", "DispatcherQueue?.TryEnqueue");
        Assert.Contains("_activationGeneration != capturedGeneration", ended, StringComparison.Ordinal);
        Assert.Contains("_show.Id != capturedShowId", ended, StringComparison.Ordinal);

        var countdown = Slice(tv, "private async Task RunUpNextAutoPlayCountdownAsync", "private void CancelUpNextCountdown");
        Assert.Contains("!_isActive || _activationGeneration != activationGeneration || _show.Id != showId",
            countdown, StringComparison.Ordinal);
        AssertOrder(countdown, "_activationGeneration != activationGeneration", "await PlayEpisodeAsync(targetEpisode);");
    }

    // H2: single-episode toggle decides from a fresh DB read, inserts
    // idempotently, and pushes only when something actually changed.
    [Fact]
    public void H2_episode_toggle_fresh_reads_and_pushes_only_on_change()
    {
        var tv = Tv();
        var handler = Slice(tv, "private async void EpisodeMarkWatched_Click", "private void UpdateShowEpisodeWatched");

        Assert.Contains("var targetWatched = !row.Watched;", handler, StringComparison.Ordinal);
        AssertOrder(handler, "AppServices.Tv.GetShowDetails(showId)", "RecordEpisodeWatchesIfUnwatched([episodeId])");
        Assert.Contains("if (freshEpisode.Watched == targetWatched)", handler, StringComparison.Ordinal);
        Assert.Contains("RemoveEpisodeWatch(episodeId) > 0", handler, StringComparison.Ordinal);
        Assert.DoesNotContain("RecordEpisodeWatch(episode", handler, StringComparison.Ordinal);
        AssertOrder(handler, "if (!changed)", "QueueTraktPush");
        // M12: shares the show/season busy guard; DB work off the UI thread.
        Assert.Contains("Interlocked.Exchange(ref _markWatchedBusy, 1)", handler, StringComparison.Ordinal);
        Assert.Contains("await Task.Run(() =>", handler, StringComparison.Ordinal);
    }

    // H3: partial show-unwatched pushes completed seasons only; season handler
    // pushes what actually changed even when the mutation throws.
    [Fact]
    public void H3_partial_unwatched_pushes_completed_seasons_only()
    {
        var tv = Tv();
        var show = Slice(tv, "private async void MarkShowWatchedItem_Click", "private static void PushShowWatchedToTrakt");

        Assert.Contains("completedSeasons.Add((seasonNumber,", show, StringComparison.Ordinal);
        AssertOrder(show, "if (mutationCompleted)", "PushShowWatchedToTrakt(showTmdbId, totalEpisodes, targetWatched);");
        Assert.Contains("PushSeasonWatchedToTrakt(showTmdbId, completedSeasonNumber, completedEpisodeNumbers, targetWatched: false);",
            show, StringComparison.Ordinal);

        var season = Slice(tv, "private async void MarkSeasonWatchedButton_Click", "private void GenreChip_Click");
        Assert.Contains("catch (Exception error)", season, StringComparison.Ordinal);
        AssertOrder(season, "mutationError = error;", "PushSeasonWatchedToTrakt(showTmdbId, seasonNumber, episodeNumbers, targetWatched);");
        // M3: unwatched removal covers every episode, not only locally watched.
        Assert.DoesNotContain("ep.Watched != targetWatched", season, StringComparison.Ordinal);
    }

    // H4: Missing is persisted only after a confirmed-reachable re-probe, and
    // an episode with a present alternate file is not marked missing.
    [Fact]
    public void H4_probe_confirms_missing_and_respects_alternate_files()
    {
        var tv = Tv();
        var probe = Slice(tv, "private void ProbeEpisodeStorageAvailability", "private void BeginSeasonEnrichment");

        Assert.Contains("SafeEpisodeFiles(ep.Id)", probe, StringComparison.Ordinal);
        Assert.Contains("parentListable", probe, StringComparison.Ordinal);
        Assert.Contains("stillReachable && !File.Exists(path)", probe, StringComparison.Ordinal);
        AssertOrder(probe, "stillReachable && !File.Exists(path)", "AppServices.MarkMediaFileMissingIfPathUnchanged(rf.Id, missingPath)");
        Assert.Contains("if (!anyPresent && !anyAmbiguous && confirmedMissingPaths.Count == candidatePaths.Length)",
            probe, StringComparison.Ordinal);
        // Rebuild preserves storage-unavailable/subtitle row state.
        var build = Slice(tv, "private IReadOnlyList<SeasonDisplayRecord> BuildSeasons(", "private static bool TryParseRuntimeMinutes");
        Assert.Contains("previousRows", build, StringComparison.Ordinal);
        Assert.Contains("row.Subtitles = previousRow.Subtitles;", build, StringComparison.Ordinal);
    }

    // M1/M2/M5/M6/M7: enrichment merge, ordered Trakt pushes, canonical genre,
    // fresh season tabs, batch-subtitle busy ownership.
    [Fact]
    public void Mediums_enrichment_merge_ordered_pushes_genre_tabs_batch()
    {
        var tv = Tv();

        var enriched = Slice(tv, "private void ApplyEnrichedShow", "private void AddToListFlyout_Opening");
        Assert.Contains("Watched = local.Watched,", enriched, StringComparison.Ordinal);
        Assert.Contains("CustomDisplayTitle = current.CustomDisplayTitle,", enriched, StringComparison.Ordinal);
        Assert.Contains("ReloadShowPersonalState();", enriched, StringComparison.Ordinal);

        Assert.Contains("private static void QueueTraktPush(Func<Task> push)", tv, StringComparison.Ordinal);
        Assert.Contains("_traktPushChain", tv, StringComparison.Ordinal);

        var genre = Slice(tv, "private void GenreChip_Click", "private void YearButton_Click");
        Assert.Contains("LocalizationService.Genre(candidate)", genre, StringComparison.Ordinal);
        Assert.Contains("GenreLocalization.Translate(genre,", genre, StringComparison.Ordinal);

        Assert.Contains("ReferenceEquals(s, t.Season)", tv, StringComparison.Ordinal);

        var batch = Slice(tv, "private async void DownloadSeasonSubtitlesButton_Click", "private void SelectSeason");
        Assert.Contains("var batchGeneration = ++_batchSubtitleGeneration;", batch, StringComparison.Ordinal);
        Assert.Contains("if (batchGeneration == _batchSubtitleGeneration)", batch, StringComparison.Ordinal);
        // Cancel must not clear the busy flag (only the batch finally may).
        var cancelBranch = Slice(batch, "if (_isBatchDownloadingSubtitles)", "if (!AppSettingsStore.IsSubDlConfigured())");
        Assert.DoesNotContain("_isBatchDownloadingSubtitles = false;", cancelBranch, StringComparison.Ordinal);
    }

    // M4/M9/M13: unaired episodes are excluded from mark-watched paths,
    // specials sort last for Play Next, relink targets registered files only.
    [Fact]
    public void Mediums_unaired_specials_and_relink_scope()
    {
        var tv = Tv();
        var models = UiSource("Models", "ShowModels.cs");

        Assert.Contains("public static bool IsUnaired(string? airDate", models, StringComparison.Ordinal);
        Assert.Contains("season.Number == 0 ? int.MaxValue : season.Number", models, StringComparison.Ordinal);
        Assert.Contains("AiredEpisodeCount", models, StringComparison.Ordinal);

        var show = Slice(tv, "private async void MarkShowWatchedItem_Click", "private static void PushShowWatchedToTrakt");
        Assert.Contains("!EpisodeAirDate.IsUnaired(episode.AirDate)", show, StringComparison.Ordinal);
        Assert.DoesNotContain("RecordShowWatch(showId)", show, StringComparison.Ordinal);

        var catchUp = Slice(tv, "private async Task MarkWatchedUpToHereAsync", "private void ShowStatusInfoBar");
        Assert.Contains("Interlocked.Exchange(ref _markWatchedBusy, 1)", catchUp, StringComparison.Ordinal);
        Assert.Contains("unairedIds", catchUp, StringComparison.Ordinal);

        Assert.Contains("pair.Episode.IsFileMissing", tv, StringComparison.Ordinal);
        Assert.Contains("!EpisodeAirDate.IsUnaired(pair.Episode.AirDate)", tv, StringComparison.Ordinal);
    }

    // Review must-fix: probe clears StorageUnavailable when storage returns
    // (no early return, available set, missing supersedes), relink is not
    // blocked by the badge, and queued Trakt pushes bind the click-time
    // account and drop on change.
    [Fact]
    public void Review_storage_badge_clears_and_trakt_push_binds_account()
    {
        var tv = Tv();
        var probe = Slice(tv, "private void ProbeEpisodeStorageAvailability", "private void BeginSeasonEnrichment");
        Assert.Contains("availableEpisodeIds.Add(ep.Id);", probe, StringComparison.Ordinal);
        Assert.Contains("ep.StorageUnavailable = false;", probe, StringComparison.Ordinal);
        Assert.DoesNotContain("ambiguousEpisodeIds.Count == 0 && !persistedAnyMissing) return;", probe, StringComparison.Ordinal);
        Assert.Contains("persistedAnyMissing |= AppServices.MarkMediaFileMissingIfPathUnchanged(rf.Id, missingPath);",
            probe, StringComparison.Ordinal);
        var activate = Slice(tv, "public void Activate()", "private void RefreshEpisodeProgress");
        Assert.Contains("ep.StorageUnavailable", activate, StringComparison.Ordinal);
        Assert.Contains("ProbeEpisodeStorageAvailability(_show);", activate, StringComparison.Ordinal);

        var models = UiSource("Models", "ShowModels.cs");
        Assert.Contains("public bool CanPlayOrRelink => CanOpenFile || _isFileMissing;", models, StringComparison.Ordinal);

        var queue = Slice(tv, "private static void QueueTraktPush(Func<Task> push)", "private static void PushShowWatchedToTrakt");
        Assert.Contains("boundState?.CurrentAccountId", queue, StringComparison.Ordinal);
        AssertOrder(queue, "var boundAccountId =", "lock (_traktPushLock)");
        AssertOrder(queue, "if (!TraktAccountStillBound(boundAccountId))", "await push()");
        Assert.Contains("private static bool TraktAccountStillBound(string? boundAccountId)", queue, StringComparison.Ordinal);
        Assert.Contains("if (state.AuthState.IsConnected)", queue, StringComparison.Ordinal);
    }
}
