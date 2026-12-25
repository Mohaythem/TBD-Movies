using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using TBDMovies.Application.Dto;
using TBDMovies.Application.Repositories;
using TBDMovies.Domain.Library.Personal;

namespace TBDMovies.Application.Services;

public enum StatsTimeScopeKind
{
    AllTime,
    Last30Days,
    Year
}

public readonly record struct StatsTimeScope(StatsTimeScopeKind Kind, int? SelectedYear = null)
{
    public static StatsTimeScope AllTime => new(StatsTimeScopeKind.AllTime, null);

    public static StatsTimeScope Last30Days => new(StatsTimeScopeKind.Last30Days, null);

    public static StatsTimeScope Year(int year) =>
        year is >= 1900 and <= 9999
            ? new(StatsTimeScopeKind.Year, year)
            : throw new ArgumentOutOfRangeException(nameof(year), "Year must be between 1900 and 9999.");
}

public sealed record CollectionProgressStat(
    int? CollectionId,
    string CollectionName,
    int WatchedCount,
    int TotalCount,
    int OwnedCount,
    double PercentComplete);

public sealed record ScopedStatsSummary(
    StatsTimeScope Scope,
    IReadOnlyList<int> AvailableYears,
    int TotalWatches,
    int MovieWatchEvents,
    int EpisodeWatchEvents,
    int UniqueMoviesWatched,
    int UniqueEpisodesWatched,
    int RewatchCount,
    long EstimatedWatchMinutes,
    IReadOnlyList<MonthlyWatchStatItem> MonthlyActivity,
    IReadOnlyList<GenreStatItem> TopGenres,
    IReadOnlyList<DecadeStatItem> DecadeBreakdown,
    IReadOnlyList<CollectionProgressStat> CollectionsProgress)
{
    public static ScopedStatsSummary Empty(StatsTimeScope scope) => new(
        Scope: scope,
        AvailableYears: Array.Empty<int>(),
        TotalWatches: 0,
        MovieWatchEvents: 0,
        EpisodeWatchEvents: 0,
        UniqueMoviesWatched: 0,
        UniqueEpisodesWatched: 0,
        RewatchCount: 0,
        EstimatedWatchMinutes: 0,
        MonthlyActivity: Array.Empty<MonthlyWatchStatItem>(),
        TopGenres: Array.Empty<GenreStatItem>(),
        DecadeBreakdown: Array.Empty<DecadeStatItem>(),
        CollectionsProgress: Array.Empty<CollectionProgressStat>());
}

/// <summary>
/// Pure, headless time-scoped statistics aggregation over watch events, movies, and collections.
/// </summary>
public static class StatsTimeScopeService
{
    private readonly record struct AnnotatedWatchEvent(
        WatchHistoryItem Event,
        string ItemKey,
        bool IsRewatch);

