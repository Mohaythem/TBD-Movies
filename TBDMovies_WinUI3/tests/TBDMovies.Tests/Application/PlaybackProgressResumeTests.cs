using System.Text.Json;
using TBDMovies.Application.Playback;
using TBDMovies.Application.Trakt;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Metadata;
using TBDMovies.Domain.Playback;
using TBDMovies.Infrastructure.Persistence;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class PlaybackProgressResumeTests
{
    private sealed class CapturingPlayerLauncher : IPlayerProcessLauncher
    {
        public double CapturedStartPosition { get; private set; }
        public Func<double, double?, Task>? CapturedOnEnded { get; private set; }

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
            CapturedStartPosition = startPositionSeconds;
            CapturedOnEnded = onPlaybackEnded;
            return Task.FromResult(true);
        }
    }

    [Fact]
    public async Task V31Migration_SavesResumesAndClearsPlaybackProgress()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"tbd_test_resume_v31_{Guid.NewGuid():N}.db");
        var connStr = $"Data Source={dbPath}";
        try
        {
            var migrator = new DatabaseMigrator(connStr);
            migrator.Migrate(30);
            migrator.Migrate(31);

            using var connection = SqliteConnections.Open(connStr);
            var movieRepo = new MovieRepository(connection);
            var fileRepo = new MediaFileRepository(connection);
            var personalRepo = new PersonalLibraryRepository(connStr);

            var now = new DateTimeOffset(2026, 12, 4, 18, 0, 0, TimeSpan.Zero);
            var movie = movieRepo.Create(new MovieCatalogData(
                provider: "tmdb", externalId: "550", title: "Fight Club", originalTitle: null, year: 1999,
                overview: null, genres: ["Drama"], runtimeMinutes: 139, rating: null, posterReference: null,
                metadataStatus: MetadataStatus.Ready), now);
            var mediaPath = Path.Combine(Path.GetTempPath(), "FightClub.mkv");
            var file = fileRepo.Add(new VerifiedMediaFileFacts(mediaPath, 1024, ".mkv", null, null, null, now), movie.Id);

            // Seed saved resume position at 1200s out of 8340s
            personalRepo.SavePlaybackProgress(file.Id, 1200.0, 8340.0, now);
            var loaded = personalRepo.GetPlaybackProgress(file.Id);
            Assert.NotNull(loaded);
            Assert.Equal(1200.0, loaded!.PositionSeconds);

            var launcher = new CapturingPlayerLauncher();
            var tracker = new PlaybackTrackingService(
                launcher,
                personalLibraryRepository: personalRepo,
                clock: () => now.AddMinutes(5));

            var target = new PlaybackMediaTarget(
                file.Id,
                file.CurrentPath,
                8340.0,
                IsMovie: true,
                MovieId: movie.Id,
                MovieTmdbId: 550,
                MovieTitle: movie.Title,
                MovieYear: movie.Year);

            Assert.True(await tracker.StartPlaybackAsync(target));
            Assert.Equal(1200.0, launcher.CapturedStartPosition);

            // Exit at 50% -> saves new position 4170s
            await launcher.CapturedOnEnded!(4170.0, 8340.0);
            var updated = personalRepo.GetPlaybackProgress(file.Id);
            Assert.NotNull(updated);
            Assert.Equal(4170.0, updated!.PositionSeconds);

            // Exit at 90% -> clears saved position (qualifies as watched)
            Assert.True(await tracker.StartPlaybackAsync(target));
            Assert.Equal(4170.0, launcher.CapturedStartPosition);
            await launcher.CapturedOnEnded!(7500.0, 8340.0);
            Assert.Null(personalRepo.GetPlaybackProgress(file.Id));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
        }
    }

    [Fact]
    public void ParsePlaybackProgress_ParsesMovieAndEpisodeAndSkipsCompleted()
    {
        var json = JsonDocument.Parse("""
            [
              {
                "progress": 42.5,
                "paused_at": "2026-12-04T12:00:00.000Z",
                "type": "movie",
                "movie": { "ids": { "tmdb": 550 } }
              },
              {
                "progress": 85.0,
                "paused_at": "2026-12-04T12:05:00.000Z",
                "type": "movie",
                "movie": { "ids": { "tmdb": 603 } }
              },
              {
                "progress": 25.0,
                "paused_at": "2026-12-04T12:10:00.000Z",
                "type": "episode",
                "episode": { "season": 2, "number": 3 },
                "show": { "ids": { "tmdb": 1399 } }
              }
            ]
            """).RootElement;

        var items = TraktDataProjections.ParsePlaybackProgress(json);
        Assert.Equal(2, items.Count);
        Assert.Equal("MOVIE", items[0].MediaKind);
        Assert.Equal(550, items[0].TmdbId);
        Assert.Equal(42.5, items[0].ProgressPercent);

        Assert.Equal("EPISODE", items[1].MediaKind);
        Assert.Equal(1399, items[1].TmdbId);
        Assert.Equal(2, items[1].SeasonNumber);
        Assert.Equal(3, items[1].EpisodeNumber);
    }
}
