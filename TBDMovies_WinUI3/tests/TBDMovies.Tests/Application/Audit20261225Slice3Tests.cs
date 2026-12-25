using System;
using TBDMovies.Application.Dto;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Library.Personal;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class Audit20261225Slice3Tests
{
    private static WatchHistoryItem MakeEpisodeWatch(
        int id, string? title, DateTimeOffset watchedAt) =>
        new(
            Id: id,
            MediaKind: WatchEventMediaKind.Episode,
            MovieId: null,
            ShowId: 100,
            // Null EpisodeId forces the title-based fallback key in BuildItemKey.
            EpisodeId: null,
            Title: title!,
            Year: null,
            ShowTitle: "Test Show",
            SeasonNumber: 1,
            EpisodeNumber: 3,
            ArtworkReference: null,
            BackdropReference: null,
            PosterReference: null,
            WatchedAt: watchedAt,
            IsAvailable: true);

    [Fact]
    public void Compute_NullTitleEpisode_DoesNotThrowAndDedupesLikeEmptyTitle()
    {
        var now = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var events = new[]
        {
            MakeEpisodeWatch(1, null, new DateTimeOffset(2026, 6, 1, 20, 0, 0, TimeSpan.Zero)),
            MakeEpisodeWatch(2, null, new DateTimeOffset(2026, 6, 10, 20, 0, 0, TimeSpan.Zero)),
        };

        var result = StatsTimeScopeService.Compute(
            events, Array.Empty<MovieListItem>(), StatsTimeScope.AllTime, now);

        Assert.Equal(2, result.TotalWatches);
        Assert.Equal(2, result.EpisodeWatchEvents);
        Assert.Equal(1, result.UniqueEpisodesWatched);
        Assert.Equal(1, result.RewatchCount);
    }
}