    /// <param name="timeZone">
    /// Zone for year/month bucketing. Events are stored as UTC instants but Year-in-Review
    /// and monthly activity are local-calendar concepts (matching the diary/UI headers), so
    /// each event is converted to this zone before bucketing. Defaults to the local zone;
    /// injectable for tests. Stored data is never modified.
    /// </param>
    public static ScopedStatsSummary Compute(
        IReadOnlyList<WatchHistoryItem>? watchEvents,
        IReadOnlyList<MovieListItem>? movies,
        StatsTimeScope scope,
        DateTimeOffset? now = null,
        IReadOnlyDictionary<int, int>? episodeRuntimeMinutes = null,
        TimeZoneInfo? timeZone = null)
    {
        var events = watchEvents ?? Array.Empty<WatchHistoryItem>();
        var movieList = movies ?? Array.Empty<MovieListItem>();
        var referenceNow = now ?? DateTimeOffset.UtcNow;
        var zone = timeZone ?? TimeZoneInfo.Local;

        var availableYears = events
            .Select(e => TimeZoneInfo.ConvertTime(e.WatchedAt, zone).Year)
            .Distinct()
            .OrderByDescending(y => y)
            .ToArray();

        // Determine rewatches chronologically across full watch history:
        // any event beyond the first watch of a given movie/episode counts as a rewatch.
        var chronological = events
            .OrderBy(e => e.WatchedAt)
            .ThenBy(e => e.Id)
            .ToArray();

        var seenItems = new HashSet<string>(StringComparer.Ordinal);
        var annotated = new List<AnnotatedWatchEvent>(chronological.Length);
        var allWatchedMovieIds = new HashSet<int>();

        foreach (var ev in chronological)
        {
            var key = BuildItemKey(ev);
            var isRewatch = !seenItems.Add(key);
            annotated.Add(new AnnotatedWatchEvent(ev, key, isRewatch));

            if (ev.MediaKind == WatchEventMediaKind.Movie && ev.MovieId is > 0)
            {
                allWatchedMovieIds.Add(ev.MovieId.Value);
            }
        }

        var cutoff30Days = referenceNow.AddDays(-30);
        var scopedEvents = annotated
            .Where(a => MatchesScope(a.Event, scope, cutoff30Days, referenceNow, zone))
            .ToArray();

        var movieById = new Dictionary<int, MovieListItem>(movieList.Count);
        foreach (var movie in movieList)
        {
            movieById[movie.Id] = movie;
        }

        int movieWatchEvents = 0;
        int episodeWatchEvents = 0;
        int rewatchCount = 0;
        long estimatedWatchMinutes = 0;
        var uniqueMovieKeys = new HashSet<string>(StringComparer.Ordinal);
        var uniqueEpisodeKeys = new HashSet<string>(StringComparer.Ordinal);
        var scopedMovieIds = new HashSet<int>();

        foreach (var item in scopedEvents)
        {
            if (item.IsRewatch)
            {
                rewatchCount++;
            }

            if (item.Event.MediaKind == WatchEventMediaKind.Movie)
            {
                movieWatchEvents++;
                uniqueMovieKeys.Add(item.ItemKey);
                if (item.Event.MovieId is > 0)
                {
                    var movieId = item.Event.MovieId.Value;
                    scopedMovieIds.Add(movieId);
                    if (movieById.TryGetValue(movieId, out var movie) && movie.RuntimeMinutes is > 0)
                    {
                        estimatedWatchMinutes += movie.RuntimeMinutes.Value;
                    }
                }
            }
            else
            {
                episodeWatchEvents++;
                uniqueEpisodeKeys.Add(item.ItemKey);
                if (item.Event.EpisodeId is > 0 &&
                    episodeRuntimeMinutes is not null &&
                    episodeRuntimeMinutes.TryGetValue(item.Event.EpisodeId.Value, out var epRuntime) &&
                    epRuntime > 0)
                {
                    estimatedWatchMinutes += epRuntime;
                }
            }
        }

        var monthlyActivity = BuildMonthlyActivity(scopedEvents, scope, referenceNow, zone);
        var topGenres = BuildTopGenres(scopedMovieIds, movieById);
        var decadeBreakdown = BuildDecadeBreakdown(scopedEvents, scopedMovieIds, movieById);
        var collectionsProgress = BuildCollectionsProgress(movieList, allWatchedMovieIds);

        return new ScopedStatsSummary(
            Scope: scope,
            AvailableYears: availableYears,
            TotalWatches: scopedEvents.Length,
            MovieWatchEvents: movieWatchEvents,
            EpisodeWatchEvents: episodeWatchEvents,
            UniqueMoviesWatched: uniqueMovieKeys.Count,
            UniqueEpisodesWatched: uniqueEpisodeKeys.Count,
            RewatchCount: rewatchCount,
            EstimatedWatchMinutes: estimatedWatchMinutes,
            MonthlyActivity: monthlyActivity,
            TopGenres: topGenres,
            DecadeBreakdown: decadeBreakdown,
            CollectionsProgress: collectionsProgress);
    }

