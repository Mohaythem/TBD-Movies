using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TBDMovies.Application.Playback;
using TBDMovies.Application.Repositories;
using TBDMovies.Domain.Library.Personal;
using TBDMovies.Domain.Playback;
using TBDMovies.FileSystem.Playback;
using TBDMovies.FileSystem.Playback.Trackers;
using TBDMovies.FileSystem.Subtitles;
using Xunit;

namespace TBDMovies.Tests.Application;

/// <summary>
/// Regression tests for the 2026-12-27 slice-3 fixes (playback + subtitles):
/// A-M1 launcher-throw session leak, A-M2 resume clamp / instant-exit false
/// watched, A-M3 MPC INI-vs-registry port, A-M4 dangling subtitle flag,
/// A-M6/A-M7/A-M8 launch threading, scrobble-chain retention and exit/start
/// serialization, B4-H2 multi-subtitle archive matching, B4-M1 UTF-16/binary
/// encoding, B4-M2 empty/HTML payload rejection.
/// </summary>
public sealed class Audit20261227Slice3Tests
{
    // ---------- fakes ----------

    private sealed class FakeLauncher : IPlayerProcessLauncher
    {
        public bool ThrowOnLaunch { get; set; }
        public int LaunchCount { get; private set; }
        public double LastStartPosition { get; private set; }
        public Func<double, double?, Task>? OnEnded { get; private set; }
        public Func<double, double?, bool, Task>? OnTick { get; private set; }

        public Task<bool> LaunchAndTrackAsync(
            string mediaPath,
            double startPositionSeconds,
            double? totalDurationSeconds,
            MediaPlayerType playerType,
            string? customPlayerPath,
            string? customArgsTemplate,
            Func<double, double?, Task> onPlaybackEnded,
            CancellationToken cancellationToken = default,
            Func<double, double?, bool, Task>? onProgressTick = null,
            string? subtitleFilePath = null)
        {
            LaunchCount++;
            LastStartPosition = startPositionSeconds;
            OnEnded = onPlaybackEnded;
            OnTick = onProgressTick;
            if (ThrowOnLaunch)
            {
                throw new OverflowException("simulated launcher throw");
            }
            return Task.FromResult(true);
        }
    }

    private sealed class FakePersonal : IPersonalLibraryRepository
    {
        public PlaybackProgressRecord? SavedProgress { get; set; }
        public List<(int MediaFileId, double Position)> Saves { get; } = [];
        public List<int> Clears { get; } = [];
        public List<int> WatchEvents { get; } = [];
        public ManualResetEventSlim? BlockSave { get; set; }
        // D-A21: signalled when a save is entered, so tests wait on the
        // event instead of assuming 300ms is enough on loaded CI.
        public TaskCompletionSource SaveEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int GetProgressCount { get; private set; }

        public PlaybackProgressRecord? GetPlaybackProgress(int mediaFileId)
        {
            GetProgressCount++;
            return SavedProgress;
        }

        public void SavePlaybackProgress(int mediaFileId, double positionSeconds, double? totalDurationSeconds, DateTimeOffset now)
        {
            SaveEntered.TrySetResult();
            BlockSave?.Wait(TimeSpan.FromSeconds(10));
            Saves.Add((mediaFileId, positionSeconds));
            SavedProgress = new PlaybackProgressRecord(mediaFileId, positionSeconds, totalDurationSeconds, now);
        }

        public void ClearPlaybackProgress(int mediaFileId)
        {
            Clears.Add(mediaFileId);
            SavedProgress = null;
        }

