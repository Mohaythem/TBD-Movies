using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using TBDMovies.Application.Dto;
using TBDMovies.Application.Repositories;
using TBDMovies.Domain.Library.Shows;

namespace TBDMovies.Application.Services;

public sealed record SeasonEpisodeGap(
    int ShowId,
    string ShowTitle,
    int SeasonNumber,
    int HighestLocalEpisodeNumber,
    IReadOnlyList<int> MissingEpisodeNumbers);

/// <summary>
/// Pure, deterministic detector for missing local episode numbers within regular TV seasons
/// (seasons with <c>SeasonNumber &gt; 0</c>). Specials (Season 0) are never assumed to be contiguous.
/// </summary>
public static class TvEpisodeGapDetector
{
    internal const int MaxInferredEpisodeNumber = 2000;

    public static IReadOnlyList<int> FindMissingEpisodesInSeason(
        int seasonNumber,
        IEnumerable<int> presentEpisodeNumbers)
    {
        if (seasonNumber <= 0 || presentEpisodeNumbers is null)
        {
            return Array.Empty<int>();
        }

        var present = new SortedSet<int>();
        foreach (var number in presentEpisodeNumbers)
        {
            if (number > 0)
            {
                present.Add(number);
            }
        }

        if (present.Count == 0)
        {
            return Array.Empty<int>();
        }

        var max = present.Max;
        // A corrupt/provider episode number (e.g. 999999) must not allocate a missing-list
        // of that size or hang the show page; beyond a generous per-season cap the numbers
        // are untrustworthy, so report no inferred gaps rather than a fabricated list.
        if (max > MaxInferredEpisodeNumber)
        {
            return Array.Empty<int>();
        }

        if (present.Count == max)
        {
            return Array.Empty<int>();
        }

        var missing = new List<int>(max - present.Count);
        for (var episodeNumber = 1; episodeNumber <= max; episodeNumber++)
        {
            if (!present.Contains(episodeNumber))
            {
                missing.Add(episodeNumber);
            }
        }

        return missing.Count == 0 ? Array.Empty<int>() : missing.ToArray();
    }

    public static IReadOnlyList<SeasonEpisodeGap> FindGapsForShow(TvShowDetails details)
    {
        if (details is null || details.Seasons is null || details.Seasons.Count == 0)
        {
            return Array.Empty<SeasonEpisodeGap>();
        }

        var gaps = new List<SeasonEpisodeGap>();
        foreach (var season in details.Seasons.OrderBy(s => s.Number))
        {
            if (season.Number <= 0 || season.Episodes is null || season.Episodes.Count == 0)
            {
                continue;
            }

            var presentNumbers = new List<int>();
            var maxLocal = 0;
            foreach (var episode in season.Episodes)
            {
                if (episode.Availability == EpisodeAvailability.Present && episode.Number > 0)
                {
                    presentNumbers.Add(episode.Number);
                    if (episode.Number > maxLocal)
                    {
                        maxLocal = episode.Number;
                    }
                }
            }

            if (presentNumbers.Count == 0)
            {
                continue;
            }

            var missing = FindMissingEpisodesInSeason(season.Number, presentNumbers);
            if (missing.Count > 0)
            {
                gaps.Add(new SeasonEpisodeGap(
                    details.Id,
                    details.Title,
                    season.Number,
                    maxLocal,
                    missing));
            }
        }

        return gaps.Count == 0 ? Array.Empty<SeasonEpisodeGap>() : gaps.ToArray();
    }

    public static IReadOnlyList<SeasonEpisodeGap> FindGapsFromLocalEpisodes(
        IReadOnlyList<LocalEpisodeNumberRow> rows)
    {
        if (rows is null || rows.Count == 0)
        {
            return Array.Empty<SeasonEpisodeGap>();
        }

        var grouped = rows
            .Where(r => r.SeasonNumber > 0 && r.EpisodeNumber > 0)
            .GroupBy(r => (r.ShowId, r.SeasonNumber))
            .Select(group =>
            {
                var first = group.First();
                return (
                    ShowId: group.Key.ShowId,
                    ShowTitle: first.ShowTitle,
                    SeasonNumber: group.Key.SeasonNumber,
                    Episodes: group.Select(r => r.EpisodeNumber).ToArray());
            })
            .OrderBy(item => item.ShowTitle, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.ShowId)
            .ThenBy(item => item.SeasonNumber);

        var gaps = new List<SeasonEpisodeGap>();
        foreach (var item in grouped)
        {
            var missing = FindMissingEpisodesInSeason(item.SeasonNumber, item.Episodes);
            if (missing.Count == 0)
            {
                continue;
            }

            var maxLocal = 0;
            for (var i = 0; i < item.Episodes.Length; i++)
            {
                if (item.Episodes[i] > maxLocal)
                {
                    maxLocal = item.Episodes[i];
                }
            }

            gaps.Add(new SeasonEpisodeGap(
                item.ShowId,
                item.ShowTitle,
                item.SeasonNumber,
                maxLocal,
                missing));
        }

        return gaps.Count == 0 ? Array.Empty<SeasonEpisodeGap>() : gaps.ToArray();
    }

    public static string FormatMissingEpisodes(IReadOnlyList<int> missingEpisodeNumbers)
    {
        if (missingEpisodeNumbers is null || missingEpisodeNumbers.Count == 0)
        {
            return string.Empty;
        }

        var sorted = new SortedSet<int>();
        for (var i = 0; i < missingEpisodeNumbers.Count; i++)
        {
            var number = missingEpisodeNumbers[i];
            if (number > 0)
            {
                sorted.Add(number);
            }
        }

        if (sorted.Count == 0)
        {
            return string.Empty;
        }

        var parts = new List<string>();
        var hasRun = false;
        var runStart = 0;
        var runEnd = 0;

        foreach (var number in sorted)
        {
            if (!hasRun)
            {
                hasRun = true;
                runStart = number;
                runEnd = number;
                continue;
            }

            if (number == runEnd + 1)
            {
                runEnd = number;
            }
            else
            {
                parts.Add(FormatRun(runStart, runEnd));
                runStart = number;
                runEnd = number;
            }
        }

        if (hasRun)
        {
            parts.Add(FormatRun(runStart, runEnd));
        }

        return string.Join(", ", parts);
    }

    private static string FormatRun(int start, int end)
    {
        var startText = start.ToString("D2", CultureInfo.InvariantCulture);
        if (start == end)
        {
            return $"E{startText}";
        }

        var endText = end.ToString("D2", CultureInfo.InvariantCulture);
        return $"E{startText}\u2013E{endText}";
    }
}
