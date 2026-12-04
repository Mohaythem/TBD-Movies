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
/// Pure, headless filter predicate helpers for LibraryPage so advanced filter rules can be unit-tested.
/// </summary>
public static class LibraryFilterPolicy
{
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
        LibraryMatchFilter matchFilter)
    {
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