        private static PersonalMovieState State(int id) =>
            new(id, PersonalPreference.NoOpinion, null, 0, null, null, null);
        public PersonalMovieState GetState(int movieId) => State(movieId);
        public PersonalMovieState SetPreference(int movieId, PersonalPreference preference, DateTimeOffset now) => State(movieId);
        public PersonalMovieState ClearPreference(int movieId, DateTimeOffset now) => State(movieId);
        public PersonalMovieState AddToWatchlist(int movieId, DateTimeOffset now) => State(movieId);
        public PersonalMovieState RemoveFromWatchlist(int movieId, DateTimeOffset now) => State(movieId);
        public WatchEvent AddWatchEvent(int movieId, DateTimeOffset watchedAt, DateTimeOffset createdAt)
        {
            WatchEvents.Add(movieId);
            return null!;
        }
        public WatchEvent DeleteWatchEvent(int eventId) => throw new NotImplementedException();
        public IReadOnlyList<WatchEvent> GetWatchEvents(int movieId) => Array.Empty<WatchEvent>();
        public IReadOnlyList<PersonalMovieSummary> ListMovies(PersonalLibrarySection section, int limit = 100, int offset = 0) =>
            Array.Empty<PersonalMovieSummary>();
        public IReadOnlyList<CustomListRecord> ListCustomLists() => Array.Empty<CustomListRecord>();
        public int CreateCustomList(string name, DateTimeOffset now) => 1;
        public void RenameCustomList(int listId, string name, DateTimeOffset now) { }
        public void DeleteCustomList(int listId) { }
        public void DeleteCustomListCascade(int listId) { }
        public void AddMovieToCustomList(int listId, int movieId, DateTimeOffset now) { }
        public void RemoveMovieFromCustomList(int listId, int movieId) { }
        public IReadOnlySet<int> GetCustomListIdsForMovie(int movieId) => new HashSet<int>();
        public void AddShowToCustomList(int listId, int showId, DateTimeOffset now) { }
        public void RemoveShowFromCustomList(int listId, int showId) { }
        public IReadOnlySet<int> GetCustomListIdsForShow(int showId) => new HashSet<int>();
        public IReadOnlyList<CustomListMember> ListCustomListItems(int listId, int limit = int.MaxValue, int offset = 0) =>
            Array.Empty<CustomListMember>();
    }

    private static PlaybackMediaTarget MovieTarget(double? duration = 600) =>
        new(7, @"C:\Movies\film.mkv", duration, IsMovie: true, MovieId: 3, MovieTmdbId: 550, MovieTitle: "Film");

    // ---------- A-M1 ----------

    [Fact]
    public async Task StartPlayback_LauncherThrows_ClearsSessionAndReturnsFalse()
    {
        var launcher = new FakeLauncher { ThrowOnLaunch = true };
        var service = new PlaybackTrackingService(launcher);

        Assert.False(await service.StartPlaybackAsync(MovieTarget()));
        Assert.False(service.IsTrackingActive);

        launcher.ThrowOnLaunch = false;
        Assert.True(await service.StartPlaybackAsync(MovieTarget()));
        Assert.True(service.IsTrackingActive);
    }

    // ---------- A-M2 ----------

    [Theory]
    [InlineData(double.NaN, 600.0, 0.0)]
    [InlineData(double.PositiveInfinity, 600.0, 0.0)]
    [InlineData(-50.0, 600.0, 0.0)]
    // Review 2026-12-27 #15: >= 80% but before EOF resumes there (finish the
    // last stretch; instant-exit guard blocks false watched). Restarting
    // those from 0 needs moha's explicit OK. Only at/past EOF restarts.
    [InlineData(550.0, 600.0, 550.0)]
    [InlineData(600.0, 600.0, 0.0)] // at EOF
    [InlineData(700.0, 600.0, 0.0)] // past EOF
    [InlineData(300.0, 600.0, 300.0)]
    [InlineData(300.0, null, 300.0)]
    public void ClampStartPosition_ClampsOnlyAtOrPastDuration(double start, double? duration, double expected)
    {
        Assert.Equal(expected, PlaybackTrackingService.ClampStartPosition(start, duration));
    }

    [Fact]
    public void ClampStartPosition_HugeFinite_IsCapped()
    {
        Assert.Equal(7 * 24 * 3600, PlaybackTrackingService.ClampStartPosition(1e20, null));
        Assert.Equal(7 * 24 * 3600, PlayerProcessLauncher.ClampStartPositionSeconds(1e20, null));
        Assert.Equal(0, PlayerProcessLauncher.ClampStartPositionSeconds(700, 600));
        Assert.Equal("168:00:00", PlayerProcessLauncher.FormatHms(1e20));
    }

