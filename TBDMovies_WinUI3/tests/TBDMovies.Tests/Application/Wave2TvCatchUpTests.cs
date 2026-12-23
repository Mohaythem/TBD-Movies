using System;
using System.Linq;
using TBDMovies.Application.Dto;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Shows;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class Wave2TvCatchUpTests
{
    private static TvEpisodeDetails MakeEpisode(
        int id,
        int number,
        bool watched = false,
        EpisodeAvailability availability = EpisodeAvailability.Present) =>
        new(
            Id: id,
            Number: number,
            Title: $"Episode {number}",
            RuntimeMinutes: 45,
            Availability: availability,
            MediaFiles: Array.Empty<MediaFile>(),
            Watched: watched);

    private static TvShowDetails MakeShow(params TvSeasonDetails[] seasons) =>
        new(
            Id: 10,
            Title: "Breaking Bad",
            OriginalTitle: "Breaking Bad",
            Year: 2008,
            Overview: "Test show",
            Genres: new[] { "Drama" },
            PosterReference: null,
            Seasons: seasons);

    [Fact]
    public void GetUnwatchedEpisodesUpTo_AcrossSeasons_ReturnsOnlyPriorAndTargetUnwatchedSkippingSpecials()
    {
        var show = MakeShow(
            new TvSeasonDetails(100, 0, "Specials", new[]
            {
                MakeEpisode(1, 1, watched: false),
                MakeEpisode(2, 2, watched: false),
            }),
            new TvSeasonDetails(101, 1, "Season 1", new[]
            {
                MakeEpisode(11, 1, watched: true),
                MakeEpisode(12, 2, watched: false),
                MakeEpisode(13, 3, watched: false),
            }),
            new TvSeasonDetails(102, 2, "Season 2", new[]
            {
                MakeEpisode(21, 1, watched: false),
                MakeEpisode(22, 2, watched: false),
                MakeEpisode(23, 3, watched: false),
            }));

        var result = TvSeasonFilterHelper.GetUnwatchedEpisodesUpTo(show, targetSeasonNumber: 2, targetEpisodeNumber: 2);

        Assert.Equal(4, result.Count);
        Assert.Equal(new[] { 12, 13, 21, 22 }, result.Select(x => x.EpisodeId).ToArray());
        Assert.DoesNotContain(result, x => x.SeasonNumber == 0);
        Assert.DoesNotContain(result, x => x.EpisodeId == 11);
        Assert.DoesNotContain(result, x => x.EpisodeId == 23);
    }

    [Fact]
    public void GetUnwatchedEpisodesUpTo_TargetIsSeason0_IncludesOnlySpecialsUpToTarget()
    {
        var show = MakeShow(
            new TvSeasonDetails(100, 0, "Specials", new[]
            {
                MakeEpisode(1, 1, watched: false),
                MakeEpisode(2, 2, watched: true),
                MakeEpisode(3, 3, watched: false),
                MakeEpisode(4, 4, watched: false),
            }),
            new TvSeasonDetails(101, 1, "Season 1", new[]
            {
                MakeEpisode(11, 1, watched: false),
                MakeEpisode(12, 2, watched: false),
            }));

        var result = TvSeasonFilterHelper.GetUnwatchedEpisodesUpTo(show, targetSeasonNumber: 0, targetEpisodeNumber: 3);

        Assert.Equal(2, result.Count);
        Assert.Equal(new[] { 1, 3 }, result.Select(x => x.EpisodeId).ToArray());
        Assert.All(result, x => Assert.Equal(0, x.SeasonNumber));
    }

    [Fact]
    public void GetUnwatchedEpisodesUpTo_AllPriorAndTargetWatched_ReturnsEmpty()
    {
        var show = MakeShow(
            new TvSeasonDetails(101, 1, "Season 1", new[]
            {
                MakeEpisode(11, 1, watched: true),
                MakeEpisode(12, 2, watched: true),
                MakeEpisode(13, 3, watched: false),
            }));

        var result = TvSeasonFilterHelper.GetUnwatchedEpisodesUpTo(show, targetSeasonNumber: 1, targetEpisodeNumber: 2);

        Assert.Empty(result);
    }

    [Fact]
    public void GetUnwatchedEpisodesUpTo_TargetWatchedButEarlierUnwatched_ReturnsEarlierUnwatched()
    {
        var show = MakeShow(
            new TvSeasonDetails(101, 1, "Season 1", new[]
            {
                MakeEpisode(11, 1, watched: false),
                MakeEpisode(12, 2, watched: true),
                MakeEpisode(13, 3, watched: false),
            }));

        var result = TvSeasonFilterHelper.GetUnwatchedEpisodesUpTo(show, targetSeasonNumber: 1, targetEpisodeNumber: 2);

        var only = Assert.Single(result);
        Assert.Equal(11, only.EpisodeId);
        Assert.Equal(1, only.SeasonNumber);
        Assert.Equal(1, only.EpisodeNumber);
    }

    [Fact]
    public void GetUnwatchedEpisodesUpTo_SkipsUnpersistedPlaceholdersAndOrdersDeterministically()
    {
        var candidates = new[]
        {
            new CatchUpEpisodeCandidate(22, 2, 2, Watched: false),
            new CatchUpEpisodeCandidate(0, 1, 2, Watched: false),
            new CatchUpEpisodeCandidate(-1, 1, 3, Watched: false),
            new CatchUpEpisodeCandidate(11, 1, 1, Watched: false),
            new CatchUpEpisodeCandidate(11, 1, 1, Watched: false),
            new CatchUpEpisodeCandidate(21, 2, 1, Watched: false),
        };

        var result = TvSeasonFilterHelper.GetUnwatchedEpisodesUpTo(candidates, targetSeasonNumber: 2, targetEpisodeNumber: 2);

        Assert.Equal(new[] { 11, 21, 22 }, result.Select(x => x.EpisodeId).ToArray());
    }

    [Fact]
    public void GetUnwatchedEpisodesUpTo_NullOrInvalidTarget_ReturnsEmpty()
    {
        var show = MakeShow(
            new TvSeasonDetails(101, 1, "Season 1", new[]
            {
                MakeEpisode(11, 1, watched: false),
                MakeEpisode(12, 2, watched: false),
            }));

        Assert.Empty(TvSeasonFilterHelper.GetUnwatchedEpisodesUpTo((TvShowDetails?)null, 1, 2));
        Assert.Empty(TvSeasonFilterHelper.GetUnwatchedEpisodesUpTo(show, targetSeasonNumber: -1, targetEpisodeNumber: 1));
        Assert.Empty(TvSeasonFilterHelper.GetUnwatchedEpisodesUpTo(show, targetSeasonNumber: 1, targetEpisodeNumber: -1));
    }

    [Fact]
    public void AnalyzeSeason_UniformStates_HasMixedStatesIsFalse()
    {
        var allUnwatchedPresent = new TvSeasonDetails(1, 1, "S1", new[]
        {
            MakeEpisode(1, 1, watched: false, EpisodeAvailability.Present),
            MakeEpisode(2, 2, watched: false, EpisodeAvailability.Present),
            MakeEpisode(3, 3, watched: false, EpisodeAvailability.Present),
        });
        var allWatchedPresent = new TvSeasonDetails(2, 2, "S2", new[]
        {
            MakeEpisode(4, 1, watched: true, EpisodeAvailability.Present),
            MakeEpisode(5, 2, watched: true, EpisodeAvailability.Present),
        });
        var allUnwatchedMissing = new TvSeasonDetails(3, 3, "S3", new[]
        {
            MakeEpisode(6, 1, watched: false, EpisodeAvailability.NoFile),
            MakeEpisode(7, 2, watched: false, EpisodeAvailability.Missing),
        });
        var singleEpisode = new TvSeasonDetails(4, 4, "S4", new[]
        {
            MakeEpisode(8, 1, watched: false, EpisodeAvailability.Present),
        });
        var emptySeason = new TvSeasonDetails(5, 5, "S5", Array.Empty<TvEpisodeDetails>());

        Assert.False(TvSeasonFilterHelper.HasMixedStates(allUnwatchedPresent));
        Assert.False(TvSeasonFilterHelper.HasMixedStates(allWatchedPresent));
        Assert.False(TvSeasonFilterHelper.HasMixedStates(allUnwatchedMissing));
        Assert.False(TvSeasonFilterHelper.HasMixedStates(singleEpisode));
        Assert.False(TvSeasonFilterHelper.HasMixedStates(emptySeason));
        Assert.False(TvSeasonFilterHelper.HasMixedStates((TvSeasonDetails?)null));
    }

    [Fact]
    public void AnalyzeSeason_MixedWatchedAndUnwatched_ReturnsMixedTrueWithExactCounts()
    {
        var season = new TvSeasonDetails(1, 1, "S1", new[]
        {
            MakeEpisode(1, 1, watched: true, EpisodeAvailability.Present),
            MakeEpisode(2, 2, watched: false, EpisodeAvailability.Present),
            MakeEpisode(3, 3, watched: false, EpisodeAvailability.Present),
        });

        var summary = TvSeasonFilterHelper.AnalyzeSeason(season);

        Assert.True(summary.HasMixedStates);
        Assert.Equal(3, summary.TotalCount);
        Assert.Equal(2, summary.UnwatchedCount);
        Assert.Equal(0, summary.MissingCount);
    }

    [Fact]
    public void AnalyzeSeason_AllUnwatchedButSomeMissing_ReturnsMixedTrueWithMissingCount()
    {
        var season = new TvSeasonDetails(1, 1, "S1", new[]
        {
            MakeEpisode(1, 1, watched: false, EpisodeAvailability.Present),
            MakeEpisode(2, 2, watched: false, EpisodeAvailability.Missing),
            MakeEpisode(3, 3, watched: false, EpisodeAvailability.NoFile),
        });

        var summary = TvSeasonFilterHelper.AnalyzeSeason(season);

        Assert.True(summary.HasMixedStates);
        Assert.Equal(3, summary.TotalCount);
        Assert.Equal(3, summary.UnwatchedCount);
        Assert.Equal(2, summary.MissingCount);
    }

    [Fact]
    public void FilterEpisodes_FiltersAllUnwatchedAndMissingAccurately()
    {
        var season = new TvSeasonDetails(1, 1, "S1", new[]
        {
            MakeEpisode(1, 1, watched: true, EpisodeAvailability.Present),
            MakeEpisode(2, 2, watched: false, EpisodeAvailability.Present),
            MakeEpisode(3, 3, watched: false, EpisodeAvailability.Missing),
            MakeEpisode(4, 4, watched: true, EpisodeAvailability.NoFile),
        });

        var all = TvSeasonFilterHelper.FilterEpisodes(season, TvSeasonEpisodeFilter.All);
        var unwatched = TvSeasonFilterHelper.FilterEpisodes(season, TvSeasonEpisodeFilter.Unwatched);
        var missing = TvSeasonFilterHelper.FilterEpisodes(season, TvSeasonEpisodeFilter.Missing);

        Assert.Equal(new[] { 1, 2, 3, 4 }, all.Select(e => e.Id).ToArray());
        Assert.Equal(new[] { 2, 3 }, unwatched.Select(e => e.Id).ToArray());
        Assert.Equal(new[] { 3, 4 }, missing.Select(e => e.Id).ToArray());
    }

    [Fact]
    public void FilterEpisodes_GenericProjection_MatchesDisplayRecordPredicates()
    {
        var rows = new[]
        {
            (Id: 1, Watched: true, HasLocalFile: true, IsMissing: false),
            (Id: 2, Watched: false, HasLocalFile: true, IsMissing: false),
            (Id: 3, Watched: false, HasLocalFile: false, IsMissing: true),
            (Id: 4, Watched: true, HasLocalFile: false, IsMissing: false),
        };

        var summary = TvSeasonFilterHelper.AnalyzeSeason(
            rows,
            static r => r.Watched,
            static r => r.IsMissing || !r.HasLocalFile);

        Assert.True(summary.HasMixedStates);
        Assert.Equal(4, summary.TotalCount);
        Assert.Equal(2, summary.UnwatchedCount);
        Assert.Equal(2, summary.MissingCount);

        var unwatched = TvSeasonFilterHelper.FilterEpisodes(
            rows,
            TvSeasonEpisodeFilter.Unwatched,
            static r => r.Watched,
            static r => r.IsMissing || !r.HasLocalFile);
        var missing = TvSeasonFilterHelper.FilterEpisodes(
            rows,
            TvSeasonEpisodeFilter.Missing,
            static r => r.Watched,
            static r => r.IsMissing || !r.HasLocalFile);

        Assert.Equal(new[] { 2, 3 }, unwatched.Select(r => r.Id).ToArray());
        Assert.Equal(new[] { 3, 4 }, missing.Select(r => r.Id).ToArray());
    }
}
