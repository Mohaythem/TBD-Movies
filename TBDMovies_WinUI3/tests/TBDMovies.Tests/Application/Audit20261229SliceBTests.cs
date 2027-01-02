using System;
using System.Collections.Generic;
using TBDMovies.Application.Dto;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Library.Personal;
using TBDMovies.Domain.Library.Shows;
using Xunit;

namespace TBDMovies.Tests.Application;

// Audit 2026-12-29 slice B: Application services (storage analysis, export,
// command palette, viewing activity, title interaction, cloud show identity).
public sealed class Audit20261229SliceBTests
{
    private static MediaFileStorageRow Row(
        int id, string path, bool present, int movieId = 1, long size = 1_000) =>
        new(id, path, path.ToUpperInvariant(), size, "1080p", null, null, present,
            movieId, "Movie", "TMDB", "42", null, null, null, null);

    [Fact]
    public void FindLibraryDuplicates_SamePhysicalPathUnderTwoIds_IsNotADuplicate()
    {
        // Same file via aliased paths (case difference here): recommending one copy
        // for recycling would delete the only copy.
        var rows = new[]
        {
            Row(1, @"D:\Movies\Film.mkv", present: true),
            Row(2, @"d:\movies\film.mkv", present: true),
        };

        Assert.Empty(StorageAnalysisService.FindLibraryDuplicates(rows));

        var summary = StorageAnalysisService.BuildStorageAnalysis(
            rows, Array.Empty<DuplicateGroup>());
        Assert.Equal(1_000, summary.TotalBytes);
        Assert.Equal(1, summary.TotalFileCount);
    }

    [Fact]
    public void FindLibraryDuplicates_ExtendedLengthPrefixAlias_IsNotADuplicate()
    {
        // \\?\D:\... and D:\... are the same file; same for the UNC form.
        var driveRows = new[]
        {
            Row(1, @"D:\Movies\Film.mkv", present: true),
            Row(2, @"\\?\D:\Movies\Film.mkv", present: true),
        };
        Assert.Empty(StorageAnalysisService.FindLibraryDuplicates(driveRows));
        var driveSummary = StorageAnalysisService.BuildStorageAnalysis(
            driveRows, Array.Empty<DuplicateGroup>());
        Assert.Equal(1_000, driveSummary.TotalBytes);
        Assert.Equal(1, driveSummary.TotalFileCount);

        var uncRows = new[]
        {
            Row(1, @"\\NAS\Movies\Film.mkv", present: true),
            Row(2, @"\\?\UNC\NAS\Movies\Film.mkv", present: true),
        };
        Assert.Empty(StorageAnalysisService.FindLibraryDuplicates(uncRows));
    }

    [Fact]
    public void FindLibraryDuplicates_PresentAliasWinsOverMissingAlias()
    {
        var rows = new[]
        {
            Row(1, @"D:\Movies\Film.mkv", present: false),
            Row(2, @"D:\Movies\Film.mkv", present: true),
            Row(3, @"E:\Movies\Film.mkv", present: true),
        };

        var groups = StorageAnalysisService.FindLibraryDuplicates(rows);

        var group = Assert.Single(groups);
        Assert.Equal(2, group.Files.Count);
        Assert.All(group.Files, f => Assert.True(f.IsPresent));
    }

    [Fact]
    public void FormatCsv_FormulaAfterLeadingWhitespace_IsNeutralized_AndNullGenresTolerated()
    {
        var rows = new[]
        {
            new LibraryExportFormatter.ExportRow(
                "Movie", "  =SUM(A1:A9)", null, null, 2020, "1",
                false, null, false, false, null!),
        };

        var csv = LibraryExportFormatter.FormatCsv(rows);

        Assert.Contains("'  =SUM(A1:A9)", csv);
    }

    [Theory]
    [InlineData(double.NaN, 3600.0)]
    [InlineData(double.PositiveInfinity, 3600.0)]
    [InlineData(600.0, double.NaN)]
    [InlineData(600.0, double.PositiveInfinity)]
    public void HasSavedProgress_NonFiniteValues_AreNotProgress(double resume, double duration)
    {
        var item = new CommandPaletteContinueItem(
            1, null, null, "Movie", 2020, null, null, null,
            @"D:\Movies\Film.mkv", resume, duration, DateTimeOffset.UtcNow);

        // Audit 2026-12-31 B-S2: non-finite resume OR non-finite duration is
        // corrupt progress and never counts (the old assertion contradicted
        // the test name for the NaN-duration case).
        Assert.False(CommandPaletteCommands.HasSavedProgress(item));
    }