    private static bool MatchesScope(
        WatchHistoryItem ev,
        StatsTimeScope scope,
        DateTimeOffset cutoff30Days,
        DateTimeOffset referenceNow,
        TimeZoneInfo zone) =>
        scope.Kind switch
        {
            StatsTimeScopeKind.AllTime => true,
            // Upper bound too: a future-dated event is not "last 30 days" activity.
            StatsTimeScopeKind.Last30Days => ev.WatchedAt >= cutoff30Days && ev.WatchedAt <= referenceNow,
            StatsTimeScopeKind.Year => scope.SelectedYear.HasValue
                && TimeZoneInfo.ConvertTime(ev.WatchedAt, zone).Year == scope.SelectedYear.Value,
            _ => true
        };

    private static string BuildItemKey(WatchHistoryItem ev)
    {
        if (ev.MediaKind == WatchEventMediaKind.Movie)
        {
            return ev.MovieId is > 0
                ? string.Create(CultureInfo.InvariantCulture, $"M:{ev.MovieId.Value}")
                : string.Create(CultureInfo.InvariantCulture, $"MT:{(ev.Title ?? string.Empty).Trim().ToUpperInvariant()}:{ev.Year ?? 0}");
        }

        return ev.EpisodeId is > 0
            ? string.Create(CultureInfo.InvariantCulture, $"E:{ev.EpisodeId.Value}")
            : string.Create(
                CultureInfo.InvariantCulture,
                $"ET:{ev.ShowId ?? 0}:{ev.SeasonNumber ?? 0}:{ev.EpisodeNumber ?? 0}:{(ev.Title ?? string.Empty).Trim().ToUpperInvariant()}");
    }

    private static MonthlyWatchStatItem[] BuildMonthlyActivity(
        AnnotatedWatchEvent[] scopedEvents,
        StatsTimeScope scope,
        DateTimeOffset referenceNow,
        TimeZoneInfo zone)
    {
        var counts = new Dictionary<(int Year, int Month), int>();
        foreach (var item in scopedEvents)
        {
            var local = TimeZoneInfo.ConvertTime(item.Event.WatchedAt, zone);
            var key = (local.Year, local.Month);
            counts[key] = counts.TryGetValue(key, out var existing) ? existing + 1 : 1;
        }

        var buckets = new (int Year, int Month)[12];
        if (scope.Kind == StatsTimeScopeKind.Year && scope.SelectedYear.HasValue)
        {
            var year = scope.SelectedYear.Value;
            for (int m = 1; m <= 12; m++)
            {
                buckets[m - 1] = (year, m);
            }
        }
        else
        {
            var localNow = TimeZoneInfo.ConvertTime(referenceNow, zone);
            var startMonth = new DateTime(localNow.Year, localNow.Month, 1).AddMonths(-11);
            for (int i = 0; i < 12; i++)
            {
                var dt = startMonth.AddMonths(i);
                buckets[i] = (dt.Year, dt.Month);
            }
        }

        int maxCount = 0;
        for (int i = 0; i < buckets.Length; i++)
        {
            if (counts.TryGetValue(buckets[i], out var count) && count > maxCount)
            {
                maxCount = count;
            }
        }

        var result = new MonthlyWatchStatItem[12];
        for (int i = 0; i < buckets.Length; i++)
        {
            var (year, month) = buckets[i];
            var count = counts.TryGetValue((year, month), out var c) ? c : 0;
            var percent = maxCount > 0 ? Math.Round(count * 100.0 / maxCount, 1) : 0.0;
            result[i] = new MonthlyWatchStatItem(year, month, count, percent);
        }

        return result;
    }