    [Fact]
    public async Task InstantExitAtResume_DoesNotMarkWatchedOrClearProgress()
    {
        var now = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
        var personal = new FakePersonal
        {
            SavedProgress = new PlaybackProgressRecord(7, 550, 1000, now)
        };
        var launcher = new FakeLauncher();
        var service = new PlaybackTrackingService(
            launcher, personalLibraryRepository: personal, clock: () => now);

        // Target duration unknown at launch; player discovers 600s and exits at once.
        Assert.True(await service.StartPlaybackAsync(MovieTarget(duration: null)));
        Assert.Equal(550, launcher.LastStartPosition);

        await launcher.OnEnded!(550, 600);

        Assert.Empty(personal.WatchEvents);
        Assert.Empty(personal.Clears);
        Assert.Contains(personal.Saves, s => s.MediaFileId == 7 && s.Position == 550);
        Assert.NotNull(service.LastPlaybackEnded);
        Assert.False(service.LastPlaybackEnded!.QualifiedAsWatched);
    }

    // Review 2026-12-27 M1: player still loading / seek not yet applied
    // reports final position 0 on an instant exit — the resume point must
    // be re-persisted, not cleared by the seek-back branch.
    [Fact]
    public async Task InstantExitReportingZero_KeepsResumePoint()
    {
        var now = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
        var personal = new FakePersonal
        {
            SavedProgress = new PlaybackProgressRecord(7, 550, 1000, now)
        };
        var launcher = new FakeLauncher();
        var service = new PlaybackTrackingService(
            launcher, personalLibraryRepository: personal, clock: () => now);

        // #15: 550/600 (>= 80% of target) still resumes at 550.
        Assert.True(await service.StartPlaybackAsync(MovieTarget(duration: 600)));
        Assert.Equal(550, launcher.LastStartPosition);

        await launcher.OnEnded!(0, 600);

        Assert.Empty(personal.WatchEvents);
        Assert.Empty(personal.Clears);
        Assert.Contains(personal.Saves, s => s.MediaFileId == 7 && s.Position == 550);
        Assert.Equal(550, personal.SavedProgress!.PositionSeconds);
        Assert.False(service.LastPlaybackEnded!.QualifiedAsWatched);
    }

    // M1, supersede/shutdown shape: a tick reporting 0 overwrites the
    // session position before StopActivePlaybackAsync persists it.
    [Fact]
    public async Task InstantStopAfterZeroTick_KeepsResumePoint()
    {
        var now = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
        var personal = new FakePersonal
        {
            SavedProgress = new PlaybackProgressRecord(7, 550, 1000, now)
        };
        var launcher = new FakeLauncher();
        var service = new PlaybackTrackingService(
            launcher, personalLibraryRepository: personal, clock: () => now);

        Assert.True(await service.StartPlaybackAsync(MovieTarget(duration: 600)));
        await launcher.OnTick!(0, 600, false);
        await service.StopActivePlaybackAsync();

        Assert.Empty(personal.WatchEvents);
        Assert.Empty(personal.Clears);
        Assert.Contains(personal.Saves, s => s.MediaFileId == 7 && s.Position == 550);
        Assert.Equal(550, personal.SavedProgress!.PositionSeconds);
    }

    [Fact]
    public async Task GenuinePlaybackPastThreshold_StillMarksWatched()
    {
        var now = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
        var personal = new FakePersonal
        {
            SavedProgress = new PlaybackProgressRecord(7, 550, 1000, now)
        };
        var launcher = new FakeLauncher();
        var service = new PlaybackTrackingService(
            launcher, personalLibraryRepository: personal, clock: () => now);

        Assert.True(await service.StartPlaybackAsync(MovieTarget(duration: null)));
        now = now.AddMinutes(2); // actually watched
        await launcher.OnEnded!(590, 600);

        Assert.Equal([3], personal.WatchEvents);
        Assert.Equal([7], personal.Clears);
        Assert.True(service.LastPlaybackEnded!.QualifiedAsWatched);
    }

