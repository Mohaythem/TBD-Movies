using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Dto;
using TBDMovies.Application.External;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Shows;
using TBDMovies.Domain.Metadata.Contracts;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class Wave2CloudTvTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"tbdmovies_w2cloudtv_{Guid.NewGuid():N}.db");
    private readonly string _connectionString;
    private readonly CatalogUnitOfWorkFactory _factory;

    public Wave2CloudTvTests()
    {
        _connectionString = $"Data Source={_dbPath}";
        new DatabaseMigrator(_connectionString).Migrate();
        _factory = new CatalogUnitOfWorkFactory(_connectionString);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { if (File.Exists(_dbPath)) File.Delete(_dbPath); } catch { }
    }

    [Fact]
    public async Task CloudOnlyShow_RefreshMetadata_PersistsEpisodesWithRealIds_AndSupportsWatchAndRating()
    {
        var now = new DateTimeOffset(2026, 12, 22, 18, 0, 0, TimeSpan.Zero);
        int showId;
        using (var uow = _factory.Begin())
        {
            var created = uow.TvShows.Create(
                new TvShowCatalogData("TMDB", "1396", "Breaking Bad", metadataStatus: MetadataStatus.Pending),
                now);
            uow.TvShows.SetCloudOnly(created.Id, true);
            showId = created.Id;
            uow.Commit();
        }

        var provider = new StubTvMetadataProvider
        {
            Show = new TvShowMetadata(
                "TMDB",
                "1396",
                "Breaking Bad",
                "Breaking Bad",
                2008,
                "A chemistry teacher turns to cooking meth.",
                ImmutableArray.Create("Drama", "Crime"),
                9.5,
                "/bb_poster.jpg",
                "/bb_backdrop.jpg",
                ImmutableArray.Create(
                    new TvSeasonMetadata(1, "Season 1", "First season", "/s1.jpg", "2008-01-20", ImmutableArray<TvEpisodeMetadata>.Empty, "3572"),
                    new TvSeasonMetadata(2, "Season 2", "Second season", "/s2.jpg", "2009-03-08", ImmutableArray<TvEpisodeMetadata>.Empty, "3573")),
                "Change the equation"),
            SeasonsByNumber =
            {
                [1] = new TvSeasonMetadata(
                    1,
                    "Season 1",
                    "First season",
                    "/s1.jpg",
                    "2008-01-20",
                    ImmutableArray.Create(
                        new TvEpisodeMetadata(1, "Pilot", "Walter White begins.", 58, "2008-01-20", 8.5, "/s1e1.jpg", "62085"),
                        new TvEpisodeMetadata(2, "Cat's in the Bag...", "Aftermath.", 48, "2008-01-27", 8.2, "/s1e2.jpg", "62086")),
                    "3572"),
                [2] = new TvSeasonMetadata(
                    2,
                    "Season 2",
                    "Second season",
                    "/s2.jpg",
                    "2009-03-08",
                    ImmutableArray.Create(
                        new TvEpisodeMetadata(1, "Seven Thirty-Seven", "Tuco trouble.", 47, "2009-03-08", 8.4, "/s2e1.jpg", "62092")),
                    "3573"),
            },
        };

        var matching = new MetadataMatchingService(_factory, provider, clock: () => now);
        var refreshed = await matching.RefreshTvShowMetadataAsync(showId, fetchEpisodes: true);

        Assert.NotNull(refreshed);
        Assert.Equal(MetadataStatus.Ready, refreshed!.MetadataStatus);

        AssertForeignKeysClean();
        var personalRepo = new PersonalLibraryRepository(_connectionString);
        var tvService = new TvLibraryService(
            new UnitOfWorkTvShowRepository(_factory),
            new UnitOfWorkTvSeasonRepository(_factory),
            new UnitOfWorkTvEpisodeRepository(_factory),
            history: personalRepo);

        var details = tvService.GetShowDetails(showId);
        Assert.Equal(2, details.Seasons.Count);

        var s1 = details.Seasons.Single(s => s.Number == 1);
        var s2 = details.Seasons.Single(s => s.Number == 2);
        Assert.Equal(2, s1.Episodes.Count);
        Assert.Single(s2.Episodes);

        var ep1 = s1.Episodes.Single(e => e.Number == 1);
        var ep2 = s1.Episodes.Single(e => e.Number == 2);
        var ep201 = s2.Episodes.Single(e => e.Number == 1);

        Assert.True(ep1.Id > 0);
        Assert.True(ep2.Id > 0);
        Assert.True(ep201.Id > 0);
        Assert.NotEqual(ep1.Id, ep2.Id);
        Assert.Equal("Pilot", ep1.Title);
        Assert.Equal(58, ep1.RuntimeMinutes);
        Assert.Equal("/s1e1.jpg", ep1.StillReference);
        Assert.Equal(EpisodeAvailability.NoFile, ep1.Availability);

        // Mark only S1E1 watched; S1E2 and S2E1 must stay unwatched.
        personalRepo.AddEpisodeWatchEvent(ep1.Id, now, now);
        var watchedIds = personalRepo.GetWatchedEpisodeIds(showId);
        Assert.Contains(ep1.Id, watchedIds);
        Assert.DoesNotContain(ep2.Id, watchedIds);
        Assert.DoesNotContain(ep201.Id, watchedIds);

        var detailsAfterWatch = tvService.GetShowDetails(showId);
        var s1After = detailsAfterWatch.Seasons.Single(s => s.Number == 1);
        Assert.True(s1After.Episodes.Single(e => e.Number == 1).Watched);
        Assert.False(s1After.Episodes.Single(e => e.Number == 2).Watched);

        // Rate cloud show and cloud episode S1E1; S1E2 remains unrated.
        personalRepo.SetPersonalRating("show", showId, 9, now);
        personalRepo.SetPersonalRating("episode", ep1.Id, 8, now);
        Assert.Equal(9, personalRepo.GetPersonalRating("show", showId));
        Assert.Equal(8, personalRepo.GetPersonalRating("episode", ep1.Id));
        Assert.Null(personalRepo.GetPersonalRating("episode", ep2.Id));
    }

    [Fact]
    public async Task CloudOnlyShow_SubsequentRefresh_CreatesNewEpisodesWithoutDuplicatingExisting()
    {
        var t1 = new DateTimeOffset(2026, 12, 22, 18, 0, 0, TimeSpan.Zero);
        var t2 = t1.AddHours(1);
        int showId;
        using (var uow = _factory.Begin())
        {
            var created = uow.TvShows.Create(
                new TvShowCatalogData("TMDB", "5001", "Ongoing Cloud Show", metadataStatus: MetadataStatus.Pending),
                t1);
            uow.TvShows.SetCloudOnly(created.Id, true);
            showId = created.Id;
            uow.Commit();
        }

        var provider = new StubTvMetadataProvider
        {
            Show = new TvShowMetadata(
                "TMDB",
                "5001",
                "Ongoing Cloud Show",
                null,
                2026,
                "Overview",
                ImmutableArray.Create("Sci-Fi"),
                8.0,
                "/p.jpg",
                null,
                ImmutableArray.Create(new TvSeasonMetadata(1, "Season 1", null, null, "2026-01-01", ImmutableArray<TvEpisodeMetadata>.Empty, "s1")),
                null),
            SeasonsByNumber =
            {
                [1] = new TvSeasonMetadata(
                    1,
                    "Season 1",
                    null,
                    null,
                    "2026-01-01",
                    ImmutableArray.Create(
                        new TvEpisodeMetadata(1, "Ep 1", null, 45, "2026-01-01", 8.0, null, "e1"),
                        new TvEpisodeMetadata(2, "Ep 2", null, 45, "2026-01-08", 8.1, null, "e2")),
                    "s1"),
            },
        };

        var matching = new MetadataMatchingService(_factory, provider, clock: () => t1);
        await matching.RefreshTvShowMetadataAsync(showId, fetchEpisodes: true);

        int originalEp1Id;
        int originalEp2Id;
        using (var uow = _factory.Begin())
        {
            var eps = uow.TvEpisodes.ListByShow(showId);
            Assert.Equal(2, eps.Count);
            originalEp1Id = eps.Single(e => e.Number == 1).Id;
            originalEp2Id = eps.Single(e => e.Number == 2).Id;
        }

        AssertForeignKeysClean();
        var personalRepo = new PersonalLibraryRepository(_connectionString);
        personalRepo.AddEpisodeWatchEvent(originalEp1Id, t1, t1);

        // Episode 3 airs; refresh again.
        provider.SeasonsByNumber[1] = new TvSeasonMetadata(
            1,
            "Season 1",
            null,
            null,
            "2026-01-01",
            ImmutableArray.Create(
                new TvEpisodeMetadata(1, "Ep 1", null, 45, "2026-01-01", 8.0, null, "e1"),
                new TvEpisodeMetadata(2, "Ep 2", null, 45, "2026-01-08", 8.1, null, "e2"),
                new TvEpisodeMetadata(3, "Ep 3", "New episode", 50, "2026-01-15", 8.5, null, "e3")),
            "s1");

        var matchingLater = new MetadataMatchingService(_factory, provider, clock: () => t2);
        await matchingLater.RefreshTvShowMetadataAsync(showId, fetchEpisodes: true);

        using (var uow = _factory.Begin())
        {
            var eps = uow.TvEpisodes.ListByShow(showId);
            Assert.Equal(3, eps.Count);
            Assert.Equal(originalEp1Id, eps.Single(e => e.Number == 1).Id);
            Assert.Equal(originalEp2Id, eps.Single(e => e.Number == 2).Id);
            var ep3 = eps.Single(e => e.Number == 3);
            Assert.True(ep3.Id > 0);
            Assert.Equal("Ep 3", ep3.Title);
        }

        var watchedIds = personalRepo.GetWatchedEpisodeIds(showId);
        Assert.Contains(originalEp1Id, watchedIds);
        Assert.DoesNotContain(originalEp2Id, watchedIds);
    }

    [Fact]
    public async Task LocalShowWithMediaFile_RefreshMetadata_DoesNotCreateUnownedEpisodes()
    {
        var now = new DateTimeOffset(2026, 12, 22, 18, 0, 0, TimeSpan.Zero);
        int showId;
        using (var uow = _factory.Begin())
        {
            var show = uow.TvShows.Create(
                new TvShowCatalogData("TMDB", "7777", "Local Show", metadataStatus: MetadataStatus.Pending),
                now);
            var season = uow.TvSeasons.Create(show.Id, 1, null, null, now);
            var ep1 = uow.TvEpisodes.Create(season.Id, 1, null, null, null, null, now);
            var mediaFile = uow.MediaFiles.Add(
                new VerifiedMediaFileFacts(Path.Combine(Path.GetTempPath(), "Local.Show.S01E01.mkv"), 1024, ".mkv", null, null, null, now));
            uow.TvEpisodes.LinkMediaFile(ep1.Id, mediaFile.Id, now);
            showId = show.Id;
            uow.Commit();
        }

        var provider = new StubTvMetadataProvider
        {
            Show = new TvShowMetadata(
                "TMDB",
                "7777",
                "Local Show",
                null,
                2024,
                "Overview",
                ImmutableArray.Create("Drama"),
                7.9,
                "/p.jpg",
                null,
                ImmutableArray.Create(new TvSeasonMetadata(1, "Season 1", null, null, "2024-01-01", ImmutableArray<TvEpisodeMetadata>.Empty, "s1")),
                null),
            SeasonsByNumber =
            {
                [1] = new TvSeasonMetadata(
                    1,
                    "Season 1",
                    null,
                    null,
                    "2024-01-01",
                    ImmutableArray.Create(
                        new TvEpisodeMetadata(1, "Pilot", null, 42, "2024-01-01", 8.0, null, "e1"),
                        new TvEpisodeMetadata(2, "Unowned Ep 2", null, 44, "2024-01-08", 8.1, null, "e2"),
                        new TvEpisodeMetadata(3, "Unowned Ep 3", null, 46, "2024-01-15", 8.2, null, "e3")),
                    "s1"),
            },
        };

        var matching = new MetadataMatchingService(_factory, provider, clock: () => now);
        await matching.RefreshTvShowMetadataAsync(showId, fetchEpisodes: true);

        using var check = _factory.Begin();
        var eps = check.TvEpisodes.ListByShow(showId);
        var only = Assert.Single(eps);
        Assert.Equal(1, only.Number);
        Assert.Equal("Pilot", only.Title);
    }

    private void AssertForeignKeysClean()
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON; PRAGMA foreign_key_check;";
        using var reader = pragma.ExecuteReader();
        Assert.False(reader.Read(), "Expected zero foreign key violations.");
    }

    private sealed class StubTvMetadataProvider : IMetadataProvider
    {
        public string ProviderName => "TMDB";
        public bool IsConfigured => true;
        public TvShowMetadata? Show { get; set; }
        public Dictionary<int, TvSeasonMetadata?> SeasonsByNumber { get; } = [];

        public IReadOnlyList<MovieCandidate> Search(MovieSearchQuery query) => Array.Empty<MovieCandidate>();
        public MovieMetadata? GetMovie(string externalId) => null;

        public Task<TvShowMetadata?> GetTvShowAsync(string externalId, CancellationToken ct = default) =>
            Task.FromResult(Show);

        public Task<TvSeasonMetadata?> GetTvSeasonAsync(string showExternalId, int seasonNumber, CancellationToken ct = default) =>
            Task.FromResult(SeasonsByNumber.GetValueOrDefault(seasonNumber));
    }
}
