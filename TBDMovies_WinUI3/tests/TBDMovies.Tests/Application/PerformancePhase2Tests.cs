using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Shows;
using TBDMovies.Domain.Metadata.Contracts;
using TBDMovies.Infrastructure.Metadata.Cache;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class PerformancePhase2Tests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly string _connectionString;
    private readonly CatalogUnitOfWorkFactory _uowFactory;

    public PerformancePhase2Tests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"tbd_perf_p2_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "library.db");
        _connectionString = new SqliteConnectionStringBuilder { DataSource = _dbPath }.ToString();
        new DatabaseMigrator(_connectionString).Migrate();
        _uowFactory = new CatalogUnitOfWorkFactory(_connectionString);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup
        }
    }

    [Fact]
    public void LocalizedMetadataRepository_GetByEntityIds_ReturnsBatchMatchesAndOmitsNonMatching()
    {
        var repo = new LocalizedMetadataRepository(_connectionString);

        repo.UpsertBilingual(
            "episode",
            entityId: 101,
            originalLanguage: "en",
            english: new LocalizedMetadataEntry("Pilot", "Walter starts cooking.", null),
            arabic: new LocalizedMetadataEntry("الحلقة التجريبية", "والتر يبدأ العمل.", null));

        repo.UpsertBilingual(
            "episode",
            entityId: 102,
            originalLanguage: "en",
            english: new LocalizedMetadataEntry("Cat's in the Bag", "English-only overview.", null),
            arabic: null);

        repo.UpsertBilingual(
            "episode",
            entityId: 103,
            originalLanguage: "en",
            english: new LocalizedMetadataEntry("And the Bag's in the River", "Third episode.", null),
            arabic: new LocalizedMetadataEntry("الحلقة الثالثة", "ملخص الثالثة.", null));

        // Same numeric ID but different entity_type must not leak into episode batch query.
        repo.UpsertBilingual(
            "movie",
            entityId: 101,
            originalLanguage: "en",
            english: new LocalizedMetadataEntry("Movie 101", "Movie overview.", null),
            arabic: new LocalizedMetadataEntry("فيلم 101", "ملخص فيلم.", null));

        var arBatch = repo.GetByEntityIds("episode", new[] { 101, 102, 999, 0, -5, 101 }, "ar");

        Assert.Equal(2, arBatch.Count);
        Assert.True(arBatch.TryGetValue(101, out var ep101));
        Assert.Equal("الحلقة التجريبية", ep101!.ActiveTitle);
        Assert.Equal("Pilot", ep101.EnglishTitle);
        Assert.Equal("والتر يبدأ العمل.", ep101.Overview);

        Assert.True(arBatch.TryGetValue(102, out var ep102));
        Assert.Equal("Cat's in the Bag", ep102!.ActiveTitle);
        Assert.Equal("English-only overview.", ep102.Overview);

        Assert.False(arBatch.ContainsKey(103));
        Assert.False(arBatch.ContainsKey(999));

        // English language query returns English active titles for requested IDs only.
        var enBatch = repo.GetByEntityIds("episode", new[] { 101, 103 }, "en");
        Assert.Equal(2, enBatch.Count);
        Assert.Equal("Pilot", enBatch[101].ActiveTitle);
        Assert.Equal("And the Bag's in the River", enBatch[103].ActiveTitle);
        Assert.False(enBatch.ContainsKey(102));

        // Chunking guard: >500 IDs executes across chunks without losing matches in later chunks.
        repo.UpsertBilingual(
            "episode",
            entityId: 1605,
            originalLanguage: "en",
            english: new LocalizedMetadataEntry("Chunk 2 Episode", "Overview 605.", null),
            arabic: new LocalizedMetadataEntry("حلقة الدفعة الثانية", "ملخص 605.", null));

        var largeRequest = new List<int>(520);
        for (var i = 1100; i < 1620; i++)
        {
            largeRequest.Add(i);
        }
        largeRequest.Add(101);

        var chunked = repo.GetByEntityIds("episode", largeRequest, "ar");
        Assert.Equal(2, chunked.Count);
        Assert.Equal("الحلقة التجريبية", chunked[101].ActiveTitle);
        Assert.Equal("حلقة الدفعة الثانية", chunked[1605].ActiveTitle);
        Assert.False(chunked.ContainsKey(1100));

        // Empty or invalid-only requests return empty dictionary.
        Assert.Empty(repo.GetByEntityIds("episode", Array.Empty<int>(), "en"));
        Assert.Empty(repo.GetByEntityIds("episode", new[] { 0, -1 }, "en"));
    }

    [Fact]
    public void PersonalLibraryRepository_ListEpisodePlaybackProgressByShow_ReturnsAccurateResumeAndExcludesOtherShows()
    {
        var now = new DateTimeOffset(2026, 12, 13, 8, 0, 0, TimeSpan.Zero);

        // Enforce PRAGMA foreign_keys = ON on verification connection.
        using (var fkCheck = TestDb.OpenForeignKeysOn(_connectionString))
        {
            using var cmd = fkCheck.CreateCommand();
            cmd.CommandText = "PRAGMA foreign_keys;";
            Assert.Equal(1L, Convert.ToInt64(cmd.ExecuteScalar()));
        }

        int showAId, showBId;
        int epA1Id, epA2Id, epA3TooShortId, epA4CompletedId, epB1Id;
        int fileA1Id, fileA2LowId, fileA2HighId, fileA3Id, fileA4Id, fileB1Id;

        using (var uow = _uowFactory.Begin())
        {
            var showA = uow.TvShows.Create(new TvShowCatalogData("tmdb", "1396", "Breaking Bad"), now);
            var seasonA1 = uow.TvSeasons.Create(showA.Id, 1, "Season 1", null, now);
            var epA1 = uow.TvEpisodes.Create(seasonA1.Id, 1, "Pilot", null, 58, null, now);
            var epA2 = uow.TvEpisodes.Create(seasonA1.Id, 2, "Cat's in the Bag", null, 48, null, now);
            var epA3 = uow.TvEpisodes.Create(seasonA1.Id, 3, "Too Short", null, 48, null, now);
            var epA4 = uow.TvEpisodes.Create(seasonA1.Id, 4, "Completed", null, 48, null, now);

            var showB = uow.TvShows.Create(new TvShowCatalogData("tmdb", "60059", "Better Call Saul"), now);
            var seasonB1 = uow.TvSeasons.Create(showB.Id, 1, "Season 1", null, now);
            var epB1 = uow.TvEpisodes.Create(seasonB1.Id, 1, "Uno", null, 53, null, now);

            var fA1 = uow.MediaFiles.Add(new VerifiedMediaFileFacts(Path.Combine(_tempDir, "bb_s01e01.mkv"), 1024, ".mkv", null, null, null, now));
            var fA2Low = uow.MediaFiles.Add(new VerifiedMediaFileFacts(Path.Combine(_tempDir, "bb_s01e02_low.mkv"), 1024, ".mkv", null, null, null, now));
            var fA2High = uow.MediaFiles.Add(new VerifiedMediaFileFacts(Path.Combine(_tempDir, "bb_s01e02_high.mkv"), 1024, ".mkv", null, null, null, now));
            var fA3 = uow.MediaFiles.Add(new VerifiedMediaFileFacts(Path.Combine(_tempDir, "bb_s01e03.mkv"), 1024, ".mkv", null, null, null, now));
            var fA4 = uow.MediaFiles.Add(new VerifiedMediaFileFacts(Path.Combine(_tempDir, "bb_s01e04.mkv"), 1024, ".mkv", null, null, null, now));
            var fB1 = uow.MediaFiles.Add(new VerifiedMediaFileFacts(Path.Combine(_tempDir, "bcs_s01e01.mkv"), 1024, ".mkv", null, null, null, now));

            uow.TvEpisodes.LinkMediaFile(epA1.Id, fA1.Id, now);
            uow.TvEpisodes.LinkMediaFile(epA2.Id, fA2Low.Id, now);
            uow.TvEpisodes.LinkMediaFile(epA2.Id, fA2High.Id, now);
            uow.TvEpisodes.LinkMediaFile(epA3.Id, fA3.Id, now);
            uow.TvEpisodes.LinkMediaFile(epA4.Id, fA4.Id, now);
            uow.TvEpisodes.LinkMediaFile(epB1.Id, fB1.Id, now);
            uow.Commit();

            showAId = showA.Id;
            showBId = showB.Id;
            epA1Id = epA1.Id;
            epA2Id = epA2.Id;
            epA3TooShortId = epA3.Id;
            epA4CompletedId = epA4.Id;
            epB1Id = epB1.Id;
            fileA1Id = fA1.Id;
            fileA2LowId = fA2Low.Id;
            fileA2HighId = fA2High.Id;
            fileA3Id = fA3.Id;
            fileA4Id = fA4.Id;
            fileB1Id = fB1.Id;
        }

        var personalRepo = new PersonalLibraryRepository(_connectionString);
        personalRepo.SavePlaybackProgress(fileA1Id, 600.0, 2400.0, now);
        personalRepo.SavePlaybackProgress(fileA2LowId, 120.0, 2400.0, now);
        personalRepo.SavePlaybackProgress(fileA2HighId, 900.0, 2400.0, now);
        personalRepo.SavePlaybackProgress(fileA3Id, 5.0, 2400.0, now);       // < 10s threshold -> excluded
        personalRepo.SavePlaybackProgress(fileA4Id, 2000.0, 2400.0, now);    // 83.3% >= 80% threshold -> excluded
        personalRepo.SavePlaybackProgress(fileB1Id, 450.0, 2400.0, now);     // different show -> excluded from Show A

        var progressA = personalRepo.ListEpisodePlaybackProgressByShow(showAId);
        Assert.Equal(2, progressA.Count);
        Assert.Equal(600.0, progressA[epA1Id]);
        Assert.Equal(900.0, progressA[epA2Id]);
        Assert.False(progressA.ContainsKey(epA3TooShortId));
        Assert.False(progressA.ContainsKey(epA4CompletedId));
        Assert.False(progressA.ContainsKey(epB1Id));

        var progressB = personalRepo.ListEpisodePlaybackProgressByShow(showBId);
        Assert.Single(progressB);
        Assert.Equal(450.0, progressB[epB1Id]);
        Assert.False(progressB.ContainsKey(epA1Id));

        Assert.Empty(personalRepo.ListEpisodePlaybackProgressByShow(0));
    }

    [Fact]
    public void PersonalLibraryRepository_IsMovieWatched_And_LibraryService_GetMovieItem_DiscriminateWatchedFromUnwatched()
    {
        var now = new DateTimeOffset(2026, 12, 13, 8, 30, 0, TimeSpan.Zero);
        int watchedId, unwatchedId;

        using (var uow = _uowFactory.Begin())
        {
            var m1 = uow.Movies.Create(new MovieCatalogData(
                "tmdb", "27205", "Inception", null, 2010, null,
                ImmutableArray.Create("Sci-Fi"), 148, 8.4, null, MetadataStatus.Ready), now);
            var m2 = uow.Movies.Create(new MovieCatalogData(
                "tmdb", "157336", "Interstellar", null, 2014, null,
                ImmutableArray.Create("Sci-Fi"), 169, 8.6, null, MetadataStatus.Ready), now);
            uow.Commit();
            watchedId = m1.Id;
            unwatchedId = m2.Id;
        }

        var personalRepo = new PersonalLibraryRepository(_connectionString);
        var watchEvent = personalRepo.AddWatchEvent(watchedId, now, now);

        Assert.True(personalRepo.IsMovieWatched(watchedId));
        Assert.False(personalRepo.IsMovieWatched(unwatchedId));
        Assert.False(personalRepo.IsMovieWatched(0));
        Assert.False(personalRepo.IsMovieWatched(999999));

        var library = new LibraryService(
            new UnitOfWorkMovieRepository(_uowFactory),
            new UnitOfWorkMediaFileRepository(_uowFactory),
            personalRepo);

        Assert.True(library.GetMovieItem(watchedId).Watched);
        Assert.False(library.GetMovieItem(unwatchedId).Watched);

        personalRepo.DeleteWatchEvent(watchEvent.Id);
        Assert.False(personalRepo.IsMovieWatched(watchedId));
        Assert.False(library.GetMovieItem(watchedId).Watched);
    }

    [Fact]
    public async Task DiskPosterCache_GetCachedPosterPath_CachesHitsAndReflectsClearAndPrune()
    {
        var cacheDir = Path.Combine(_tempDir, "posters");
        Directory.CreateDirectory(cacheDir);

        var jpegBytes = CreateValidJpegBytes(1000);
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(jpegBytes)
        });

        using var cache = new DiskPosterCache(cacheDir, new HttpClient(handler));

        // Download populates disk + in-memory index.
        var downloaded = await cache.EnsurePosterCachedAsync("TMDB", "/cached_hit.jpg");
        Assert.NotNull(downloaded);
        Assert.Equal(downloaded, cache.GetCachedPosterPath("TMDB", "/cached_hit.jpg"));

        // Clear removes disk files and clears in-memory index.
        var cleared = cache.Clear();
        Assert.Equal(1, cleared);
        Assert.Null(cache.GetCachedPosterPath("TMDB", "/cached_hit.jpg"));

        // Warm two cached files into the in-memory index, then prune the older one.
        var oldFile = Path.Combine(cacheDir, "tmdb_old_poster.jpg");
        var newFile = Path.Combine(cacheDir, "tmdb_new_poster.jpg");
        await File.WriteAllBytesAsync(oldFile, jpegBytes);
        await File.WriteAllBytesAsync(newFile, jpegBytes);
        File.SetLastWriteTimeUtc(oldFile, DateTime.UtcNow.AddMinutes(-30));
        File.SetLastAccessTimeUtc(oldFile, DateTime.UtcNow.AddMinutes(-30));
        File.SetLastWriteTimeUtc(newFile, DateTime.UtcNow.AddMinutes(-1));
        File.SetLastAccessTimeUtc(newFile, DateTime.UtcNow.AddMinutes(-1));

        Assert.Equal(Path.GetFullPath(oldFile), cache.GetCachedPosterPath("TMDB", "/old_poster.jpg"));
        Assert.Equal(Path.GetFullPath(newFile), cache.GetCachedPosterPath("TMDB", "/new_poster.jpg"));

        // Total = 2000 bytes, max = 1200 bytes (90% watermark = 1080) -> evicts old_poster.jpg only.
        var pruned = cache.PruneToSize(1200);
        Assert.Equal(1, pruned);
        Assert.Null(cache.GetCachedPosterPath("TMDB", "/old_poster.jpg"));
        Assert.Equal(Path.GetFullPath(newFile), cache.GetCachedPosterPath("TMDB", "/new_poster.jpg"));
    }

    private static byte[] CreateValidJpegBytes(int length)
    {
        var bytes = new byte[Math.Max(150, length)];
        bytes[0] = 0xFF;
        bytes[1] = 0xD8;
        bytes[2] = 0xFF;
        bytes[3] = 0xE0;
        return bytes;
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
