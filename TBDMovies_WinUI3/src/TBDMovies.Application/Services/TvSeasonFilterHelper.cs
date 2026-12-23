using System;
using System.Collections.Generic;
using System.Linq;
using TBDMovies.Application.Dto;
using TBDMovies.Domain.Library.Shows;

namespace TBDMovies.Application.Services;

/// <summary>Contextual filter mode for episodes inside a single TV season.</summary>
public enum TvSeasonEpisodeFilter
{
    All = 0,
    Unwatched = 1,
    Missing = 2,
}

/// <summary>Minimal episode projection used to compute "Mark watched up to here" targets.</summary>
public sealed record CatchUpEpisodeCandidate(
    int EpisodeId,
    int SeasonNumber,
    int EpisodeNumber,
    bool Watched);

/// <summary>One unwatched episode to mark watched during a TV catch-up batch.</summary>
public sealed record CatchUpEpisodeTarget(
    int EpisodeId,
    int SeasonNumber,
    int EpisodeNumber);

/// <summary>Aggregated state counts for a single TV season used to decide contextual filter visibility.</summary>
public sealed record SeasonFilterSummary(
    int TotalCount,
    int UnwatchedCount,
    int MissingCount,
    bool HasMixedStates);

/// <summary>
/// Pure, deterministic helper for TV show catch-up ("Mark watched up to here") and
/// contextual season episode filtering (<c>All | Unwatched | Missing</c>).
/// </summary>
public static class TvSeasonFilterHelper
{
    /// <summary>
    /// Computes all unwatched, persisted episodes in <paramref name="show" /> up to and including
    /// (<paramref name="targetSeasonNumber" />, <paramref name="targetEpisodeNumber" />).
    /// Season 0 (Specials) is skipped unless <paramref name="targetSeasonNumber" /> is 0.
    /// </summary>
    public static IReadOnlyList<CatchUpEpisodeTarget> GetUnwatchedEpisodesUpTo(
        TvShowDetails? show,
        int targetSeasonNumber,
        int targetEpisodeNumber)
    {
        if (show?.Seasons is null || show.Seasons.Count == 0)
        {
            return Array.Empty<CatchUpEpisodeTarget>();
        }

        var candidates = new List<CatchUpEpisodeCandidate>();
        foreach (var season in show.Seasons)
        {
            if (season.Episodes is null || season.Episodes.Count == 0)
            {
                continue;
            }

            foreach (var episode in season.Episodes)
            {
                candidates.Add(new CatchUpEpisodeCandidate(
                    episode.Id,
                    season.Number,
                    episode.Number,
                    episode.Watched));
            }
        }

        return GetUnwatchedEpisodesUpTo(candidates, targetSeasonNumber, targetEpisodeNumber);
    }

    /// <summary>
    /// Computes all unwatched, persisted episodes up to and including
    /// (<paramref name="targetSeasonNumber" />, <paramref name="targetEpisodeNumber" />).
    /// Season 0 (Specials) is skipped unless <paramref name="targetSeasonNumber" /> is 0.
    /// </summary>
    public static IReadOnlyList<CatchUpEpisodeTarget> GetUnwatchedEpisodesUpTo(
        IEnumerable<CatchUpEpisodeCandidate>? episodes,
        int targetSeasonNumber,
        int targetEpisodeNumber)
    {
        if (episodes is null || targetSeasonNumber < 0 || targetEpisodeNumber < 0)
        {
            return Array.Empty<CatchUpEpisodeTarget>();
        }

        var matches = new List<CatchUpEpisodeTarget>();
        var seenEpisodeIds = new HashSet<int>();

        foreach (var ep in episodes)
        {
            if (ep.EpisodeId <= 0 || ep.Watched)
            {
                continue;
            }

            if (targetSeasonNumber == 0)
            {
                if (ep.SeasonNumber != 0 || ep.EpisodeNumber > targetEpisodeNumber)
                {
                    continue;
                }
            }
            else
            {
                if (ep.SeasonNumber <= 0)
                {
                    continue;
                }

                if (ep.SeasonNumber > targetSeasonNumber)
                {
                    continue;
                }

                if (ep.SeasonNumber == targetSeasonNumber && ep.EpisodeNumber > targetEpisodeNumber)
                {
                    continue;
                }
            }

            if (seenEpisodeIds.Add(ep.EpisodeId))
            {
                matches.Add(new CatchUpEpisodeTarget(ep.EpisodeId, ep.SeasonNumber, ep.EpisodeNumber));
            }
        }

        if (matches.Count == 0)
        {
            return Array.Empty<CatchUpEpisodeTarget>();
        }

        matches.Sort(static (a, b) =>
        {
            var seasonCmp = a.SeasonNumber.CompareTo(b.SeasonNumber);
            if (seasonCmp != 0) return seasonCmp;
            var epCmp = a.EpisodeNumber.CompareTo(b.EpisodeNumber);
            if (epCmp != 0) return epCmp;
            return a.EpisodeId.CompareTo(b.EpisodeId);
        });

        return matches.ToArray();
    }

