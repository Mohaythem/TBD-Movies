using System;
using System.Collections.Generic;
using System.Linq;

namespace TBDMovies.Application.Services;

public enum LibraryTriFilter
{
    All,
    Include,
    Exclude
}

public enum LibraryYearRange
{
    All,
    From2020,
    Y2010s,
    Y2000s,
    Y1990s,
    Before1990
}

public enum LibraryMatchFilter
{
    All,
    Matched,
    NeedsReview
}

/// <summary>
/// Declarative navigation filter slice used when deep-linking into LibraryPage
/// (for example, from StatsPage KPI cards, Top Genres, Rating Distribution, or details chips).
/// </summary>
public sealed record LibraryNavigationFilter(
    string MediaTypeFilter = "all",
    LibraryTriFilter LocalFilter = LibraryTriFilter.All,
    LibraryTriFilter WatchedFilter = LibraryTriFilter.All,
    string? Genre = null,
    LibraryYearRange YearRange = LibraryYearRange.All,
    bool RatedOnly = false,
    int? PersonalRating = null,
    int? Decade = null,
    bool FavoritesOnly = false,
    bool WatchlistOnly = false,
    string? Collection = null)
{
    public static LibraryNavigationFilter ForWatchedAll() =>
        new(MediaTypeFilter: "all", WatchedFilter: LibraryTriFilter.Include);

    public static LibraryNavigationFilter ForWatchedMovies() =>
        new(MediaTypeFilter: "movies", WatchedFilter: LibraryTriFilter.Include);

    public static LibraryNavigationFilter ForTvShows() =>
        new(MediaTypeFilter: "shows");

    public static LibraryNavigationFilter ForRatedAll() =>
        new(MediaTypeFilter: "all", RatedOnly: true);

    public static LibraryNavigationFilter ForLocalMovies() =>
        new(MediaTypeFilter: "movies", LocalFilter: LibraryTriFilter.Include);

    public static LibraryNavigationFilter ForLocalTvShows() =>
        new(MediaTypeFilter: "shows", LocalFilter: LibraryTriFilter.Include);

    public static LibraryNavigationFilter ForFavorites() =>
        new(MediaTypeFilter: "all", FavoritesOnly: true);

    public static LibraryNavigationFilter ForWatchlist() =>
        new(MediaTypeFilter: "all", WatchlistOnly: true);

    public static LibraryNavigationFilter? ForGenre(string? genre) =>
        string.IsNullOrWhiteSpace(genre)
            ? null
            : new LibraryNavigationFilter(Genre: genre.Trim());

    public static LibraryNavigationFilter? ForPersonalRating(int rating) =>
        rating is >= 1 and <= 10
            ? new LibraryNavigationFilter(PersonalRating: rating)
            : null;

    public static LibraryNavigationFilter? ForYear(int year) =>
        year > 0
            ? new LibraryNavigationFilter(YearRange: LibraryFilterPolicy.FromYear(year))
            : null;

    public static LibraryNavigationFilter? ForDecade(int decade) =>
        LibraryFilterPolicy.NormalizeDecade(decade) is int normalized
            ? new LibraryNavigationFilter(Decade: normalized)
            : null;

    public static LibraryNavigationFilter? ForCollection(string? collection) =>
        string.IsNullOrWhiteSpace(collection)
            ? null
            : new LibraryNavigationFilter(MediaTypeFilter: "movies", Collection: collection.Trim());
}

/// <summary>
/// Pure, headless filter predicate helpers for LibraryPage so advanced filter rules can be unit-tested.
/// </summary>
public static class LibraryFilterPolicy
{
    public static int? NormalizePersonalRating(int? rating) =>
        rating is >= 1 and <= 10 ? rating : null;

    public static int? NormalizeDecade(int? decade) =>
        decade is >= 1800 and <= 2100 ? (decade.Value / 10) * 10 : null;

    public static bool MatchesDecade(int year, int? decade) =>
        NormalizeDecade(decade) is not int normalized || (year >= normalized && year <= normalized + 9);

    public static string NormalizeMediaTypeFilter(string? mediaType) =>
        mediaType?.Trim().ToLowerInvariant() switch
        {
            "movies" => "movies",
            "shows" => "shows",
            _ => "all",
        };

    public static bool Matches(
        bool hasLocalFile,
        bool watched,
        bool isExcluded,
        IReadOnlyList<string> genres,
        int year,
        bool needsReviewOrPending,
        LibraryTriFilter localFilter,
        LibraryTriFilter watchedFilter,
        LibraryTriFilter excludedFilter,
        string? selectedGenre,
        LibraryYearRange yearRange,
        LibraryMatchFilter matchFilter,
        int? userRating = null,
        bool ratedOnly = false,
        int? selectedPersonalRating = null,
        int? selectedDecade = null,
        bool isFavorite = false,
        bool favoritesOnly = false,
        bool inWatchlist = false,
        bool watchlistOnly = false)
    {
        var normalizedPersonalRating = NormalizePersonalRating(selectedPersonalRating);
        if (normalizedPersonalRating.HasValue)
        {
            if (userRating != normalizedPersonalRating.Value)
            {
                return false;
            }
        }
        else if (ratedOnly && userRating is not (>= 1 and <= 10))
        {
            return false;
        }

        if (favoritesOnly && !isFavorite)
        {
            return false;
        }

        if (watchlistOnly && !inWatchlist)
        {
            return false;
        }

        if (localFilter != LibraryTriFilter.All &&
            (localFilter == LibraryTriFilter.Include ? !hasLocalFile : hasLocalFile))
        {
            return false;
        }

        if (watchedFilter != LibraryTriFilter.All &&
            (watchedFilter == LibraryTriFilter.Include ? !watched : watched))
        {
            return false;
        }

        if (excludedFilter != LibraryTriFilter.All &&
            (excludedFilter == LibraryTriFilter.Include ? !isExcluded : isExcluded))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(selectedGenre) &&
            !genres.Any(g => string.Equals(g, selectedGenre, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (!MatchesYear(year, yearRange))
        {
            return false;
        }

        if (!MatchesDecade(year, selectedDecade))
        {
            return false;
        }

        if (matchFilter == LibraryMatchFilter.Matched && needsReviewOrPending)
        {
            return false;
        }

        if (matchFilter == LibraryMatchFilter.NeedsReview && !needsReviewOrPending)
        {
            return false;
        }

        return true;
    }

    public static bool MatchesYear(int year, LibraryYearRange range) => range switch
    {
        LibraryYearRange.All => true,
        LibraryYearRange.From2020 => year >= 2020,
        LibraryYearRange.Y2010s => year is >= 2010 and <= 2019,
        LibraryYearRange.Y2000s => year is >= 2000 and <= 2009,
        LibraryYearRange.Y1990s => year is >= 1990 and <= 1999,
        LibraryYearRange.Before1990 => year is > 0 and < 1990,
        _ => true
    };

    public static LibraryYearRange FromYear(int year) => year switch
    {
        >= 2020 => LibraryYearRange.From2020,
        >= 2010 => LibraryYearRange.Y2010s,
        >= 2000 => LibraryYearRange.Y2000s,
        >= 1990 => LibraryYearRange.Y1990s,
        > 0 => LibraryYearRange.Before1990,
        _ => LibraryYearRange.All
    };
}
