using System;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Dto;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Shows;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class TvEpisodeGapDetectorTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 4, 20, 0, TimeSpan.Zero);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"tbdmovies_tv_gaps_{Guid.NewGuid():N}");
    private readonly string _connectionString;

    public TvEpisodeGapDetectorTests()
    {
        Directory.CreateDirectory(_directory);
        var databasePath = Path.Combine(_directory, "tv_gaps.db");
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
    public void FindMissingEpisodesInSeason_ContiguousSeason_ReturnsEmpty()
    {
        var missing = TvEpisodeGapDetector.FindMissingEpisodesInSeason(1, new[] { 1, 2, 3 });

        Assert.Empty(missing);
        Assert.Equal(string.Empty, TvEpisodeGapDetector.FormatMissingEpisodes(missing));
    }

    [Fact]
    public void FindMissingEpisodesInSeason_SingleMiddleGap_ReturnsMissingAndFormatsSingleEpisode()
    {
        var missing = TvEpisodeGapDetector.FindMissingEpisodesInSeason(1, new[] { 1, 2, 4 });

        Assert.Equal(new[] { 3 }, missing.ToArray());
        Assert.Equal("E03", TvEpisodeGapDetector.FormatMissingEpisodes(missing));
    }

    [Fact]
    public void FindMissingEpisodesInSeason_LeadingGap_ReturnsEpisodeOneAndFormatsE01()
    {
        var missing = TvEpisodeGapDetector.FindMissingEpisodesInSeason(2, new[] { 2, 3 });

        Assert.Equal(new[] { 1 }, missing.ToArray());
        Assert.Equal("E01", TvEpisodeGapDetector.FormatMissingEpisodes(missing));
    }

    [Fact]
    public void FindMissingEpisodesInSeason_MultipleRanges_ReturnsAllMissingAndFormatsCompactRanges()
    {
        var missing = TvEpisodeGapDetector.FindMissingEpisodesInSeason(1, new[] { 1, 5, 6, 9 });

        Assert.Equal(new[] { 2, 3, 4, 7, 8 }, missing.ToArray());
        Assert.Equal("E02\u2013E04, E07\u2013E08", TvEpisodeGapDetector.FormatMissingEpisodes(missing));
    }

    [Fact]
    public void FormatMissingEpisodes_MixesRangeAndSingleNumber_AndDeduplicatesUnsortedInput()
    {
        var formatted = TvEpisodeGapDetector.FormatMissingEpisodes(new[] { 7, 4, 2, 3, 4, 0, -1 });

        Assert.Equal("E02\u2013E04, E07", formatted);
    }

    [Fact]
    public void FindMissingEpisodesInSeason_SeasonZeroSpecials_IsIgnored()
    {
        var missing = TvEpisodeGapDetector.FindMissingEpisodesInSeason(0, new[] { 1, 5 });

        Assert.Empty(missing);
    }

    [Fact]
    public void FindGapsForShow_IgnoresMissingAndNoFileEpisodes_AndSkipsSpecialsAndContiguousSeasons()
    {
        var details = new TvShowDetails(
            Id: 42,
            Title: "Signal Show",
            OriginalTitle: null,
            Year: 2024,
            Overview: null,
            Genres: Array.Empty<string>(),
            PosterReference: null,
            Seasons: new[]
            {
                // Season 0 Specials with gaps: must be ignored.
                new TvSeasonDetails(
                    Id: 100,
                    Number: 0,
                    Title: "Specials",
                    Episodes: new[]
                    {
                        new TvEpisodeDetails(1, 1, "Special 1", null, EpisodeAvailability.Present, Array.Empty<MediaFile>()),
                        new TvEpisodeDetails(2, 5, "Special 5", null, EpisodeAvailability.Present, Array.Empty<MediaFile>()),
                    }),
                // Season 2 placed out of order to verify ordering by season number.
                // E01 Present, E02 Missing (must NOT count as present!), E03 Present, E04 NoFile (ignored), E05 Missing (ignored, so maxLocal is 3).
                new TvSeasonDetails(
                    Id: 102,
                    Number: 2,
                    Title: "Season 2",
                    Episodes: new[]
                    {
                        new TvEpisodeDetails(11, 1, "S2E1", null, EpisodeAvailability.Present, Array.Empty<MediaFile>()),
                        new TvEpisodeDetails(12, 2, "S2E2", null, EpisodeAvailability.Missing, Array.Empty<MediaFile>()),
                        new TvEpisodeDetails(13, 3, "S2E3", null, EpisodeAvailability.Present, Array.Empty<MediaFile>()),
                        new TvEpisodeDetails(14, 4, "S2E4", null, EpisodeAvailability.NoFile, Array.Empty<MediaFile>()),
                        new TvEpisodeDetails(15, 5, "S2E5", null, EpisodeAvailability.Missing, Array.Empty<MediaFile>()),
                    }),
                // Season 1 contiguous present episodes: must NOT appear in gaps.
                new TvSeasonDetails(
                    Id: 101,
                    Number: 1,
                    Title: "Season 1",
                    Episodes: new[]
                    {
                        new TvEpisodeDetails(21, 1, "S1E1", null, EpisodeAvailability.Present, Array.Empty<MediaFile>()),
                        new TvEpisodeDetails(22, 2, "S1E2", null, EpisodeAvailability.Present, Array.Empty<MediaFile>()),
                    }),
                // Season 3 has only Missing episodes: must NOT appear in gaps.
                new TvSeasonDetails(
                    Id: 103,
                    Number: 3,
                    Title: "Season 3",
                    Episodes: new[]
                    {
                        new TvEpisodeDetails(31, 2, "S3E2", null, EpisodeAvailability.Missing, Array.Empty<MediaFile>()),
                    }),
            });

        var gaps = TvEpisodeGapDetector.FindGapsForShow(details);

        Assert.Single(gaps);
        Assert.DoesNotContain(gaps, g => g.SeasonNumber == 0);
        Assert.DoesNotContain(gaps, g => g.SeasonNumber == 1);
        Assert.DoesNotContain(gaps, g => g.SeasonNumber == 3);

        var season2Gap = gaps[0];
        Assert.Equal(42, season2Gap.ShowId);
        Assert.Equal("Signal Show", season2Gap.ShowTitle);
        Assert.Equal(2, season2Gap.SeasonNumber);
        Assert.Equal(3, season2Gap.HighestLocalEpisodeNumber);
        Assert.Equal(new[] { 2 }, season2Gap.MissingEpisodeNumbers.ToArray());
    }

    [Fact]
    public void SqliteEndToEnd_ListPresentLocalEpisodeNumbers_UnitOfWorkForwarding_AndListMissingEpisodeGaps()
    {
        int alphaShowId;
        int betaShowId;
        int gammaShowId;
        int contiguousShowId;

        using (var unit = new CatalogUnitOfWork(_connectionString))
        {
            // Seed shows out of alphabetical order; lowercase "beta Show" tests case-insensitive ordering.
            // "Zebra Original" gets a custom display title "Alpha Custom" to verify COALESCE(NULLIF(TRIM(custom_display_title), ''), title).
            var gammaShow = unit.TvShows.Create(new TvShowCatalogData(null, null, "Gamma Show"), Now);
            var betaShow = unit.TvShows.Create(new TvShowCatalogData(null, null, "beta Show"), Now);
            var alphaShow = unit.TvShows.Create(new TvShowCatalogData(null, null, "Zebra Original"), Now);
            unit.TvShows.SetCustomDisplayTitle(alphaShow.Id, "Alpha Custom");
            var contiguousShow = unit.TvShows.Create(new TvShowCatalogData(null, null, "Complete Show"), Now);

            alphaShowId = alphaShow.Id;
            betaShowId = betaShow.Id;
            gammaShowId = gammaShow.Id;
            contiguousShowId = contiguousShow.Id;

            // Alpha Custom:
            // - Season 0 (Specials) E01 & E05 PRESENT -> must be excluded by SQL query.
            // - Season 1: E01 PRESENT (2 files -> DISTINCT deduplicates), E02 MISSING (excluded), E04 PRESENT -> missing [2, 3].
            var alphaS0 = unit.TvSeasons.Create(alphaShow.Id, 0, "Specials", null, Now);
            LinkPresentFile(unit, unit.TvEpisodes.Create(alphaS0.Id, 1, "Sp1", null, null, null, Now).Id, "alpha_s00e01.mkv");
            LinkPresentFile(unit, unit.TvEpisodes.Create(alphaS0.Id, 5, "Sp5", null, null, null, Now).Id, "alpha_s00e05.mkv");

            var alphaS1 = unit.TvSeasons.Create(alphaShow.Id, 1, null, null, Now);
            var alphaS1E1 = unit.TvEpisodes.Create(alphaS1.Id, 1, "Pilot", null, null, null, Now);
            LinkPresentFile(unit, alphaS1E1.Id, "alpha_s01e01_1080p.mkv");
            LinkPresentFile(unit, alphaS1E1.Id, "alpha_s01e01_2160p.mkv");

            var alphaS1E2 = unit.TvEpisodes.Create(alphaS1.Id, 2, "Missing Ep", null, null, null, Now);
            LinkMissingFile(unit, alphaS1E2.Id, "alpha_s01e02_missing.mkv");

            var alphaS1E4 = unit.TvEpisodes.Create(alphaS1.Id, 4, "Ep 4", null, null, null, Now);
            LinkPresentFile(unit, alphaS1E4.Id, "alpha_s01e04.mkv");

            // beta Show:
            // - Season 2 seeded before Season 1 to verify deterministic season ordering.
            // - Season 2: E02 & E03 PRESENT -> leading gap [1].
            // - Season 1: E01 & E02 PRESENT -> contiguous (no gap).
            var betaS2 = unit.TvSeasons.Create(betaShow.Id, 2, null, null, Now);
            LinkPresentFile(unit, unit.TvEpisodes.Create(betaS2.Id, 2, "S2E2", null, null, null, Now).Id, "beta_s02e02.mkv");
            LinkPresentFile(unit, unit.TvEpisodes.Create(betaS2.Id, 3, "S2E3", null, null, null, Now).Id, "beta_s02e03.mkv");

            var betaS1 = unit.TvSeasons.Create(betaShow.Id, 1, null, null, Now);
            LinkPresentFile(unit, unit.TvEpisodes.Create(betaS1.Id, 1, "S1E1", null, null, null, Now).Id, "beta_s01e01.mkv");
            LinkPresentFile(unit, unit.TvEpisodes.Create(betaS1.Id, 2, "S1E2", null, null, null, Now).Id, "beta_s01e02.mkv");

            // Gamma Show:
            // - Season 1: E01, E05, E06, E09 PRESENT -> gaps [2, 3, 4, 7, 8].
            // - Season 1 E10 has only a MISSING file -> must NOT raise maxLocal above 9.
            var gammaS1 = unit.TvSeasons.Create(gammaShow.Id, 1, null, null, Now);
            LinkPresentFile(unit, unit.TvEpisodes.Create(gammaS1.Id, 1, "G1", null, null, null, Now).Id, "gamma_s01e01.mkv");
            LinkPresentFile(unit, unit.TvEpisodes.Create(gammaS1.Id, 5, "G5", null, null, null, Now).Id, "gamma_s01e05.mkv");
            LinkPresentFile(unit, unit.TvEpisodes.Create(gammaS1.Id, 6, "G6", null, null, null, Now).Id, "gamma_s01e06.mkv");
            LinkPresentFile(unit, unit.TvEpisodes.Create(gammaS1.Id, 9, "G9", null, null, null, Now).Id, "gamma_s01e09.mkv");
            LinkMissingFile(unit, unit.TvEpisodes.Create(gammaS1.Id, 10, "G10", null, null, null, Now).Id, "gamma_s01e10_missing.mkv");

            // Complete Show:
            // - Season 1: E01, E02, E03 PRESENT -> no gaps, must not appear in gap output.
            var completeS1 = unit.TvSeasons.Create(contiguousShow.Id, 1, null, null, Now);
            LinkPresentFile(unit, unit.TvEpisodes.Create(completeS1.Id, 1, "C1", null, null, null, Now).Id, "complete_s01e01.mkv");
            LinkPresentFile(unit, unit.TvEpisodes.Create(completeS1.Id, 2, "C2", null, null, null, Now).Id, "complete_s01e02.mkv");
            LinkPresentFile(unit, unit.TvEpisodes.Create(completeS1.Id, 3, "C3", null, null, null, Now).Id, "complete_s01e03.mkv");

            unit.Commit();
        }

        // 1. Direct TvEpisodeRepository.ListPresentLocalEpisodeNumbers() check with PRAGMA foreign_keys = ON.
        using (var connection = Open())
        {
            var repo = new TvEpisodeRepository(connection);
            var rows = repo.ListPresentLocalEpisodeNumbers();

            // Specials (season 0) and MISSING files must be excluded; duplicate files on Alpha S01E01 must collapse to 1 row.
            Assert.DoesNotContain(rows, r => r.SeasonNumber == 0);
            Assert.DoesNotContain(rows, r => r.ShowId == alphaShowId && r.EpisodeNumber == 2);
            Assert.DoesNotContain(rows, r => r.ShowId == gammaShowId && r.EpisodeNumber == 10);
            Assert.Equal(1, rows.Count(r => r.ShowId == alphaShowId && r.SeasonNumber == 1 && r.EpisodeNumber == 1));

            var expectedRows = new[]
            {
                new LocalEpisodeNumberRow(alphaShowId, "Alpha Custom", 1, 1),
                new LocalEpisodeNumberRow(alphaShowId, "Alpha Custom", 1, 4),
                new LocalEpisodeNumberRow(betaShowId, "beta Show", 1, 1),
                new LocalEpisodeNumberRow(betaShowId, "beta Show", 1, 2),
                new LocalEpisodeNumberRow(betaShowId, "beta Show", 2, 2),
                new LocalEpisodeNumberRow(betaShowId, "beta Show", 2, 3),
                new LocalEpisodeNumberRow(contiguousShowId, "Complete Show", 1, 1),
                new LocalEpisodeNumberRow(contiguousShowId, "Complete Show", 1, 2),
                new LocalEpisodeNumberRow(contiguousShowId, "Complete Show", 1, 3),
                new LocalEpisodeNumberRow(gammaShowId, "Gamma Show", 1, 1),
                new LocalEpisodeNumberRow(gammaShowId, "Gamma Show", 1, 5),
                new LocalEpisodeNumberRow(gammaShowId, "Gamma Show", 1, 6),
                new LocalEpisodeNumberRow(gammaShowId, "Gamma Show", 1, 9),
            };
            Assert.Equal(expectedRows, rows.ToArray());
        }

        // 2. UnitOfWorkTvEpisodeRepository forwarding + TvLibraryService.ListMissingEpisodeGaps().
        var factory = new CatalogUnitOfWorkFactory(_connectionString);
        var adapter = new UnitOfWorkTvEpisodeRepository(factory);

        var forwardedRows = adapter.ListPresentLocalEpisodeNumbers();
        Assert.Equal(13, forwardedRows.Count);

        var service = new TvLibraryService(
            new UnitOfWorkTvShowRepository(factory),
            new UnitOfWorkTvSeasonRepository(factory),
            adapter);

        var gaps = service.ListMissingEpisodeGaps();

        Assert.Equal(3, gaps.Count);
        Assert.DoesNotContain(gaps, g => g.ShowId == contiguousShowId);
        Assert.DoesNotContain(gaps, g => g.ShowId == betaShowId && g.SeasonNumber == 1);
        Assert.DoesNotContain(gaps, g => g.SeasonNumber == 0);

        Assert.Equal(alphaShowId, gaps[0].ShowId);
        Assert.Equal("Alpha Custom", gaps[0].ShowTitle);
        Assert.Equal(1, gaps[0].SeasonNumber);
        Assert.Equal(4, gaps[0].HighestLocalEpisodeNumber);
        Assert.Equal(new[] { 2, 3 }, gaps[0].MissingEpisodeNumbers.ToArray());
        Assert.Equal("E02\u2013E03", TvEpisodeGapDetector.FormatMissingEpisodes(gaps[0].MissingEpisodeNumbers));

        Assert.Equal(betaShowId, gaps[1].ShowId);
        Assert.Equal("beta Show", gaps[1].ShowTitle);
        Assert.Equal(2, gaps[1].SeasonNumber);
        Assert.Equal(3, gaps[1].HighestLocalEpisodeNumber);
        Assert.Equal(new[] { 1 }, gaps[1].MissingEpisodeNumbers.ToArray());
        Assert.Equal("E01", TvEpisodeGapDetector.FormatMissingEpisodes(gaps[1].MissingEpisodeNumbers));

        Assert.Equal(gammaShowId, gaps[2].ShowId);
        Assert.Equal("Gamma Show", gaps[2].ShowTitle);
        Assert.Equal(1, gaps[2].SeasonNumber);
        Assert.Equal(9, gaps[2].HighestLocalEpisodeNumber);
        Assert.Equal(new[] { 2, 3, 4, 7, 8 }, gaps[2].MissingEpisodeNumbers.ToArray());
        Assert.Equal("E02\u2013E04, E07\u2013E08", TvEpisodeGapDetector.FormatMissingEpisodes(gaps[2].MissingEpisodeNumbers));
    }

    private void LinkPresentFile(CatalogUnitOfWork unit, int episodeId, string fileName)
    {
        var file = unit.MediaFiles.Add(Facts(fileName));
        unit.TvEpisodes.LinkMediaFile(episodeId, file.Id, Now);
    }

    private void LinkMissingFile(CatalogUnitOfWork unit, int episodeId, string fileName)
    {
        var file = unit.MediaFiles.Add(Facts(fileName));
        unit.TvEpisodes.LinkMediaFile(episodeId, file.Id, Now);
        unit.MediaFiles.MarkMissing(file.Id, Now);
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