    /// <summary>Returns true when an episode does not have a present local file on disk.</summary>
    public static bool IsEpisodeMissing(TvEpisodeDetails episode)
    {
        ArgumentNullException.ThrowIfNull(episode);
        return episode.Availability != EpisodeAvailability.Present;
    }

    /// <summary>Analyzes a season's episode states to determine if the contextual filter pill should be shown.</summary>
    public static SeasonFilterSummary AnalyzeSeason(TvSeasonDetails? season) =>
        AnalyzeSeason(season?.Episodes);

    /// <summary>Analyzes episode states to determine if the contextual filter pill should be shown.</summary>
    public static SeasonFilterSummary AnalyzeSeason(IReadOnlyList<TvEpisodeDetails>? episodes) =>
        AnalyzeSeason(episodes, static ep => ep.Watched, IsEpisodeMissing);

    /// <summary>
    /// Analyzes episode states using caller-supplied predicates.
    /// <see cref="SeasonFilterSummary.HasMixedStates" /> is true only when the season contains
    /// both watched and unwatched episodes OR both present and missing episodes.
    /// </summary>
    public static SeasonFilterSummary AnalyzeSeason<T>(
        IReadOnlyList<T>? episodes,
        Func<T, bool> isWatched,
        Func<T, bool> isMissing)
    {
        ArgumentNullException.ThrowIfNull(isWatched);
        ArgumentNullException.ThrowIfNull(isMissing);

        if (episodes is null || episodes.Count == 0)
        {
            return new SeasonFilterSummary(0, 0, 0, HasMixedStates: false);
        }

        var watchedCount = 0;
        var unwatchedCount = 0;
        var missingCount = 0;
        var presentCount = 0;

        for (var i = 0; i < episodes.Count; i++)
        {
            var ep = episodes[i];
            if (isWatched(ep))
            {
                watchedCount++;
            }
            else
            {
                unwatchedCount++;
            }

            if (isMissing(ep))
            {
                missingCount++;
            }
            else
            {
                presentCount++;
            }
        }

        var hasMixedWatched = watchedCount > 0 && unwatchedCount > 0;
        var hasMixedAvailability = missingCount > 0 && presentCount > 0;
        var hasMixedStates = episodes.Count > 1 && (hasMixedWatched || hasMixedAvailability);

        return new SeasonFilterSummary(
            TotalCount: episodes.Count,
            UnwatchedCount: unwatchedCount,
            MissingCount: missingCount,
            HasMixedStates: hasMixedStates);
    }

    /// <summary>Returns true when a season has mixed watched/unwatched or present/missing episode states.</summary>
    public static bool HasMixedStates(TvSeasonDetails? season) =>
        AnalyzeSeason(season).HasMixedStates;

    /// <summary>Returns true when the episodes have mixed watched/unwatched or present/missing states.</summary>
    public static bool HasMixedStates(IReadOnlyList<TvEpisodeDetails>? episodes) =>
        AnalyzeSeason(episodes).HasMixedStates;

    /// <summary>Returns true when the episodes have mixed watched/unwatched or present/missing states.</summary>
    public static bool HasMixedStates<T>(
        IReadOnlyList<T>? episodes,
        Func<T, bool> isWatched,
        Func<T, bool> isMissing) =>
        AnalyzeSeason(episodes, isWatched, isMissing).HasMixedStates;

    /// <summary>Filters a season's episodes by <paramref name="filter" />.</summary>
    public static IReadOnlyList<TvEpisodeDetails> FilterEpisodes(
        TvSeasonDetails? season,
        TvSeasonEpisodeFilter filter) =>
        FilterEpisodes(season?.Episodes, filter);

    /// <summary>Filters episodes by <paramref name="filter" />.</summary>
    public static IReadOnlyList<TvEpisodeDetails> FilterEpisodes(
        IReadOnlyList<TvEpisodeDetails>? episodes,
        TvSeasonEpisodeFilter filter) =>
        FilterEpisodes(episodes, filter, static ep => ep.Watched, IsEpisodeMissing);

    /// <summary>Filters episodes by <paramref name="filter" /> using caller-supplied predicates.</summary>
    public static IReadOnlyList<T> FilterEpisodes<T>(
        IReadOnlyList<T>? episodes,
        TvSeasonEpisodeFilter filter,
        Func<T, bool> isWatched,
        Func<T, bool> isMissing)
    {
        ArgumentNullException.ThrowIfNull(isWatched);
        ArgumentNullException.ThrowIfNull(isMissing);

        if (episodes is null || episodes.Count == 0)
        {
            return Array.Empty<T>();
        }

        return filter switch
        {
            TvSeasonEpisodeFilter.All => episodes.ToArray(),
            TvSeasonEpisodeFilter.Unwatched => episodes.Where(ep => !isWatched(ep)).ToArray(),
            TvSeasonEpisodeFilter.Missing => episodes.Where(isMissing).ToArray(),
            _ => episodes.ToArray(),
        };
    }
}
