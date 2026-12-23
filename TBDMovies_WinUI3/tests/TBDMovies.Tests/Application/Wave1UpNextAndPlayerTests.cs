using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TBDMovies.Application.Configuration;
using TBDMovies.Application.Playback;
using TBDMovies.Application.Repositories;
using TBDMovies.Domain.Playback;
using TBDMovies.FileSystem.Playback;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class Wave1UpNextAndPlayerTests
{
    private static string UiRoot => Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "TBDMovies.UI"));

    [Fact]
    public void BuildCustomArguments_SubtitleToken_QuotesSafelyWhenPresent()
    {
        var media = @"C:\TV Shows\Show\S01E01.mkv";
        var sub = @"C:\TV Shows\Show\S01E01.ar.srt";

        var unquoted = PlayerProcessLauncher.BuildArguments(
            media, 45, MediaPlayerType.Custom, @"--play {path} --sub-file={subtitle} --start={seconds}", sub);
        var quoted = PlayerProcessLauncher.BuildArguments(
            media, 45, MediaPlayerType.Custom, @"""{path}"" --sub-file=""{SUBTITLE}"" --time={time}", sub);
        var trailingSlash = PlayerProcessLauncher.BuildCustomArguments(
            @"{path} {subtitle}", media, 0, @"C:\Subs\dir\");

        Assert.Equal(@"--play ""C:\TV Shows\Show\S01E01.mkv"" --sub-file=""C:\TV Shows\Show\S01E01.ar.srt"" --start=45", unquoted);
        Assert.Equal(@"""C:\TV Shows\Show\S01E01.mkv"" --sub-file=""C:\TV Shows\Show\S01E01.ar.srt"" --time=00:00:45", quoted);
        Assert.Equal(@"""C:\TV Shows\Show\S01E01.mkv"" ""C:\Subs\dir\\""", trailingSlash);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(@"C:\Subs\bad""quote.srt")]
    public void BuildCustomArguments_SubtitleToken_StripsCleanlyWhenAbsentOrUnsafe(string? subtitlePath)
    {
        var media = @"C:\My  Shows\Show\{subtitle}.mkv";

        var withFlag = PlayerProcessLauncher.BuildArguments(
            media, 30, MediaPlayerType.Custom, @"""{path}"" --sub-file={subtitle} --start={seconds}", subtitlePath);
        var withQuotedFlag = PlayerProcessLauncher.BuildArguments(
            media, 30, MediaPlayerType.Custom, @"""{path}"" --sub-file=""{subtitle}"" --start={seconds}", subtitlePath);
        var standalone = PlayerProcessLauncher.BuildArguments(
            media, 0, MediaPlayerType.Custom, @"""{path}"" {subtitle}", subtitlePath);
        var standaloneQuoted = PlayerProcessLauncher.BuildArguments(
            media, 0, MediaPlayerType.Custom, @"""{path}"" ""{subtitle}""", subtitlePath);

        Assert.Equal(@"""C:\My  Shows\Show\{subtitle}.mkv"" --start=30", withFlag);
        Assert.Equal(@"""C:\My  Shows\Show\{subtitle}.mkv"" --start=30", withQuotedFlag);
        Assert.Equal(@"""C:\My  Shows\Show\{subtitle}.mkv""", standalone);
        Assert.Equal(@"""C:\My  Shows\Show\{subtitle}.mkv""", standaloneQuoted);
    }

    [Fact]
    public void DetectInstalledPlayers_ReturnsDetectedPlayersWithResolvedPaths()
    {
        var vlcPath = @"C:\Program Files\VideoLAN\VLC\vlc.exe";
        var mpcPath = @"C:\Program Files\MPC-HC\mpc-hc64.exe";
        var mpvPath = @"C:\Users\Test\scoop\shims\mpv.exe";

        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            vlcPath,
            mpcPath,
            mpvPath
        };

        var detected = PlayerProcessLauncher.DetectInstalledPlayers(
            vlcCandidates: new[] { @"C:\Missing\vlc.exe", vlcPath },
            mpcCandidates: new[] { @"C:\Missing\mpc-be64.exe", mpcPath },
            mpvCandidates: new[] { mpvPath },
            fileExists: existing.Contains,
            includeRegistry: false);

        Assert.Equal(3, detected.Count);
        Assert.Contains(detected, p => p.PlayerType == MediaPlayerType.Vlc && p.DisplayName == "VLC" && p.ExecutablePath == vlcPath);
        Assert.Contains(detected, p => p.PlayerType == MediaPlayerType.Mpc && p.DisplayName == "MPC-HC" && p.ExecutablePath == mpcPath);
        Assert.Contains(detected, p => p.PlayerType == MediaPlayerType.Mpv && p.DisplayName == "mpv" && p.ExecutablePath == mpvPath);
    }

    [Fact]
    public void DetectInstalledPlayers_DistinguishesMpcBeAndHandlesNoneInstalled()
    {
        var mpcBePath = @"C:\Program Files\MPC-BE x64\mpc-be64.exe";

        var onlyMpcBe = PlayerProcessLauncher.DetectInstalledPlayers(
            vlcCandidates: new[] { @"C:\Missing\vlc.exe" },
            mpcCandidates: new[] { mpcBePath },
            mpvCandidates: new[] { @"C:\Missing\mpv.exe" },
            fileExists: p => string.Equals(p, mpcBePath, StringComparison.OrdinalIgnoreCase),
            includeRegistry: false);

        var single = Assert.Single(onlyMpcBe);
        Assert.Equal(MediaPlayerType.Mpc, single.PlayerType);
        Assert.Equal("MPC-BE", single.DisplayName);
        Assert.Equal(mpcBePath, single.ExecutablePath);

        var none = PlayerProcessLauncher.DetectInstalledPlayers(
            vlcCandidates: new[] { @"C:\Missing\vlc.exe" },
            mpcCandidates: new[] { @"C:\Missing\mpc-hc64.exe" },
            mpvCandidates: new[] { @"C:\Missing\mpv.exe" },
            fileExists: _ => false,
            includeRegistry: false);

        Assert.Empty(none);

        var vlcCandidates = PlayerProcessLauncher.GetVlcCandidatePaths(@"C:\PF", @"C:\PF86");
        Assert.Equal(2, vlcCandidates.Count);
        Assert.Contains(vlcCandidates, p => p.EndsWith("vlc.exe", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AutoPlayNextEpisodeSetting_DefaultsOffAndRoundTrips()
    {
        var settings = new InMemorySettingsRepository();
        var service = new PlaybackTrackingService(new StubLauncher(), settingsRepository: settings);

        Assert.False(service.IsAutoPlayNextEpisodeEnabled());

        service.SetAutoPlayNextEpisodeEnabled(true);
        Assert.True(service.IsAutoPlayNextEpisodeEnabled());
        Assert.Equal("true", settings.Get(SettingsKeys.AutoPlayNextEpisode));

        service.SetAutoPlayNextEpisodeEnabled(false);
        Assert.False(service.IsAutoPlayNextEpisodeEnabled());
        Assert.Equal("false", settings.Get(SettingsKeys.AutoPlayNextEpisode));
    }

    [Fact]
    public async Task PlaybackTrackingService_ShouldOfferUpNext_Requires80PercentAndNaturalExit()
    {
        var launcher = new ControllableLauncher();
        var service = new PlaybackTrackingService(launcher);

        var targetA = new PlaybackMediaTarget(101, @"C:\Shows\S01E01.mkv", 1000.0, IsMovie: false, EpisodeId: 1, SeasonNumber: 1, EpisodeNumber: 1);
        var targetB = new PlaybackMediaTarget(102, @"C:\Shows\S01E02.mkv", 1000.0, IsMovie: false, EpisodeId: 2, SeasonNumber: 1, EpisodeNumber: 2);

        // 1. Sub-80% exit (790/1000 = 79%) -> must NOT offer Up Next
        await service.StartPlaybackAsync(targetA);
        await launcher.CompleteLastExitAsync(790.0, 1000.0);
        Assert.False(service.ShouldOfferUpNext(101));
        Assert.NotNull(service.LastPlaybackEnded);
        Assert.False(service.LastPlaybackEnded!.QualifiedAsWatched);

        // 2. >=80% natural exit (850/1000 = 85%) -> MUST offer Up Next for 101 only, NOT 102
        await service.StartPlaybackAsync(targetA);
        await launcher.CompleteLastExitAsync(850.0, 1000.0);
        Assert.True(service.ShouldOfferUpNext(101));
        Assert.False(service.ShouldOfferUpNext(102));

        // 3. Forced stop via StopActivePlaybackAsync (even at >=80%) -> IsNaturalExit is false -> must NOT offer Up Next
        await service.StartPlaybackAsync(targetB);
        await launcher.ReportProgressAsync(900.0, 1000.0, isPaused: false);
        await service.StopActivePlaybackAsync();
        Assert.False(service.ShouldOfferUpNext(102));
        Assert.False(service.ShouldOfferUpNext(101));
    }

    [Fact]
    public void FindNextLocalEpisode_SkipsMissingAndCrossesSeasonBoundaries()
    {
        var episodes = new[]
        {
            new UpNextEpisodeCandidate(EpisodeId: 10, SeasonNumber: 0, EpisodeNumber: 1, HasLocalFile: true, IsFileMissing: false),
            new UpNextEpisodeCandidate(EpisodeId: 11, SeasonNumber: 1, EpisodeNumber: 1, HasLocalFile: true, IsFileMissing: false),
            new UpNextEpisodeCandidate(EpisodeId: 12, SeasonNumber: 1, EpisodeNumber: 2, HasLocalFile: true, IsFileMissing: true),  // missing
            new UpNextEpisodeCandidate(EpisodeId: 13, SeasonNumber: 1, EpisodeNumber: 3, HasLocalFile: false, IsFileMissing: false), // cloud-only
            new UpNextEpisodeCandidate(EpisodeId: 14, SeasonNumber: 1, EpisodeNumber: 4, HasLocalFile: true, IsFileMissing: false),
            new UpNextEpisodeCandidate(EpisodeId: 21, SeasonNumber: 2, EpisodeNumber: 1, HasLocalFile: true, IsFileMissing: false),
        };

        // After S01E01 -> skips missing E02 and cloud-only E03 -> picks S01E04
        var afterE01 = PlaybackTrackingService.FindNextLocalEpisode(episodes, 1, 1);
        Assert.NotNull(afterE01);
        Assert.Equal(14, afterE01!.EpisodeId);

        // After S01E04 -> crosses to S02E01
        var afterE04 = PlaybackTrackingService.FindNextLocalEpisode(episodes, 1, 4);
        Assert.NotNull(afterE04);
        Assert.Equal(21, afterE04!.EpisodeId);

        // After S02E01 (last local episode) -> null (does not loop back to S00E01 or S01E01)
        var afterLast = PlaybackTrackingService.FindNextLocalEpisode(episodes, 2, 1);
        Assert.Null(afterLast);
    }

    [Fact]
    public void UiContracts_UpNextStripAndSettingsPlayerDetectionAreWiredSafely()
    {
        var tvXaml = File.ReadAllText(Path.Combine(UiRoot, "Views", "TVShowDetailsPage.xaml"));
        var tvCode = File.ReadAllText(Path.Combine(UiRoot, "Views", "TVShowDetailsPage.xaml.cs"));
        var settingsXaml = File.ReadAllText(Path.Combine(UiRoot, "Views", "SettingsPage.xaml"));
        var settingsCode = File.ReadAllText(Path.Combine(UiRoot, "Views", "SettingsPage.xaml.cs"));

        Assert.Contains("x:Name=\"UpNextStripBorder\"", tvXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"UpNextPlayButton\"", tvXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"UpNextDismissButton\"", tvXaml, StringComparison.Ordinal);
        Assert.Contains("ShouldOfferUpNext(mediaFileId)", tvCode, StringComparison.Ordinal);
        Assert.Contains("FindNextLocalEpisode(", tvCode, StringComparison.Ordinal);
        Assert.Contains("IsAutoPlayNextEpisodeEnabled()", tvCode, StringComparison.Ordinal);
        Assert.Contains("CancelUpNextCountdown(hideStrip: true);", tvCode, StringComparison.Ordinal);

        Assert.Contains("x:Name=\"DetectPlayersButton\"", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"DetectPlayersInfoBar\"", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"AutoPlayNextEpisodeToggle\"", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("Task.Run(", settingsCode, StringComparison.Ordinal);
        Assert.Contains("PlayerProcessLauncher.DetectInstalledPlayers()", settingsCode, StringComparison.Ordinal);
        Assert.Contains("SetAutoPlayNextEpisodeEnabled(", settingsCode, StringComparison.Ordinal);
    }

    private sealed class InMemorySettingsRepository : ISettingsRepository
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        public string? Get(string key) => _values.TryGetValue(key, out var value) ? value : null;
        public void Set(string key, string value, DateTimeOffset updatedAtUtc) => _values[key] = value;
        public void Delete(string key) => _values.Remove(key);
    }

    private sealed class StubLauncher : IPlayerProcessLauncher
    {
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
            string? subtitleFilePath = null) => Task.FromResult(true);
    }

    private sealed class ControllableLauncher : IPlayerProcessLauncher
    {
        private Func<double, double?, Task>? _onEnded;
        private Func<double, double?, bool, Task>? _onProgress;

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
            _onEnded = onPlaybackEnded;
            _onProgress = onProgressTick;
            return Task.FromResult(true);
        }

        public Task ReportProgressAsync(double position, double? duration, bool isPaused)
            => _onProgress is not null ? _onProgress(position, duration, isPaused) : Task.CompletedTask;

        public Task CompleteLastExitAsync(double finalPosition, double? duration)
            => _onEnded is not null ? _onEnded(finalPosition, duration) : Task.CompletedTask;
    }
}
