using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Dto;
using TBDMovies.Application.External;
using TBDMovies.Application.Playback;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Shows;
using TBDMovies.Domain.Media.Discovery;
using TBDMovies.Domain.Media.Parser;
using TBDMovies.Domain.Metadata.Contracts;
using TBDMovies.Domain.Playback;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Xunit;

namespace TBDMovies.Tests.Application;

/// <summary>
/// Daily audit 2026-12-22, slice B (Application, non-Trakt): regression tests for the
/// fixes in AUDIT_2026-12-22_SLICE_B_APPLICATION.md.
/// </summary>
public sealed class Audit20261222ApplicationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tbdmovies_audit22b_" + Guid.NewGuid().ToString("N"));
    private readonly string _connection;
    private readonly CatalogUnitOfWorkFactory _factory;
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

    public Audit20261222ApplicationTests()
    {
        Directory.CreateDirectory(_root);
        _connection = "Data Source=" + Path.Combine(_root, "catalog.db");
        new DatabaseMigrator(_connection).Migrate();
        _factory = new CatalogUnitOfWorkFactory(_connection);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch { }
    }

    // ---- MediaFolderConfig -------------------------------------------------

    [Fact]
    public void MediaFolderConfig_DuplicateSpellingsMerge_DisabledCopyWins()
    {
        var parsed = MediaFolderConfigCodec.Parse(
            """[{"path":"D:\\Movies","kind":"auto","enabled":false},{"path":"D:/Movies/","kind":"movies","enabled":true}]""");

        var entry = Assert.Single(parsed);
        Assert.False(entry.Enabled);
        Assert.Equal(MediaFolderKind.Movies, entry.Kind);
    }

    [Fact]
    public void MediaFolderConfig_StringEnabledFalse_IsHonored_AndGarbageFailsClosed()
    {
        var parsed = MediaFolderConfigCodec.Parse(
            """[{"path":"D:\\A","enabled":"false"},{"path":"D:\\B","enabled":"yes-please"}]""");

        Assert.Equal(2, parsed.Count);
        Assert.False(parsed[0].Enabled);
        Assert.False(parsed[1].Enabled);
    }

    [Fact]
    public void MediaFolderConfig_Serialize_DisabledDuplicateWins()
    {
        var json = MediaFolderConfigCodec.Serialize(
        [
            new MediaFolderEntry(@"D:\Movies", MediaFolderKind.Auto, Enabled: true),
            new MediaFolderEntry(@"D:\Movies\", MediaFolderKind.Auto, Enabled: false)
        ]);

        var roundTripped = MediaFolderConfigCodec.Parse(json);
        Assert.False(Assert.Single(roundTripped).Enabled);
    }

    // ---- TvEpisodeGapDetector ----------------------------------------------

    [Fact]
    public void GapDetector_HugeEpisodeNumber_DoesNotAllocateFabricatedGaps()
    {
        Assert.Empty(TvEpisodeGapDetector.FindMissingEpisodesInSeason(1, [1, 999999]));
        Assert.Empty(TvEpisodeGapDetector.FindMissingEpisodesInSeason(1, [1, int.MaxValue]));
        Assert.Equal([2, 3], TvEpisodeGapDetector.FindMissingEpisodesInSeason(1, [1, 4]));
    }

    // ---- LibraryRepairService ----------------------------------------------

    [Fact]
    public void MoveMovieToSeries_ZeroFiles_RefusesAndKeepsMovie()
    {
        int showId, movieId;
        using (var uow = _factory.Begin())
        {
            showId = uow.TvShows.Create(new TvShowCatalogData(null, null, "Show"), Now).Id;
            movieId = uow.Movies.Create(
                new MovieCatalogData(null, null, "Cloud Only", null, null, null,
                    ImmutableArray<string>.Empty, null, null, null, MetadataStatus.Pending),
                Now).Id;
            uow.Commit();
        }

        var repair = new LibraryRepairService(_factory, () => Now);
        Assert.Throws<InvalidOperationException>(() => repair.MoveMovieToSeries(movieId, showId, 1, 1));

        using var check = _factory.Begin();
        Assert.NotNull(check.Movies.GetById(movieId));
    }

    // ---- ImportService ------------------------------------------------------

    [Fact]
    public async Task ImportSelected_NullSelection_IsReportedFailed_NotCrashWholeBatch()
    {
        var service = new ImportService(_factory, new StubProvider());
        var movie = new DiscoveredMedia(
            Path.Combine(_root, "Movie.mkv"), 100,
            new ParsedMedia("Movie.mkv", MediaType.Movie, "Movie", 2020, "1080p", "web", "h264", ".mkv", null, null),
            DiscoveryClassification.MovieCandidate, null);

        var result = await service.ImportSelectedAsync(
            [null!, new ImportSelection(movie, LocalOnly: true), new ImportSelection(null!)]);

        Assert.Equal(3, result.Items.Count);
        Assert.Equal(ImportItemStatus.RegistrationFailed, result.Items[0].Status);
        Assert.True(result.Items[1].Registered);
        Assert.Equal(ImportItemStatus.RegistrationFailed, result.Items[2].Status);
        Assert.Equal(1, result.RegisteredCount);
    }

    // ---- MetadataMatchingService -------------------------------------------

    [Fact]
    public async Task RefreshMovie_BlankProviderFields_PreserveStoredMetadata_AndLocalizedFailureIsBestEffort()
    {
        int movieId;
        using (var uow = _factory.Begin())
        {
            movieId = uow.Movies.Create(
                new MovieCatalogData("tmdb", "42", "Kept Title", "Original", 2001, "Kept overview",
                    ImmutableArray.Create("Drama"), 120, 8.5, "/kept.jpg", MetadataStatus.Ready),
                Now).Id;
            uow.Commit();
        }

        var provider = new StubProvider
        {
            MovieToReturn = new MovieMetadata(
                "tmdb", "42", "  ", "", null, "", ImmutableArray<string>.Empty, null, null, "")
        };
        var service = new MetadataMatchingService(
            _factory, provider, clock: () => Now, localizedStore: new ThrowingLocalizedStore());

        var refreshed = await service.RefreshMovieMetadataAsync(movieId);

        Assert.NotNull(refreshed);
        Assert.Equal("Kept Title", refreshed!.Title);
        Assert.Equal("Kept overview", refreshed.Overview);
        Assert.Equal("/kept.jpg", refreshed.PosterReference);
        Assert.Single(refreshed.Genres, "Drama");
        Assert.Equal(2001, refreshed.Year);
    }

    // ---- PlaybackTrackingService -------------------------------------------

    [Fact]
    public async Task Playback_SeekBackBelowResumeThreshold_ClearsSavedProgress()
    {
        var now = Now;
        var (fileId, personal) = SeedFileWithProgress(500.0);
        var launcher = new CapturingLauncher();
        var tracker = new PlaybackTrackingService(launcher, personalLibraryRepository: personal, clock: () => now);
        var target = new PlaybackMediaTarget(fileId, Path.Combine(_root, "Movie.mkv"), 3600.0, IsMovie: true);

        Assert.True(await tracker.StartPlaybackAsync(target));
        now = now.AddSeconds(15);
        await launcher.OnEnded!(5.0, 3600.0);

        Assert.Null(personal.GetPlaybackProgress(fileId));
    }

    [Fact]
    public async Task Playback_StopThenExitCallback_FiresPlaybackEndedOnlyOnce()
    {
        var (fileId, personal) = SeedFileWithProgress(500.0);
        var launcher = new CapturingLauncher();
        var tracker = new PlaybackTrackingService(launcher, personalLibraryRepository: personal, clock: () => Now);
        var endedCount = 0;
        tracker.PlaybackEnded += (_, _) => endedCount++;
        var target = new PlaybackMediaTarget(fileId, Path.Combine(_root, "Movie.mkv"), 3600.0, IsMovie: true);

        Assert.True(await tracker.StartPlaybackAsync(target));
        await tracker.StopActivePlaybackAsync();
        await launcher.OnEnded!(500.0, 3600.0);

        Assert.Equal(1, endedCount);
    }

    private (int FileId, PersonalLibraryRepository Personal) SeedFileWithProgress(double position)
    {
        int fileId;
        using (var uow = _factory.Begin())
        {
            var movie = uow.Movies.Create(
                new MovieCatalogData(null, null, "Movie", null, 2020, null,
                    ImmutableArray<string>.Empty, null, null, null, MetadataStatus.Pending),
                Now);
            fileId = uow.MediaFiles.Add(
                new VerifiedMediaFileFacts(Path.Combine(_root, "Movie.mkv"), 100, ".mkv", null, null, null, Now),
                movie.Id).Id;
            uow.Commit();
        }

        var personal = new PersonalLibraryRepository(_connection);
        personal.SavePlaybackProgress(fileId, position, 3600.0, Now);
        return (fileId, personal);
    }

    private sealed class CapturingLauncher : IPlayerProcessLauncher
    {
        public Func<double, double?, Task>? OnEnded { get; private set; }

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
            OnEnded = onPlaybackEnded;
            return Task.FromResult(true);
        }
    }

    private sealed class StubProvider : IMetadataProvider
    {
        public string ProviderName => "tmdb";
        public MovieMetadata? MovieToReturn { get; set; }
        public IReadOnlyList<MovieCandidate> Search(MovieSearchQuery query) => [];
        public MovieMetadata? GetMovie(string externalId) => MovieToReturn;
    }

    private sealed class ThrowingLocalizedStore : ILocalizedMetadataStore
    {
        public void UpsertBilingual(string entityType, int entityId, string? originalLanguage,
            LocalizedMetadataEntry? english, LocalizedMetadataEntry? arabic) =>
            throw new InvalidOperationException("localized store unavailable");

        public void UpsertBatch(IReadOnlyList<LocalizedMetadataRecord> records) =>
            throw new InvalidOperationException("localized store unavailable");

        public IReadOnlyDictionary<int, LocalizedMetadataView> GetByType(string entityType, string activeLanguage) =>
            new Dictionary<int, LocalizedMetadataView>();

        public LocalizedMetadataView? GetOne(string entityType, int entityId, string activeLanguage) => null;

        public IReadOnlySet<int> GetEntityIdsWithLanguage(string entityType, string language) => new HashSet<int>();
    }
}