    // ---------- A-M8 ----------

    [Fact]
    public async Task StartPlayback_WaitsForInFlightExitPersist()
    {
        var now = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
        var personal = new FakePersonal();
        var launcher = new FakeLauncher();
        var service = new PlaybackTrackingService(
            launcher, personalLibraryRepository: personal, clock: () => now);

        Assert.True(await service.StartPlaybackAsync(MovieTarget()));
        var firstOnEnded = launcher.OnEnded!;

        personal.BlockSave = new ManualResetEventSlim(false);
        var exitTask = Task.Run(() => firstOnEnded(300, 600));
        // D-A21: wait until the exit handler is actually inside the blocked
        // persist (signal, not a fixed delay that flakes on loaded CI).
        await personal.SaveEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var readsBefore = personal.GetProgressCount;
        // StartPlaybackAsync runs synchronously up to its first incomplete
        // await (the in-flight exit persist), so the blocked state below is
        // deterministic without sleeping.
        var secondStart = service.StartPlaybackAsync(MovieTarget());
        Assert.False(secondStart.IsCompleted);
        Assert.Equal(readsBefore, personal.GetProgressCount);
        Assert.Equal(1, launcher.LaunchCount);

        personal.BlockSave.Set();
        await exitTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(await secondStart.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(2, launcher.LaunchCount);
    }

    // ---------- A-L6 ----------

    [Fact]
    public void FindNextLocalEpisode_SkipsInvalidAndPicksDeterministicDuplicate()
    {
        var episodes = new List<UpNextEpisodeCandidate>
        {
            null!,
            new(0, 1, 6, true, false),
            new(20, 1, 6, true, false),
            new(10, 1, 6, true, false),
            new(30, 1, 7, true, false),
        };

        var next = PlaybackTrackingService.FindNextLocalEpisode(episodes, 1, 5);

        Assert.NotNull(next);
        Assert.Equal(10, next!.EpisodeId);
    }

    // ---------- A-M3 ----------

    // Review 2026-12-27 #17: ini=true means a flavor-matching INI was
    // successfully read (ConfigureWebInterface sets it only after
    // ReadAllText succeeds). An unreadable or wrong-flavor INI reaches this
    // as ini=false, so the registry port is used and never overwritten.
    [Theory]
    [InlineData(true, 1111, 2222, 1111)] // portable INI wins over registry
    [InlineData(true, 0, 2222, 13579)]   // INI read, no port: default written to INI wins
    [InlineData(false, 0, 2222, 2222)]   // no/unreadable/wrong-flavor INI: registry wins
    [InlineData(false, 0, 0, 13579)]
    public void MpcResolveTargetPort_IniWinsInPortableMode(bool ini, int iniPort, int registryPort, int expected)
    {
        Assert.Equal(expected, MpcWebTimelineTracker.ResolveTargetPort(ini, iniPort, registryPort));
    }

    [Theory]
    [InlineData(@"C:\MPC-BE\mpc-be64.exe", new[] { "mpc-be64.ini", "mpc-be.ini" })]
    [InlineData(@"C:\MPC-BE\mpc-be.exe", new[] { "mpc-be.ini", "mpc-be64.ini" })]
    [InlineData(@"C:\MPC-HC\mpc-hc64.exe", new[] { "mpc-hc64.ini", "mpc-hc.ini" })]
    [InlineData(@"C:\MPC-HC\mpc-hc.exe", new[] { "mpc-hc.ini", "mpc-hc64.ini" })]
    // Folder name must not flip flavor; unknown exe matches only its stem.
    [InlineData(@"C:\mpc-be\mpc-hc64.exe", new[] { "mpc-hc64.ini", "mpc-hc.ini" })]
    [InlineData(@"C:\Players\custom-player.exe", new[] { "custom-player.ini" })]
    public void MpcIniCandidates_MatchExeFlavorOnly(string exePath, string[] expected)
    {
        Assert.Equal(expected, MpcWebTimelineTracker.IniCandidatesForExe(exePath));
    }

    // ---------- A-M4 / A-L7 ----------

    [Theory]
    [InlineData(@"--sub-file {subtitle} {path}", @"""C:\Movies\film.mkv""")]
    [InlineData(@"/sub {subtitle} {path}", @"""C:\Movies\film.mkv""")]
    [InlineData(@"--sub-file ""{subtitle}"" {path}", @"""C:\Movies\film.mkv""")]
    [InlineData(@"""--sub={subtitle}"" {path}", @"""C:\Movies\film.mkv""")]
    [InlineData(@"--sub-file={subtitle} {path}", @"""C:\Movies\film.mkv""")]
    public void BuildCustomArguments_NoSubtitle_StripsWholeFlag(string template, string expected)
    {
        var args = PlayerProcessLauncher.BuildCustomArguments(template, @"C:\Movies\film.mkv", 0, null);
        Assert.Equal(expected, args);
    }

    [Fact]
    public void BuildCustomArguments_WithSubtitle_KeepsSpaceFlag()
    {
        var args = PlayerProcessLauncher.BuildCustomArguments(
            @"--sub-file {subtitle} {path}", @"C:\Movies\film.mkv", 0, @"C:\Movies\film.ar.srt");
        Assert.Equal(@"--sub-file ""C:\Movies\film.ar.srt"" ""C:\Movies\film.mkv""", args);
    }

    [Theory]
    [InlineData(@"\player.exe", false)]
    [InlineData(@"C:player.exe", false)]
    [InlineData(@"C:\Tools\player.exe", true)]
    [InlineData(@"\\server\share\player.exe", false)] // UNC stays rejected (security decision)
    [InlineData("mpv", true)]
    public void IsPermittedCustomPlayerPath_RejectsDriveRelative(string path, bool expected)
    {
        Assert.Equal(expected, PlayerProcessLauncher.IsPermittedCustomPlayerPath(path));
    }

    // ---------- B4-H2 ----------

    private static byte[] ZipOf(params (string Name, string Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name);
                using var writer = new StreamWriter(entry.Open());
                writer.Write(content);
            }
        }
        return ms.ToArray();
    }

    private static string Srt(string marker) => $"1\n00:00:01,000 --> 00:00:02,000\n{marker}";

    [Fact]
    public void Extract_SeasonPack_PicksRequestedEpisodeAndLanguage()
    {
        var zip = ZipOf(
            ("Show.S01E01.ar.srt", Srt("E01-AR")),
            ("Show.S01E05.en.srt", Srt("E05-EN")),
            ("Show.S01E05.ar.srt", Srt("E05-AR")),
            ("Show.S01E06.ar.srt", Srt("E06-AR")));

        var (bytes, ext) = SubtitleDownloadService.ExtractSubtitleEntry(zip, "ar", 1, 5);

        Assert.Equal(".srt", ext);
        Assert.Contains("E05-AR", Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public void Extract_OnlyWrongEpisodes_Refuses()
    {
        var zip = ZipOf(
            ("Show.S01E01.ar.srt", Srt("E01")),
            ("Show.S01E02.ar.srt", Srt("E02")));

        Assert.Throws<InvalidOperationException>(
            () => SubtitleDownloadService.ExtractSubtitleEntry(zip, "ar", 1, 5));
    }

    [Fact]
    public void Extract_MultiLanguage_PicksRequestedAndFullOverForced()
    {
        var zip = ZipOf(
            ("Movie.en.srt", Srt("EN")),
            ("Movie.ar.forced.srt", Srt("AR-FORCED")),
            ("Movie.ar.srt", Srt("AR-FULL")));

        var (bytes, _) = SubtitleDownloadService.ExtractSubtitleEntry(zip, "ar", null, null);

        Assert.Contains("AR-FULL", Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public void Extract_AmbiguousDistinctEntries_RefusesInsteadOfFirst()
    {
        var zip = ZipOf(
            ("Movie.GroupA.srt", Srt("A")),
            ("Movie.GroupB.srt", Srt("B")));

        Assert.Throws<InvalidOperationException>(
            () => SubtitleDownloadService.ExtractSubtitleEntry(zip, "ar", null, null));
    }

    [Fact]
    public void Extract_IdenticalDuplicates_Accepted()
    {
        var zip = ZipOf(
            ("a/Movie.ar.srt", Srt("SAME")),
            ("b/Movie.ar.srt", Srt("SAME")));

        var (bytes, _) = SubtitleDownloadService.ExtractSubtitleEntry(zip, "ar", null, null);

        Assert.Contains("SAME", Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public async Task Save_SeasonPack_InfersEpisodeFromMediaFileName()
    {
        var root = Path.Combine(Path.GetTempPath(), "tbd-slice3-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var media = Path.Combine(root, "Show.S01E05.mkv");
            await File.WriteAllTextAsync(media, "dummy");
            var zip = ZipOf(
                ("Show.S01E01.ar.srt", Srt("E01")),
                ("Show.S01E05.ar.srt", Srt("E05")));

            var saved = await new SubtitleDownloadService().SaveSubtitleAsync(zip, media, "ar");

            Assert.Contains("E05", await File.ReadAllTextAsync(saved));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    // ---------- B4-M1 / B4-M2 ----------

    [Fact]
    public void Normalize_Utf16LeWithBom_DecodesToUtf8()
    {
        const string text = "1\n00:00:01,000 --> 00:00:02,000\nمرحبا";
        var utf16 = Encoding.Unicode.GetPreamble();
        var body = Encoding.Unicode.GetBytes(text);
        var bytes = new byte[utf16.Length + body.Length];
        utf16.CopyTo(bytes, 0);
        body.CopyTo(bytes, utf16.Length);

        var result = SubtitleDownloadService.NormalizeEncoding(bytes, "ar", ".srt");

        Assert.Equal(text, Encoding.UTF8.GetString(result));
    }

    [Fact]
    public void Normalize_Utf16BeBomless_DecodesToUtf8()
    {
        const string text = "1\n00:00:01,000 --> 00:00:02,000\nHello world, this is a subtitle";
        var bytes = Encoding.BigEndianUnicode.GetBytes(text);

        var result = SubtitleDownloadService.NormalizeEncoding(bytes, "en", ".srt");

        Assert.Equal(text, Encoding.UTF8.GetString(result));
    }

    [Fact]
    public void Normalize_BinarySub_PassesThroughUnchanged()
    {
        var bytes = new byte[] { 0x00, 0x01, 0x80, 0xFF, 0xFE, 0xC3, 0x28 };

        var result = SubtitleDownloadService.NormalizeEncoding(bytes, "ar", ".sub");

        Assert.Equal(bytes, result);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \n  ")]
    [InlineData("<!DOCTYPE html><html><body>Not found</body></html>")]
    [InlineData("<html><head><title>Error</title></head></html>")]
    [InlineData("{\"error\":\"rate limited\"}")]
    public void Validate_RejectsEmptyAndNonSubtitlePayloads(string payload)
    {
        Assert.Throws<InvalidDataException>(
            () => SubtitleDownloadService.ValidateSubtitleContent(Encoding.UTF8.GetBytes(payload), ".srt"));
    }

    [Fact]
    public async Task Save_EmptyPayload_ThrowsAndCreatesNoFile()
    {
        var root = Path.Combine(Path.GetTempPath(), "tbd-slice3-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var media = Path.Combine(root, "Movie.mkv");
            await File.WriteAllTextAsync(media, "dummy");
            var zip = ZipOf(("Movie.ar.srt", ""));

            await Assert.ThrowsAsync<InvalidDataException>(
                () => new SubtitleDownloadService().SaveSubtitleAsync(zip, media, "ar"));
            Assert.False(File.Exists(Path.Combine(root, "Movie.ar.srt")));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
