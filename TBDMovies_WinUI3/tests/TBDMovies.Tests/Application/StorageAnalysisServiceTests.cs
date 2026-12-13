using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Dto;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Shows;
using TBDMovies.Domain.Metadata;
using TBDMovies.Infrastructure.Persistence;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class StorageAnalysisServiceTests
{
    [Theory]
    [InlineData(0L, "0 B")]
    [InlineData(-50L, "0 B")]
    [InlineData(512L, "512 B")]
    [InlineData(1024L, "1 KB")]
    [InlineData(1536L, "1.5 KB")]
    [InlineData(1048576L, "1 MB")]
    [InlineData(2684354560L, "2.5 GB")]
    [InlineData(1099511627776L, "1 TB")]
    public void FormatBytes_FormatsHumanReadableInvariantCulture(long bytes, string expected)
    {
        Assert.Equal(expected, StorageAnalysisService.FormatBytes(bytes));
    }

    [Fact]
    public void BuildStorageAnalysis_AggregatesMoviesTvBucketsDrivesTop10AndDeduplicatesReclaimableBytes()
    {
        var rows = new List<MediaFileStorageRow>
        {
            // Duplicate MediaFileId 1 should be deduplicated
            MakeMovieRow(1, @"C:\Movies\Alpha.mkv", 10_000_000_000L, "2160p", true, 101, "Alpha", "tmdb", "tt1"),
            MakeMovieRow(1, @"C:\Movies\Alpha.mkv", 10_000_000_000L, "2160p", true, 101, "Alpha", "tmdb", "tt1"),
            MakeMovieRow(2, @"C:\Movies\Alpha.1080p.mkv", 4_000_000_000L, "1080p", true, 101, "Alpha", "tmdb", "tt1"),

            // Multi-episode TV show across D:\ and UNC share (total 12 GB -> largest item!)
            MakeEpisodeRow(3, @"D:\Shows\Epic\S01E01.mkv", 6_000_000_000L, "4K", true, 201, "Epic Show", 1, 1),
            MakeEpisodeRow(4, @"\\NAS\Media\Shows\Epic\S01E02.mkv", 6_000_000_000L, "1080p", true, 201, "Epic Show", 1, 2),

            // 720p, SD, and Other resolution rows + additional movies to exceed Top 10
            MakeMovieRow(5, @"D:\Movies\Beta.mkv", 2_000_000_000L, "720p", true, 102, "Beta"),
            MakeMovieRow(6, @"D:\Movies\Gamma.mkv", 1_000_000_000L, "480p", true, 103, "Gamma"),
            MakeMovieRow(7, @"relative/path/Delta.mkv", 500_000_000L, null, true, 104, "Delta"),
            MakeMovieRow(8, @"D:\Movies\M5.mkv", 900_000_000L, "1080p", true, 105, "M5"),
            MakeMovieRow(9, @"D:\Movies\M6.mkv", 800_000_000L, "1080p", true, 106, "M6"),
            MakeMovieRow(10, @"D:\Movies\M7.mkv", 700_000_000L, "1080p", true, 107, "M7"),
            MakeMovieRow(11, @"D:\Movies\M8.mkv", 600_000_000L, "1080p", true, 108, "M8"),
            MakeMovieRow(12, @"D:\Movies\M9.mkv", 400_000_000L, "1080p", true, 109, "M9"),
            MakeMovieRow(13, @"D:\Movies\M10.mkv", 300_000_000L, "1080p", true, 110, "M10"),
            MakeMovieRow(14, @"D:\Movies\M11.mkv", 200_000_000L, "1080p", true, 111, "M11"),
            MakeMovieRow(15, @"D:\Movies\M12.mkv", 100_000_000L, "1080p", true, 112, "M12")
        };

        // Two overlapping duplicate groups referencing the exact same non-recommended file path
        var overlapPath = @"C:\Movies\Alpha.1080p.mkv";
        var extraPath = @"D:\Movies\Beta.mkv";
        var duplicateGroups = new[]
        {
            new DuplicateGroup(
                DuplicateGroupKind.MultiFileMovie,
                101,
                "Alpha",
                14_000_000_000L,
                4_000_000_000L,
                new[]
                {
                    new DuplicateFileCandidate(1, @"C:\Movies\Alpha.mkv", 10_000_000_000L, "2160p", null, null, true, true),
                    new DuplicateFileCandidate(2, overlapPath, 4_000_000_000L, "1080p", null, null, false, true)
                }),
            new DuplicateGroup(
                DuplicateGroupKind.ExactBinaryMatch,
                101,
                "Alpha",
                8_000_000_000L,
                6_000_000_000L,
                new[]
                {
                    new DuplicateFileCandidate(1, @"C:\Movies\Alpha.mkv", 2_000_000_000L, "2160p", null, null, true, true),
                    new DuplicateFileCandidate(2, overlapPath.ToLowerInvariant(), 4_000_000_000L, "1080p", null, null, false, true),
                    new DuplicateFileCandidate(5, extraPath, 2_000_000_000L, "720p", null, null, false, true)
                })
        };

        var summary = StorageAnalysisService.BuildStorageAnalysis(rows, duplicateGroups);

        // Movies: 10+4+2+1+0.5+0.9+0.8+0.7+0.6+0.4+0.3+0.2+0.1 = 21.5 GB (13 files)
        // TV: 6+6 = 12 GB (2 files)
        // Total: 33.5 GB (15 files)
        Assert.Equal(33_500_000_000L, summary.TotalBytes);
        Assert.Equal(21_500_000_000L, summary.MoviesBytes);
        Assert.Equal(12_000_000_000L, summary.TvBytes);
        Assert.Equal(15, summary.TotalFileCount);
        Assert.Equal(13, summary.MovieFileCount);
        Assert.Equal(2, summary.TvFileCount);

        // Reclaimable bytes must NOT double-count overlapPath: 4 GB + 2 GB = 6 GB, 2 extra files, 2 groups.
        Assert.Equal(6_000_000_000L, summary.ReclaimableDuplicateBytes);
        Assert.Equal(2, summary.DuplicateGroupCount);
        Assert.Equal(2, summary.DuplicateExtraFileCount);

        // Resolution buckets ordered by TotalBytes desc: 4K (16 GB) > 1080p (14 GB) > 720p (2 GB) > SD (1 GB) > Other (0.5 GB)
        Assert.Equal(new[] { "4K", "1080p", "720p", "SD", "Other" }, summary.ResolutionBreakdown.Select(b => b.Key).ToArray());
        Assert.Equal(16_000_000_000L, summary.ResolutionBreakdown[0].TotalBytes);
        Assert.Equal(Math.Round(16_000_000_000L * 100.0 / 33_500_000_000L, 1), summary.ResolutionBreakdown[0].Percent);

        // Drive breakdown: C:\ (14 GB), D:\ (13 GB), \\NAS\MEDIA (6 GB), Other (0.5 GB)
        Assert.Equal(new[] { @"C:\", @"D:\", @"\\NAS\MEDIA", "Other" }, summary.DriveBreakdown.Select(b => b.Key).ToArray());

        // Top 10 largest items: Alpha (Movie, 14 GB, 2 files), Epic Show (Show, 12 GB, 2 files), Beta (2 GB)...
        Assert.Equal(10, summary.LargestItems.Count);
        Assert.Equal("Movie", summary.LargestItems[0].Kind);
        Assert.Equal("Alpha", summary.LargestItems[0].Title);
        Assert.Equal(14_000_000_000L, summary.LargestItems[0].TotalBytes);
        Assert.Equal(2, summary.LargestItems[0].FileCount);

        Assert.Equal("Show", summary.LargestItems[1].Kind);
        Assert.Equal("Epic Show", summary.LargestItems[1].Title);
        Assert.Equal(12_000_000_000L, summary.LargestItems[1].TotalBytes);
        Assert.Equal(2, summary.LargestItems[1].FileCount);

        // M11 and M12 should be excluded from Top 10
        Assert.DoesNotContain(summary.LargestItems, item => item.Title is "M11" or "M12");
    }

    [Fact]
    public void FindLibraryDuplicates_DetectsAllThreeKindsAndAppliesSmartKeepRanking()
    {
        var rows = new[]
        {
            // MultiFileMovie: 1080p present, 4K missing, 720p present -> missing 4K is excluded; 1080p present wins over 720p present
            MakeMovieRow(1, @"C:\Movies\Dune.720p.mkv", 2_000_000_000L, "720p", true, 10, "Dune", "tmdb", "438631"),
            MakeMovieRow(2, @"C:\Movies\Dune.4K.mkv", 20_000_000_000L, "2160p", false, 10, "Dune", "tmdb", "438631"),
            MakeMovieRow(3, @"C:\Movies\Dune.1080p.mkv", 5_000_000_000L, "1080p", true, 10, "Dune", "tmdb", "438631"),

            // MultiFileEpisode: same (ShowId, S01, E02), 4K vs 1080p both present -> 4K wins
            MakeEpisodeRow(4, @"D:\TV\Severance\S01E02.1080p.mkv", 3_000_000_000L, "1080p", true, 50, "Severance", 1, 2),
            MakeEpisodeRow(5, @"D:\TV\Severance\S01E02.4K.mkv", 7_000_000_000L, "4K", true, 50, "Severance", 1, 2),
            // Different episode of same show must NOT be grouped
            MakeEpisodeRow(6, @"D:\TV\Severance\S01E03.1080p.mkv", 3_000_000_000L, "1080p", true, 50, "Severance", 1, 3),

            // SameExternalIdMovie: two distinct MovieIds (20 & 21) with same provider/externalId (case-insensitive)
            // Same resolution 1080p, both present -> larger size wins
            MakeMovieRow(7, @"C:\Movies\Matrix.Small.mkv", 4_000_000_000L, "1080p", true, 20, "The Matrix", "TMDB", "603"),
            MakeMovieRow(8, @"D:\Movies\Matrix.Remux.mkv", 18_000_000_000L, "1080p", true, 21, "The Matrix", "tmdb", "603"),

            // Unique movie must NOT appear in any duplicate group
            MakeMovieRow(9, @"C:\Movies\Solo.mkv", 1_500_000_000L, "1080p", true, 30, "Solo Movie", "tmdb", "999")
        };

        var groups = StorageAnalysisService.FindLibraryDuplicates(rows);

        Assert.Equal(3, groups.Count);
        Assert.DoesNotContain(groups, g => g.PrimaryItemId == 30);

        // Ordered by ReclaimableBytes desc: The Matrix (4 GB) > Severance S01E02 (3 GB) > Dune (2 GB; missing 4K excluded)
        Assert.Equal(DuplicateGroupKind.SameExternalIdMovie, groups[0].Kind);
        Assert.Equal("The Matrix", groups[0].Title);
        Assert.Equal(22_000_000_000L, groups[0].TotalBytes);
        Assert.Equal(4_000_000_000L, groups[0].ReclaimableBytes);
        Assert.Equal(8, groups[0].Files.Single(f => f.IsRecommendedToKeep).MediaFileId);

        Assert.Equal(DuplicateGroupKind.MultiFileEpisode, groups[1].Kind);
        Assert.Equal("Severance · S01E02", groups[1].Title);
        Assert.Equal(10_000_000_000L, groups[1].TotalBytes);
        Assert.Equal(3_000_000_000L, groups[1].ReclaimableBytes);
        Assert.Equal(5, groups[1].Files.Single(f => f.IsRecommendedToKeep).MediaFileId);

        Assert.Equal(DuplicateGroupKind.MultiFileMovie, groups[2].Kind);
        Assert.Equal("Dune", groups[2].Title);
        Assert.Equal(7_000_000_000L, groups[2].TotalBytes);
        Assert.Equal(2_000_000_000L, groups[2].ReclaimableBytes);
        Assert.Equal(2, groups[2].Files.Count);
        Assert.All(groups[2].Files, f => Assert.True(f.IsPresent));
        Assert.DoesNotContain(groups[2].Files, f => f.MediaFileId == 2);
        Assert.Single(groups[2].Files, f => f.IsRecommendedToKeep);
        Assert.Equal(3, groups[2].Files.Single(f => f.IsRecommendedToKeep).MediaFileId);
    }

    [Fact]
    public void FindLibraryDuplicates_ExcludesMissingAndOfflineFiles_WhileBuildStorageAnalysisKeepsFullTotals()
    {
        var rows = new[]
        {
            // 1 present + 1 missing on same movie => NOT a duplicate
            MakeMovieRow(1, @"C:\Movies\Arrival.1080p.mkv", 4_000_000_000L, "1080p", true, 100, "Arrival", "tmdb", "329865"),
            MakeMovieRow(2, @"E:\OldDrive\Arrival.720p.mkv", 1_500_000_000L, "720p", false, 100, "Arrival", "tmdb", "329865"),

            // 2 missing files on same movie (offline remote drive) => NOT a duplicate
            MakeMovieRow(3, @"Z:\Movies\Interstellar.4K.mkv", 25_000_000_000L, "2160p", false, 101, "Interstellar", "tmdb", "157336"),
            MakeMovieRow(4, @"Z:\Movies\Interstellar.1080p.mkv", 8_000_000_000L, "1080p", false, 101, "Interstellar", "tmdb", "157336"),

            // 1 present + 1 missing on same episode => NOT a duplicate
            MakeEpisodeRow(5, @"D:\TV\Andor\S01E01.1080p.mkv", 3_000_000_000L, "1080p", true, 200, "Andor", 1, 1),
            MakeEpisodeRow(6, @"Z:\TV\Andor\S01E01.720p.mkv", 1_000_000_000L, "720p", false, 200, "Andor", 1, 1),

            // 2 distinct MovieIds sharing external ID, but one is missing => NOT a duplicate
            MakeMovieRow(7, @"C:\Movies\BladeRunner.mkv", 6_000_000_000L, "1080p", true, 102, "Blade Runner", "tmdb", "78"),
            MakeMovieRow(8, @"Z:\Movies\BladeRunner.4K.mkv", 20_000_000_000L, "2160p", false, 103, "Blade Runner", "tmdb", "78"),

            // 2 present + 1 missing on same movie => duplicate group with ONLY the 2 present files
            MakeMovieRow(9, @"C:\Movies\Tenet.1080p.mkv", 5_000_000_000L, "1080p", true, 104, "Tenet", "tmdb", "577922"),
            MakeMovieRow(10, @"C:\Movies\Tenet.720p.mkv", 2_000_000_000L, "720p", true, 104, "Tenet", "tmdb", "577922"),
            MakeMovieRow(11, @"Z:\Movies\Tenet.4K.mkv", 22_000_000_000L, "2160p", false, 104, "Tenet", "tmdb", "577922")
        };

        var groups = StorageAnalysisService.FindLibraryDuplicates(rows);

        var group = Assert.Single(groups);
        Assert.Equal(DuplicateGroupKind.MultiFileMovie, group.Kind);
        Assert.Equal(104, group.PrimaryItemId);
        Assert.Equal("Tenet", group.Title);
        Assert.Equal(2, group.Files.Count);
        Assert.All(group.Files, f => Assert.True(f.IsPresent));
        Assert.DoesNotContain(group.Files, f => f.MediaFileId == 11);
        Assert.Equal(7_000_000_000L, group.TotalBytes);
        Assert.Equal(2_000_000_000L, group.ReclaimableBytes);
        Assert.Equal(9, group.Files.Single(f => f.IsRecommendedToKeep).MediaFileId);

        // BuildStorageAnalysis still counts ALL registered files (present + offline/missing) in totals,
        // while duplicate metrics reflect ONLY real present duplicates.
        var summary = StorageAnalysisService.BuildStorageAnalysis(rows, groups);
        Assert.Equal(97_500_000_000L, summary.TotalBytes);
        Assert.Equal(93_500_000_000L, summary.MoviesBytes);
        Assert.Equal(4_000_000_000L, summary.TvBytes);
        Assert.Equal(11, summary.TotalFileCount);
        Assert.Equal(1, summary.DuplicateGroupCount);
        Assert.Equal(1, summary.DuplicateExtraFileCount);
        Assert.Equal(2_000_000_000L, summary.ReclaimableDuplicateBytes);
        Assert.Contains(summary.DriveBreakdown, d => d.Key == @"Z:\");
    }

    [Fact]
    public void FindLibraryDuplicates_OnlyMissingOrSinglePresentPerItem_ReturnsEmptyAndZeroReclaimableBytes()
    {
        var rows = new[]
        {
            // 1 present + 1 missing on same movie
            MakeMovieRow(1, @"C:\Movies\Heat.1080p.mkv", 4_000_000_000L, "1080p", true, 301, "Heat", "tmdb", "949"),
            MakeMovieRow(2, @"E:\Stale\Heat.720p.mkv", 1_500_000_000L, "720p", false, 301, "Heat", "tmdb", "949"),

            // 2 missing files on same movie (offline drive)
            MakeMovieRow(3, @"Z:\Movies\Drive.4K.mkv", 18_000_000_000L, "2160p", false, 302, "Drive", "tmdb", "64690"),
            MakeMovieRow(4, @"Z:\Movies\Drive.1080p.mkv", 5_000_000_000L, "1080p", false, 302, "Drive", "tmdb", "64690")
        };

        var groups = StorageAnalysisService.FindLibraryDuplicates(rows);
        Assert.Empty(groups);

        var summary = StorageAnalysisService.BuildStorageAnalysis(rows, groups);
        Assert.Equal(0, summary.DuplicateGroupCount);
        Assert.Equal(0, summary.DuplicateExtraFileCount);
        Assert.Equal(0L, summary.ReclaimableDuplicateBytes);
        Assert.Equal(28_500_000_000L, summary.TotalBytes);
        Assert.Equal(4, summary.TotalFileCount);
    }

    [Fact]
    public async Task FindExactBinaryDuplicatesAsync_DetectsExactCopiesRejectsMiddleDiffAndRespectsCancellation()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"tbd_storage_bin_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var subDir = Path.Combine(tempDir, "nested");
        Directory.CreateDirectory(subDir);

        try
        {
            // Create >192 KB payload (256 KB) to exercise partial 3-chunk SHA-256 (first + middle + last 64 KB)
            var baseBytes = new byte[256 * 1024];
            new Random(42).NextBytes(baseBytes);

            var copyA = Path.Combine(tempDir, "movie_original.mkv");
            var copyB = Path.Combine(subDir, "movie_copy_longer_name.mkv");
            var diffMiddle = Path.Combine(tempDir, "movie_same_size_diff_middle.mkv");
            var uniqueFile = Path.Combine(tempDir, "unique.mp4");
            var nonVideoCopyA = Path.Combine(tempDir, "notes1.txt");
            var nonVideoCopyB = Path.Combine(tempDir, "notes2.txt");

            await File.WriteAllBytesAsync(copyA, baseBytes);
            await File.WriteAllBytesAsync(copyB, baseBytes);

            var alteredBytes = (byte[])baseBytes.Clone();
            alteredBytes[128 * 1024] ^= 0xFF; // flip byte in middle 64 KB window
            await File.WriteAllBytesAsync(diffMiddle, alteredBytes);

            var uniqueBytes = new byte[200 * 1024];
            new Random(99).NextBytes(uniqueBytes);
            await File.WriteAllBytesAsync(uniqueFile, uniqueBytes);

            await File.WriteAllBytesAsync(nonVideoCopyA, baseBytes);
            await File.WriteAllBytesAsync(nonVideoCopyB, baseBytes);

            // Register copyB (even though its path is longer) to verify registered > unregistered ranking
            var registeredRow = MakeMovieRow(77, copyB, baseBytes.Length, "1080p", true, 500, "Registered Movie");
            var registeredByPath = new Dictionary<string, MediaFileStorageRow>(StringComparer.OrdinalIgnoreCase)
            {
                [Path.GetFullPath(copyB).ToUpperInvariant()] = registeredRow
            };

            var groups = await StorageAnalysisService.FindExactBinaryDuplicatesAsync(
                new[] { tempDir },
                registeredByPath);

            var group = Assert.Single(groups);
            Assert.Equal(DuplicateGroupKind.ExactBinaryMatch, group.Kind);
            Assert.Equal(500, group.PrimaryItemId);
            Assert.Equal("Registered Movie", group.Title);
            Assert.Equal(baseBytes.Length * 2L, group.TotalBytes);
            Assert.Equal(baseBytes.Length, group.ReclaimableBytes);
            Assert.Equal(2, group.Files.Count);

            // Registered copyB must be recommended to keep; diffMiddle, uniqueFile, and .txt files must NOT be included
            var keep = Assert.Single(group.Files, f => f.IsRecommendedToKeep);
            Assert.Equal(Path.GetFullPath(copyB), keep.FilePath);
            Assert.Equal(77, keep.MediaFileId);
            Assert.DoesNotContain(group.Files, f => f.FilePath.EndsWith("movie_same_size_diff_middle.mkv", StringComparison.OrdinalIgnoreCase));

            // Cancellation must be honored
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => StorageAnalysisService.FindExactBinaryDuplicatesAsync(new[] { tempDir }, registeredByPath, cts.Token));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void StorageAnalysisRepository_ReadAllAndRemoveDeletedMediaFiles_CascadesEpisodesAndKeepsParents()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"tbd_storage_repo_{Guid.NewGuid():N}.db");
        var connStr = $"Data Source={dbPath}";
        var rootDir = Path.Combine(Path.GetTempPath(), $"tbd_storage_files_{Guid.NewGuid():N}");

        try
        {
            new DatabaseMigrator(connStr).Migrate();
            var now = DateTimeOffset.UtcNow;

            var moviePathKeep = Path.GetFullPath(Path.Combine(rootDir, "Inception.4K.mkv"));
            var moviePathDelete = Path.GetFullPath(Path.Combine(rootDir, "Inception.720p.mkv"));
            var epPathDelete = Path.GetFullPath(Path.Combine(rootDir, "Dark.S01E01.720p.mkv"));
            var epPathKeep = Path.GetFullPath(Path.Combine(rootDir, "Dark.S01E01.1080p.mkv"));

            int movieId;
            int showId;
            int epId;

            using (var connection = SqliteConnections.Open(connStr))
            {
                var movieRepo = new MovieRepository(connection);
                var mediaRepo = new MediaFileRepository(connection);
                var showRepo = new TvShowRepository(connection);
                var seasonRepo = new TvSeasonRepository(connection);
                var epRepo = new TvEpisodeRepository(connection);

                var movie = movieRepo.Create(new MovieCatalogData(
                    provider: "tmdb",
                    externalId: "27205",
                    title: "Inception",
                    originalTitle: null,
                    year: 2010,
                    overview: null,
                    genres: ImmutableArray.Create("Sci-Fi"),
                    runtimeMinutes: 148,
                    rating: null,
                    posterReference: null,
                    metadataStatus: MetadataStatus.Ready), now);
                movieRepo.SetCustomDisplayTitle(movie.Id, "Inception (Custom)");
                movieId = movie.Id;

                mediaRepo.Add(new VerifiedMediaFileFacts(moviePathKeep, 15_000_000_000L, ".mkv", "2160p", "HEVC", "BluRay", now), movie.Id);
                mediaRepo.Add(new VerifiedMediaFileFacts(moviePathDelete, 2_000_000_000L, ".mkv", "720p", "H264", "WEB-DL", now), movie.Id);

                var show = showRepo.Create(new TvShowCatalogData(
                    provider: "tmdb",
                    externalId: "70523",
                    title: "Dark",
                    year: 2017,
                    genres: ImmutableArray.Create("Sci-Fi")), now);
                showRepo.SetCustomDisplayTitle(show.Id, "Dark (DE)");
                showId = show.Id;

                var season = seasonRepo.Create(show.Id, 1, "Season 1", null, now);
                var episode = epRepo.Create(season.Id, 1, "Secrets", null, 52, null, now);
                epId = episode.Id;

                var epFileKeep = mediaRepo.Add(new VerifiedMediaFileFacts(epPathKeep, 3_500_000_000L, ".mkv", "1080p", "H264", "WEB-DL", now));
                var epFileDel = mediaRepo.Add(new VerifiedMediaFileFacts(epPathDelete, 1_200_000_000L, ".mkv", "720p", "H264", "WEB-DL", now));
                epRepo.LinkMediaFile(episode.Id, epFileKeep.Id, now);
                epRepo.LinkMediaFile(episode.Id, epFileDel.Id, now);
            }

            var repo = new StorageAnalysisRepository(connStr);
            var rows = repo.ReadAllMediaFileRows();

            Assert.Equal(4, rows.Count);
            Assert.Contains(rows, r => r.MovieId == movieId && r.MovieTitle == "Inception (Custom)" && r.FileSizeBytes == 15_000_000_000L);
            Assert.Contains(rows, r => r.ShowId == showId && r.ShowTitle == "Dark (DE)" && r.SeasonNumber == 1 && r.EpisodeNumber == 1 && r.FileSizeBytes == 3_500_000_000L);

            var deleted = repo.RemoveDeletedMediaFiles(new[] { moviePathDelete, epPathDelete });
            Assert.Equal(2, deleted);

            var remaining = repo.ReadAllMediaFileRows();
            Assert.Equal(2, remaining.Count);
            Assert.DoesNotContain(remaining, r => r.FilePath == moviePathDelete || r.FilePath == epPathDelete);

            // Verify episode_media_files cascaded AND parent movies/tv_shows/tv_episodes remain intact
            using (var verifyConn = SqliteConnections.Open(connStr))
            {
                using var cmd = verifyConn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM movies WHERE id = $id;";
                cmd.Parameters.AddWithValue("$id", movieId);
                Assert.Equal(1L, (long)cmd.ExecuteScalar()!);

                cmd.CommandText = "SELECT COUNT(*) FROM tv_shows WHERE id = $id;";
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("$id", showId);
                Assert.Equal(1L, (long)cmd.ExecuteScalar()!);

                cmd.CommandText = "SELECT COUNT(*) FROM episode_media_files WHERE episode_id = $id;";
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("$id", epId);
                Assert.Equal(1L, (long)cmd.ExecuteScalar()!);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }
        }
    }

    [Fact]
    public void StorageAnalysisRepository_RemoveDeletedMediaFiles_SkipsFilesWithNonTerminalFileOperationsAndDeletesSafeRows()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"tbd_storage_pending_op_{Guid.NewGuid():N}.db");
        var connStr = $"Data Source={dbPath}";
        var rootDir = Path.Combine(Path.GetTempPath(), $"tbd_storage_pending_files_{Guid.NewGuid():N}");

        try
        {
            new DatabaseMigrator(connStr).Migrate();
            var now = DateTimeOffset.UtcNow;

            var activeOpPath = Path.GetFullPath(Path.Combine(rootDir, "ActiveRecovery.mkv"));
            var committedOpPath = Path.GetFullPath(Path.Combine(rootDir, "CommittedDone.mkv"));
            var cleanPath = Path.GetFullPath(Path.Combine(rootDir, "CleanDelete.mkv"));

            int activeMediaFileId;

            using (var connection = SqliteConnections.Open(connStr))
            {
                var mediaRepo = new MediaFileRepository(connection);
                var activeFile = mediaRepo.Add(new VerifiedMediaFileFacts(activeOpPath, 4_000_000_000L, ".mkv", "1080p", "HEVC", "WEB-DL", now));
                var committedFile = mediaRepo.Add(new VerifiedMediaFileFacts(committedOpPath, 2_000_000_000L, ".mkv", "720p", "H264", "WEB-DL", now));
                mediaRepo.Add(new VerifiedMediaFileFacts(cleanPath, 1_500_000_000L, ".mkv", "720p", "H264", "WEB-DL", now));
                activeMediaFileId = activeFile.Id;

                using var insertActiveOp = connection.CreateCommand();
                insertActiveOp.CommandText = """
                    INSERT INTO file_operations (
                        id, operation_type, source_path, destination_path, state,
                        media_file_id, created_at, updated_at
                    ) VALUES (
                        'op-recovery-1', 'MOVE', $src, $dst, 'RECOVERY_REQUIRED',
                        $mediaFileId, $ts, $ts
                    );
                    """;
                insertActiveOp.Parameters.AddWithValue("$src", activeOpPath);
                insertActiveOp.Parameters.AddWithValue("$dst", Path.Combine(rootDir, "Moved", "ActiveRecovery.mkv"));
                insertActiveOp.Parameters.AddWithValue("$mediaFileId", activeFile.Id);
                insertActiveOp.Parameters.AddWithValue("$ts", now.ToString("O"));
                insertActiveOp.ExecuteNonQuery();

                using var insertCommittedOp = connection.CreateCommand();
                insertCommittedOp.CommandText = """
                    INSERT INTO file_operations (
                        id, operation_type, source_path, destination_path, state,
                        media_file_id, created_at, updated_at
                    ) VALUES (
                        'op-committed-1', 'RENAME', $src, $dst, 'COMMITTED',
                        $mediaFileId, $ts, $ts
                    );
                    """;
                insertCommittedOp.Parameters.AddWithValue("$src", Path.Combine(rootDir, "OldName.mkv"));
                insertCommittedOp.Parameters.AddWithValue("$dst", committedOpPath);
                insertCommittedOp.Parameters.AddWithValue("$mediaFileId", committedFile.Id);
                insertCommittedOp.Parameters.AddWithValue("$ts", now.ToString("O"));
                insertCommittedOp.ExecuteNonQuery();
            }

            var repo = new StorageAnalysisRepository(connStr);
            var deleted = repo.RemoveDeletedMediaFiles(new[] { activeOpPath, committedOpPath, cleanPath });

            Assert.Equal(2, deleted);

            var remaining = repo.ReadAllMediaFileRows();
            var surviving = Assert.Single(remaining);
            Assert.Equal(activeMediaFileId, surviving.MediaFileId);
            Assert.Equal(activeOpPath, surviving.FilePath);
            Assert.DoesNotContain(remaining, r => r.FilePath == committedOpPath || r.FilePath == cleanPath);

            // Verify crash-recovery reference on file_operations remains intact
            using (var verifyConn = SqliteConnections.Open(connStr))
            {
                using var cmd = verifyConn.CreateCommand();
                cmd.CommandText = "SELECT media_file_id FROM file_operations WHERE id = 'op-recovery-1';";
                Assert.Equal((long)activeMediaFileId, (long)cmd.ExecuteScalar()!);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }
        }
    }

    private static MediaFileStorageRow MakeMovieRow(
        int mediaFileId,
        string path,
        long sizeBytes,
        string? resolution,
        bool isPresent,
        int movieId,
        string movieTitle,
        string? provider = null,
        string? externalId = null)
    {
        return new MediaFileStorageRow(
            MediaFileId: mediaFileId,
            FilePath: path,
            PathKey: path.ToUpperInvariant(),
            FileSizeBytes: sizeBytes,
            Resolution: resolution,
            Codec: "HEVC",
            Source: "WEB-DL",
            IsPresent: isPresent,
            MovieId: movieId,
            MovieTitle: movieTitle,
            MovieProvider: provider,
            MovieExternalId: externalId,
            ShowId: null,
            ShowTitle: null,
            SeasonNumber: null,
            EpisodeNumber: null);
    }

    private static MediaFileStorageRow MakeEpisodeRow(
        int mediaFileId,
        string path,
        long sizeBytes,
        string? resolution,
        bool isPresent,
        int showId,
        string showTitle,
        int seasonNumber,
        int episodeNumber)
    {
        return new MediaFileStorageRow(
            MediaFileId: mediaFileId,
            FilePath: path,
            PathKey: path.ToUpperInvariant(),
            FileSizeBytes: sizeBytes,
            Resolution: resolution,
            Codec: "H264",
            Source: "WEB-DL",
            IsPresent: isPresent,
            MovieId: null,
            MovieTitle: null,
            MovieProvider: null,
            MovieExternalId: null,
            ShowId: showId,
            ShowTitle: showTitle,
            SeasonNumber: seasonNumber,
            EpisodeNumber: episodeNumber);
    }
}
