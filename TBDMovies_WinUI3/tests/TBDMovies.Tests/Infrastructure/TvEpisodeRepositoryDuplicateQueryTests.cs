using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Shows;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Xunit;

namespace TBDMovies.Tests.Infrastructure;

public sealed class TvEpisodeRepositoryDuplicateQueryTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 17, 30, 0, TimeSpan.Zero);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"tbdmovies_tv_dup_{Guid.NewGuid():N}");
    private readonly string _connectionString;

    public TvEpisodeRepositoryDuplicateQueryTests()
    {
        Directory.CreateDirectory(_directory);
        var databasePath = Path.Combine(_directory, "tv_duplicates.db");
        _connectionString = $"Data Source={databasePath}";
        new DatabaseMigrator(_connectionString).Migrate();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void ListDuplicateEpisodeFiles_ReturnsEmpty_WhenCatalogHasNoEpisodesOrOnlyZeroAndOneFileEpisodes()
    {
        using (var connection = Open())
        {
            var repo = new TvEpisodeRepository(connection);
            Assert.Empty(repo.ListDuplicateEpisodeFiles());
        }

        using (var unit = new CatalogUnitOfWork(_connectionString))
        {
            var show = unit.TvShows.Create(new TvShowCatalogData(null, null, "Solo Show"), Now);
            var season = unit.TvSeasons.Create(show.Id, 1, null, null, Now);
            _ = unit.TvEpisodes.Create(season.Id, 1, "Zero Files", null, null, null, Now);
            var epWithOneFile = unit.TvEpisodes.Create(season.Id, 2, "One File", null, null, null, Now);
            var file = unit.MediaFiles.Add(Facts("solo_s01e02.mkv"));
            unit.TvEpisodes.LinkMediaFile(epWithOneFile.Id, file.Id, Now);
            unit.Commit();
        }

        using (var connection = Open())
        {
            var repo = new TvEpisodeRepository(connection);
            var result = repo.ListDuplicateEpisodeFiles();
            Assert.Empty(result);
        }
    }

    [Fact]
    public void ListDuplicateEpisodeFiles_FiltersToTwoOrMoreFiles_AndOrdersDeterministically()
    {
        int alphaShowId;
        int betaShowId;
        int gammaShowId;

        string alphaPath1;
        string alphaPath2;
        string alphaPath3;
        string betaS1E2Path1;
        string betaS1E2Path2;
        string betaS1E10Path1;
        string betaS1E10Path2;
        string betaS2E1Path1;
        string betaS2E1Path2;
        string gammaS1E2Path1;
        string gammaS1E2Path2;

        using (var unit = new CatalogUnitOfWork(_connectionString))
        {
            // Seed out of sorted order; lowercase "beta Show" tests COLLATE NOCASE between "Alpha Show" and "Gamma Show".
            var gammaShow = unit.TvShows.Create(new TvShowCatalogData(null, null, "Gamma Show"), Now);
            var betaShow = unit.TvShows.Create(new TvShowCatalogData(null, null, "beta Show"), Now);
            var alphaShow = unit.TvShows.Create(new TvShowCatalogData(null, null, "Alpha Show"), Now);
            var singleOnlyShow = unit.TvShows.Create(new TvShowCatalogData(null, null, "Delta Single Only"), Now);

            alphaShowId = alphaShow.Id;
            betaShowId = betaShow.Id;
            gammaShowId = gammaShow.Id;

            // Single-only show: 0-file and 1-file episodes must never appear.
            var singleSeason = unit.TvSeasons.Create(singleOnlyShow.Id, 1, null, null, Now);
            _ = unit.TvEpisodes.Create(singleSeason.Id, 1, "No File", null, null, null, Now);
            var singleEp = unit.TvEpisodes.Create(singleSeason.Id, 2, "Single File", null, null, null, Now);
            var singleFile = unit.MediaFiles.Add(Facts("delta_s01e02.mkv"));
            unit.TvEpisodes.LinkMediaFile(singleEp.Id, singleFile.Id, Now);

            // Alpha Show S01E01: 3 files whose names are NOT alphabetical so we verify ORDER BY f.id.
            var alphaSeason1 = unit.TvSeasons.Create(alphaShow.Id, 1, null, null, Now);
            var alphaEp1 = unit.TvEpisodes.Create(alphaSeason1.Id, 1, "Pilot", null, null, null, Now);
            var alphaF1 = unit.MediaFiles.Add(Facts("z_alpha_s01e01_1080p.mkv"));
            var alphaF2 = unit.MediaFiles.Add(Facts("a_alpha_s01e01_720p.mkv"));
            var alphaF3 = unit.MediaFiles.Add(Facts("m_alpha_s01e01_2160p.mkv"));
            unit.TvEpisodes.LinkMediaFile(alphaEp1.Id, alphaF1.Id, Now);
            unit.TvEpisodes.LinkMediaFile(alphaEp1.Id, alphaF2.Id, Now);
            unit.TvEpisodes.LinkMediaFile(alphaEp1.Id, alphaF3.Id, Now);
            alphaPath1 = alphaF1.CurrentPath;
            alphaPath2 = alphaF2.CurrentPath;
            alphaPath3 = alphaF3.CurrentPath;

            // beta Show: S02E01, S01E10, S01E02 (tests season ordering and numeric episode ordering 2 < 10).
            var betaSeason2 = unit.TvSeasons.Create(betaShow.Id, 2, null, null, Now);
            var betaS2E1 = unit.TvEpisodes.Create(betaSeason2.Id, 1, "S2 Premiere", null, null, null, Now);
            var bS2F1 = unit.MediaFiles.Add(Facts("beta_s02e01_copy1.mkv"));
            var bS2F2 = unit.MediaFiles.Add(Facts("beta_s02e01_copy2.mkv"));
            unit.TvEpisodes.LinkMediaFile(betaS2E1.Id, bS2F1.Id, Now);
            unit.TvEpisodes.LinkMediaFile(betaS2E1.Id, bS2F2.Id, Now);
            betaS2E1Path1 = bS2F1.CurrentPath;
            betaS2E1Path2 = bS2F2.CurrentPath;

            var betaSeason1 = unit.TvSeasons.Create(betaShow.Id, 1, null, null, Now);
            var betaS1E10 = unit.TvEpisodes.Create(betaSeason1.Id, 10, "Episode Ten", null, null, null, Now);
            var bS1E10F1 = unit.MediaFiles.Add(Facts("beta_s01e10_copy1.mkv"));
            var bS1E10F2 = unit.MediaFiles.Add(Facts("beta_s01e10_copy2.mkv"));
            unit.TvEpisodes.LinkMediaFile(betaS1E10.Id, bS1E10F1.Id, Now);
            unit.TvEpisodes.LinkMediaFile(betaS1E10.Id, bS1E10F2.Id, Now);
            betaS1E10Path1 = bS1E10F1.CurrentPath;
            betaS1E10Path2 = bS1E10F2.CurrentPath;

            var betaS1E2 = unit.TvEpisodes.Create(betaSeason1.Id, 2, "Episode Two", null, null, null, Now);
            var bS1E2F1 = unit.MediaFiles.Add(Facts("beta_s01e02_copy1.mkv"));
            var bS1E2F2 = unit.MediaFiles.Add(Facts("beta_s01e02_copy2.mkv"));
            unit.TvEpisodes.LinkMediaFile(betaS1E2.Id, bS1E2F1.Id, Now);
            unit.TvEpisodes.LinkMediaFile(betaS1E2.Id, bS1E2F2.Id, Now);
            betaS1E2Path1 = bS1E2F1.CurrentPath;
            betaS1E2Path2 = bS1E2F2.CurrentPath;

            // Gamma Show: S01E01 has 1 file (excluded), S01E02 has 2 files (included).
            var gammaSeason1 = unit.TvSeasons.Create(gammaShow.Id, 1, null, null, Now);
            var gammaS1E1 = unit.TvEpisodes.Create(gammaSeason1.Id, 1, "Single", null, null, null, Now);
            var gS1E1F1 = unit.MediaFiles.Add(Facts("gamma_s01e01_only.mkv"));
            unit.TvEpisodes.LinkMediaFile(gammaS1E1.Id, gS1E1F1.Id, Now);

            var gammaS1E2 = unit.TvEpisodes.Create(gammaSeason1.Id, 2, "Duplicate", null, null, null, Now);
            var gS1E2F1 = unit.MediaFiles.Add(Facts("gamma_s01e02_copy1.mkv"));
            var gS1E2F2 = unit.MediaFiles.Add(Facts("gamma_s01e02_copy2.mkv"));
            unit.TvEpisodes.LinkMediaFile(gammaS1E2.Id, gS1E2F1.Id, Now);
            unit.TvEpisodes.LinkMediaFile(gammaS1E2.Id, gS1E2F2.Id, Now);
            gammaS1E2Path1 = gS1E2F1.CurrentPath;
            gammaS1E2Path2 = gS1E2F2.CurrentPath;

            unit.Commit();
        }

        using var connection = Open();
        var repo = new TvEpisodeRepository(connection);
        var groups = repo.ListDuplicateEpisodeFiles();

        Assert.Equal(5, groups.Count);
        Assert.DoesNotContain(groups, g => g.ShowTitle == "Delta Single Only");
        Assert.DoesNotContain(groups, g => g.ShowId == gammaShowId && g.EpisodeNumber == 1);

        Assert.Equal(alphaShowId, groups[0].ShowId);
        Assert.Equal("Alpha Show", groups[0].ShowTitle);
        Assert.Equal(1, groups[0].SeasonNumber);
        Assert.Equal(1, groups[0].EpisodeNumber);
        Assert.Equal(new[] { alphaPath1, alphaPath2, alphaPath3 }, groups[0].FilePaths.ToArray());

        Assert.Equal(betaShowId, groups[1].ShowId);
        Assert.Equal("beta Show", groups[1].ShowTitle);
        Assert.Equal(1, groups[1].SeasonNumber);
        Assert.Equal(2, groups[1].EpisodeNumber);
        Assert.Equal(new[] { betaS1E2Path1, betaS1E2Path2 }, groups[1].FilePaths.ToArray());

        Assert.Equal(betaShowId, groups[2].ShowId);
        Assert.Equal("beta Show", groups[2].ShowTitle);
        Assert.Equal(1, groups[2].SeasonNumber);
        Assert.Equal(10, groups[2].EpisodeNumber);
        Assert.Equal(new[] { betaS1E10Path1, betaS1E10Path2 }, groups[2].FilePaths.ToArray());

        Assert.Equal(betaShowId, groups[3].ShowId);
        Assert.Equal("beta Show", groups[3].ShowTitle);
        Assert.Equal(2, groups[3].SeasonNumber);
        Assert.Equal(1, groups[3].EpisodeNumber);
        Assert.Equal(new[] { betaS2E1Path1, betaS2E1Path2 }, groups[3].FilePaths.ToArray());

        Assert.Equal(gammaShowId, groups[4].ShowId);
        Assert.Equal("Gamma Show", groups[4].ShowTitle);
        Assert.Equal(1, groups[4].SeasonNumber);
        Assert.Equal(2, groups[4].EpisodeNumber);
        Assert.Equal(new[] { gammaS1E2Path1, gammaS1E2Path2 }, groups[4].FilePaths.ToArray());

        // Verify TvLibraryService delegates cleanly to ITvEpisodeRepository.ListDuplicateEpisodeFiles().
        var service = new TvLibraryService(
            new TvShowRepository(connection),
            new TvSeasonRepository(connection),
            repo);
        var viaService = service.ListDuplicateEpisodeFiles();
        Assert.Equal(groups.Count, viaService.Count);
        for (var i = 0; i < groups.Count; i++)
        {
            Assert.Equal(groups[i].ShowId, viaService[i].ShowId);
            Assert.Equal(groups[i].ShowTitle, viaService[i].ShowTitle);
            Assert.Equal(groups[i].SeasonNumber, viaService[i].SeasonNumber);
            Assert.Equal(groups[i].EpisodeNumber, viaService[i].EpisodeNumber);
            Assert.Equal(groups[i].FilePaths.ToArray(), viaService[i].FilePaths.ToArray());
        }
    }

    [Fact]
    public void ListDuplicateEpisodeFiles_RespectsCustomDisplayTitle_AndUpdatesWhenUnlinked()
    {
        int showAId;
        int showBId;
        int fileToUnlinkId;
        int secondFileId;
        string remainingPath1;
        string remainingPath2;

        using (var unit = new CatalogUnitOfWork(_connectionString))
        {
            var showA = unit.TvShows.Create(new TvShowCatalogData(null, null, "Zebra Original"), Now);
            var showB = unit.TvShows.Create(new TvShowCatalogData(null, null, "Middle Show"), Now);
            unit.TvShows.SetCustomDisplayTitle(showA.Id, "aardvark Custom");
            showAId = showA.Id;
            showBId = showB.Id;

            var seasonA = unit.TvSeasons.Create(showA.Id, 1, null, null, Now);
            var epA = unit.TvEpisodes.Create(seasonA.Id, 1, "A1", null, null, null, Now);
            var fA1 = unit.MediaFiles.Add(Facts("a1_one.mkv"));
            var fA2 = unit.MediaFiles.Add(Facts("a1_two.mkv"));
            var fA3 = unit.MediaFiles.Add(Facts("a1_three.mkv"));
            unit.TvEpisodes.LinkMediaFile(epA.Id, fA1.Id, Now);
            unit.TvEpisodes.LinkMediaFile(epA.Id, fA2.Id, Now);
            unit.TvEpisodes.LinkMediaFile(epA.Id, fA3.Id, Now);
            fileToUnlinkId = fA2.Id;
            remainingPath1 = fA1.CurrentPath;
            remainingPath2 = fA3.CurrentPath;

            var seasonB = unit.TvSeasons.Create(showB.Id, 1, null, null, Now);
            var epB = unit.TvEpisodes.Create(seasonB.Id, 1, "B1", null, null, null, Now);
            var fB1 = unit.MediaFiles.Add(Facts("b1_one.mkv"));
            var fB2 = unit.MediaFiles.Add(Facts("b1_two.mkv"));
            unit.TvEpisodes.LinkMediaFile(epB.Id, fB1.Id, Now);
            unit.TvEpisodes.LinkMediaFile(epB.Id, fB2.Id, Now);
            secondFileId = fB2.Id;

            unit.Commit();
        }

        using (var connection = Open())
        {
            var repo = new TvEpisodeRepository(connection);
            var before = repo.ListDuplicateEpisodeFiles();

            Assert.Equal(2, before.Count);
            Assert.Equal(showAId, before[0].ShowId);
            Assert.Equal("aardvark Custom", before[0].ShowTitle);
            Assert.Equal(3, before[0].FilePaths.Count);
            Assert.Equal(showBId, before[1].ShowId);
            Assert.Equal("Middle Show", before[1].ShowTitle);

            // Unlink 1 of 3 on showA (stays duplicate with 2) and 1 of 2 on showB (drops out).
            repo.UnlinkMediaFile(fileToUnlinkId);
            repo.UnlinkMediaFile(secondFileId);

            var after = repo.ListDuplicateEpisodeFiles();
            Assert.Single(after);
            Assert.Equal(showAId, after[0].ShowId);
            Assert.Equal(new[] { remainingPath1, remainingPath2 }, after[0].FilePaths.ToArray());
        }
    }

    [Fact]
    public void UnitOfWorkTvEpisodeRepository_ForwardsListDuplicateEpisodeFiles_ThroughTvLibraryService()
    {
        int showId;
        string path1;
        string path2;

        using (var unit = new CatalogUnitOfWork(_connectionString))
        {
            var show = unit.TvShows.Create(new TvShowCatalogData(null, null, "Adapter Show"), Now);
            showId = show.Id;
            var season = unit.TvSeasons.Create(show.Id, 1, null, null, Now);
            var singleEp = unit.TvEpisodes.Create(season.Id, 1, "Single", null, null, null, Now);
            var dupEp = unit.TvEpisodes.Create(season.Id, 2, "Duplicate", null, null, null, Now);

            var fSingle = unit.MediaFiles.Add(Facts("adapter_s01e01.mkv"));
            var fDup1 = unit.MediaFiles.Add(Facts("adapter_s01e02_1080p.mkv"));
            var fDup2 = unit.MediaFiles.Add(Facts("adapter_s01e02_2160p.mkv"));

            unit.TvEpisodes.LinkMediaFile(singleEp.Id, fSingle.Id, Now);
            unit.TvEpisodes.LinkMediaFile(dupEp.Id, fDup1.Id, Now);
            unit.TvEpisodes.LinkMediaFile(dupEp.Id, fDup2.Id, Now);

            path1 = fDup1.CurrentPath;
            path2 = fDup2.CurrentPath;
            unit.Commit();
        }

        var factory = new CatalogUnitOfWorkFactory(_connectionString);
        var adapter = new UnitOfWorkTvEpisodeRepository(factory);

        var direct = adapter.ListDuplicateEpisodeFiles();
        Assert.Single(direct);
        Assert.Equal(showId, direct[0].ShowId);
        Assert.Equal("Adapter Show", direct[0].ShowTitle);
        Assert.Equal(1, direct[0].SeasonNumber);
        Assert.Equal(2, direct[0].EpisodeNumber);
        Assert.Equal(new[] { path1, path2 }, direct[0].FilePaths.ToArray());

        var service = new TvLibraryService(
            new UnitOfWorkTvShowRepository(factory),
            new UnitOfWorkTvSeasonRepository(factory),
            adapter);
        var viaService = service.ListDuplicateEpisodeFiles();
        Assert.Single(viaService);
        Assert.Equal(direct[0].ShowId, viaService[0].ShowId);
        Assert.Equal(direct[0].FilePaths.ToArray(), viaService[0].FilePaths.ToArray());
    }

    private VerifiedMediaFileFacts Facts(string fileName)
    {
        var path = Path.Combine(_directory, fileName);
        File.WriteAllText(path, "media");
        return new VerifiedMediaFileFacts(path, new FileInfo(path).Length, Path.GetExtension(path), null, null, null, Now);
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_keys = ON;";
        command.ExecuteNonQuery();
        return connection;
    }
}
