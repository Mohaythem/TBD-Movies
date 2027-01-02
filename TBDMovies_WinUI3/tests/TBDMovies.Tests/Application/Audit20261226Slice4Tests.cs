using System;
using System.IO;
using Xunit;

namespace TBDMovies.Tests.Application;

/// <summary>
/// Slice 4 (UI) guards for the 2026-12-26 audit. The UI project cannot be referenced from
/// the test project (WinUI), so — following the existing UI source-invariant tests — these
/// pin the safety properties in the UI sources: the destructive mark-unwatched direction
/// confirms everywhere, picked-files discovery cannot leak unpicked error rows, queued
/// dialogs count as open, and poster loaders reset their requested flag after a failure.
/// </summary>
public sealed class Audit20261226Slice4Tests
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
    public void MarkUnwatched_source_pins_confirm_calls_on_known_destructive_surfaces()
    {
        Assert.Contains("MarkUnwatchedConfirm.ForBatchAsync", UiSource("Views", "LibraryPage.xaml.cs"), StringComparison.Ordinal);
        Assert.Contains("MarkUnwatchedConfirm.ForMovieAsync", UiSource("Services", "MediaCardContextMenu.cs"), StringComparison.Ordinal);
        Assert.Contains("MarkUnwatchedConfirm.ForShowAsync", UiSource("Services", "MediaCardContextMenu.cs"), StringComparison.Ordinal);

        var tvDetails = UiSource("Views", "TVShowDetailsPage.xaml.cs");
        Assert.Contains("MarkUnwatchedConfirm.ForShowAsync", tvDetails, StringComparison.Ordinal);
        Assert.Contains("MarkUnwatchedConfirm.ForSeasonAsync", tvDetails, StringComparison.Ordinal);

        // The confirm defaults to the safe button and states the deletion is not undoable
        // via its localized copy keys.
        var confirm = UiSource("Services", "MarkUnwatchedConfirm.cs");
        Assert.Contains("DefaultButton = ContentDialogButton.Close", confirm, StringComparison.Ordinal);
        Assert.Contains("MarkUnwatchedConfirmTitle", confirm, StringComparison.Ordinal);
    }

    [Fact]
    public void Library_batch_mark_watched_has_a_reentrancy_guard()
    {
        var library = UiSource("Views", "LibraryPage.xaml.cs");
        Assert.Contains("Interlocked.Exchange(ref _batchWatchedBusy, 1)", library, StringComparison.Ordinal);
        Assert.Contains("BatchWatchedPartialFormat", library, StringComparison.Ordinal);
    }

    [Fact]
    public void DiscoverPicked_only_returns_picked_paths()
    {
        var addMedia = UiSource("Views", "AddMediaPage.xaml.cs");
        var start = addMedia.IndexOf("DiscoverPicked(", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var body = addMedia.Substring(start);
        Assert.DoesNotContain("|| item.Classification == DiscoveryClassification.Error", body, StringComparison.Ordinal);
        Assert.Contains("wanted.Contains(item.Path)", body, StringComparison.Ordinal);
    }

    [Fact]
    public void ContentDialogCoordinator_counts_queued_dialogs_as_open()
    {
        var coordinator = UiSource("Services", "ContentDialogCoordinator.cs");
        Assert.Contains("_queuedCount", coordinator, StringComparison.Ordinal);
        Assert.Contains("maxQueueWait", coordinator, StringComparison.Ordinal);
    }

    [Fact]
    public void Poster_loaders_reset_requested_flag_after_failure()
    {
        var movie = UiSource("Models", "MovieModels.cs");
        Assert.Contains("_posterRetryAfterUtc = DateTime.UtcNow + TimeSpan.FromSeconds(30)", movie, StringComparison.Ordinal);
        Assert.Contains("ImageFailed", movie, StringComparison.Ordinal);

        var show = UiSource("Models", "ShowModels.cs");
        Assert.Contains("_posterRetryAfterUtc = DateTime.UtcNow + TimeSpan.FromSeconds(30)", show, StringComparison.Ordinal);
        Assert.Contains("_retryAfterUtc = DateTime.UtcNow + TimeSpan.FromSeconds(30)", show, StringComparison.Ordinal);
    }

    [Fact]
    public void QuickSearch_index_and_continue_watching_load_off_the_ui_thread()
    {
        var mainWindow = UiSource("MainWindow.xaml.cs");
        Assert.Contains("StartQuickSearchIndexBuild(currentKey)", mainWindow, StringComparison.Ordinal);
        Assert.Contains("Task.Run(LoadContinueWatchingPaletteItems)", mainWindow, StringComparison.Ordinal);
        Assert.Contains("await Task.Run(() => BuildDirectPlayTarget(row))", mainWindow, StringComparison.Ordinal);
        Assert.Contains("_quickSearchPosterCache", mainWindow, StringComparison.Ordinal);
    }

    [Fact]
    public void Slice4_localization_keys_exist_in_both_dictionaries()
    {
        var localization = UiSource("Services", "LocalizationService.cs");
        var keys = new[]
        {
            "MarkUnwatchedConfirmTitle",
            "MarkUnwatchedConfirmBatchFormat",
            "MarkUnwatchedConfirmMovieFormat",
            "MarkUnwatchedConfirmShowFormat",
            "MarkUnwatchedConfirmSeasonFormat",
            "BatchWatchedPartialFormat",
            "AddMediaBusyDrop",
            "LogCopyFailed",
            "LogOverwriteTitle",
            "LogOverwriteMessageFormat",
            "LogOverwriteAction",
            "StartupFailedTitle",
            "StartupFailedBody",
            "StartupWarningBody",
            "StartupFailedExit",
        };

        foreach (var key in keys)
        {
            var occurrences = 0;
            var index = 0;
            while ((index = localization.IndexOf($"[\"{key}\"]", index, StringComparison.Ordinal)) >= 0)
            {
                occurrences++;
                index += key.Length;
            }

            Assert.True(occurrences == 2, $"Key '{key}' should exist once in English and once in Arabic, found {occurrences}.");
        }
    }
}