    [Fact]
    public void FormatContinueSubtitle_SpecialsSeasonZero_ShowsEpisodeCode()
    {
        var item = new CommandPaletteContinueItem(
            null, 5, 9, "Show", 2020, 0, 3, "Special",
            @"D:\Shows\Special.mkv", 600, 3600, DateTimeOffset.UtcNow);

        var subtitle = CommandPaletteCommands.FormatContinueSubtitle(item, "Continue", null);

        Assert.Contains("S00E03", subtitle);
    }

    private sealed class StubViewingRepository : IViewingActivityRepository
    {
        public IReadOnlyList<ActiveViewingItem> ListActive(int limit) =>
            Array.Empty<ActiveViewingItem>();

        public ActiveViewingItem RecordSuccessfulPlay(string path, DateTimeOffset startedAt) =>
            throw new NotSupportedException();

        public IReadOnlyList<WatchHistoryEntry> ListRecentCompleted(int limit, int offset = 0) =>
            Array.Empty<WatchHistoryEntry>();
    }

    [Fact]
    public void ViewingActivity_NegativeLimitOrOffset_IsRejected()
    {
        var service = new ViewingActivityService(new StubViewingRepository());

        Assert.Throws<ArgumentOutOfRangeException>(() => service.ListActive(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => service.ListActive(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => service.ListRecentCompleted(-5));
        Assert.Throws<ArgumentOutOfRangeException>(() => service.ListRecentCompleted(8, -1));
    }

    [Fact]
    public void CloudShowIdentity_CloudYearZero_DoesNotAdopt()
    {
        var now = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
        var owner = new TvShow(
            7, new TvShowCatalogData(null, null, "Same Title", year: 2008), now, now, now);

        Assert.Equal(
            CloudShowIdentityPolicy.SortTitleMatch.Reject,
            CloudShowIdentityPolicy.Classify(owner, "1396", 0));
    }

    private sealed class FlakyClipboard : IClipboardService
    {
        public bool Fail { get; set; }

        public bool TrySetText(string text) => !Fail;
    }

    private sealed class ManualScheduler : IInteractionTimerScheduler
    {
        private readonly List<ScheduledItem> _items = [];

        public ITimerToken Schedule(TimeSpan delay, Action callback)
        {
            var item = new ScheduledItem(callback);
            _items.Add(item);
            return item;
        }

        public void TriggerAll()
        {
            var pending = _items.ToArray();
            _items.Clear();
            foreach (var item in pending)
            {
                if (!item.IsCanceled)
                {
                    item.Callback();
                }
            }
        }

        private sealed class ScheduledItem(Action callback) : ITimerToken
        {
            public Action Callback { get; } = callback;
            public bool IsCanceled { get; private set; }
            public void Cancel() => IsCanceled = true;
            public void Dispose() => Cancel();
        }
    }

    [Fact]
    public void TitleInteraction_SecondClickCopyFailure_DoesNotStickCopyBadge()
    {
        var clipboard = new FlakyClipboard();
        var scheduler = new ManualScheduler();
        var controller = new TitleInteractionController(clipboard, scheduler, ui => ui());
        controller.Initialize("Movie", null);

        controller.HandleSingleClick();
        scheduler.TriggerAll(); // copy succeeds, badge shows, dismiss scheduled
        Assert.True(controller.IsCopyBadgeVisible);

        clipboard.Fail = true;
        controller.HandleSingleClick();
        scheduler.TriggerAll(); // copy fails; badge dismiss must still fire

        Assert.False(controller.IsCopyBadgeVisible);
    }

    [Fact]
    public void TitleInteraction_Reinitialize_NotifiesBadgeReset()
    {
        var clipboard = new FlakyClipboard();
        var scheduler = new ManualScheduler();
        var controller = new TitleInteractionController(clipboard, scheduler, ui => ui());
        var badgeEvents = new List<bool>();
        controller.OnCopyBadgeVisibilityChanged = badgeEvents.Add;
        controller.Initialize("Movie A", null);

        controller.HandleSingleClick();
        scheduler.TriggerAll();
        Assert.True(controller.IsCopyBadgeVisible);

        controller.Initialize("Movie B", null);

        Assert.False(controller.IsCopyBadgeVisible);
        Assert.Equal(new[] { true, false }, badgeEvents);
    }
}