    private static GenreStatItem[] BuildTopGenres(
        HashSet<int> scopedMovieIds,
        Dictionary<int, MovieListItem> movieById)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var movieId in scopedMovieIds)
        {
            if (!movieById.TryGetValue(movieId, out var movie) || movie.Genres is null)
            {
                continue;
            }

            foreach (var rawGenre in movie.Genres)
            {
                var genre = rawGenre?.Trim();
                if (string.IsNullOrEmpty(genre))
                {
                    continue;
                }

                counts[genre] = counts.TryGetValue(genre, out var existing) ? existing + 1 : 1;
            }
        }

        if (counts.Count == 0)
        {
            return Array.Empty<GenreStatItem>();
        }

        var ordered = counts
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToArray();

        var maxCount = ordered[0].Value;
        return ordered
            .Select(kv => new GenreStatItem(
                kv.Key,
                kv.Value,
                maxCount > 0 ? Math.Round(kv.Value * 100.0 / maxCount, 1) : 0.0))
            .ToArray();
    }

    private static DecadeStatItem[] BuildDecadeBreakdown(
        AnnotatedWatchEvent[] scopedEvents,
        HashSet<int> scopedMovieIds,
        Dictionary<int, MovieListItem> movieById)
    {
        var counts = new Dictionary<int, int>();
        var countedMovieKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var movieId in scopedMovieIds)
        {
            if (movieById.TryGetValue(movieId, out var movie) && movie.Year is >= 1880 and <= 2100)
            {
                var decade = (movie.Year.Value / 10) * 10;
                counts[decade] = counts.TryGetValue(decade, out var existing) ? existing + 1 : 1;
                countedMovieKeys.Add(string.Create(CultureInfo.InvariantCulture, $"M:{movieId}"));
            }
        }

        // Fallback for movie watch events whose movie is no longer in movieById
        foreach (var item in scopedEvents)
        {
            if (item.Event.MediaKind != WatchEventMediaKind.Movie ||
                !countedMovieKeys.Add(item.ItemKey))
            {
                continue;
            }

            if (item.Event.Year is >= 1880 and <= 2100)
            {
                var decade = (item.Event.Year.Value / 10) * 10;
                counts[decade] = counts.TryGetValue(decade, out var existing) ? existing + 1 : 1;
            }
        }

        if (counts.Count == 0)
        {
            return Array.Empty<DecadeStatItem>();
        }

        var maxCount = counts.Values.Max();
        return counts
            .OrderByDescending(kv => kv.Key)
            .Select(kv => new DecadeStatItem(
                kv.Key,
                kv.Value,
                maxCount > 0 ? Math.Round(kv.Value * 100.0 / maxCount, 1) : 0.0))
            .ToArray();
    }

    private static CollectionProgressStat[] BuildCollectionsProgress(
        IReadOnlyList<MovieListItem> movies,
        HashSet<int> allWatchedMovieIds)
    {
        var grouped = new Dictionary<string, (int? CollectionId, string Name, int Watched, int Total, int Owned)>(
            StringComparer.OrdinalIgnoreCase);

        foreach (var movie in movies)
        {
            var collectionName = movie.CollectionName?.Trim();
            if (string.IsNullOrEmpty(collectionName))
            {
                continue;
            }

            var isOwned = movie.FileCount > 0 && !movie.IsMissing;
            var isWatched = movie.Watched || allWatchedMovieIds.Contains(movie.Id);

            if (grouped.TryGetValue(collectionName, out var acc))
            {
                grouped[collectionName] = (
                    acc.CollectionId ?? movie.CollectionId,
                    acc.Name,
                    acc.Watched + (isWatched ? 1 : 0),
                    acc.Total + 1,
                    acc.Owned + (isOwned ? 1 : 0));
            }
            else
            {
                grouped[collectionName] = (
                    movie.CollectionId,
                    collectionName,
                    isWatched ? 1 : 0,
                    1,
                    isOwned ? 1 : 0);
            }
        }

        var result = new List<CollectionProgressStat>();
        foreach (var entry in grouped.Values)
        {
            if (entry.Total <= 0 || (entry.Owned == 0 && entry.Watched == 0))
            {
                continue;
            }

            var percent = Math.Round(entry.Watched * 100.0 / entry.Total, 1);
            result.Add(new CollectionProgressStat(
                entry.CollectionId,
                entry.Name,
                entry.Watched,
                entry.Total,
                entry.Owned,
                percent));
        }

        return result
            .OrderByDescending(c => c.WatchedCount > 0 && c.WatchedCount < c.TotalCount)
            .ThenByDescending(c => c.PercentComplete)
            .ThenByDescending(c => c.TotalCount)
            .ThenBy(c => c.CollectionName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}
