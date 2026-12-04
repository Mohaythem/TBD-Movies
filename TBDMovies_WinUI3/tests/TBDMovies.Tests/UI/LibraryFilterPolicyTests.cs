using TBDMovies.Application.Services;
using Xunit;

namespace TBDMovies.Tests.UI;

public sealed class LibraryFilterPolicyTests
{
    [Fact]
    public void ExcludedFilter_HidesExcludedByDefault_AndIncludesOnlyWhenSelected()
    {
        var hiddenExcluded = LibraryFilterPolicy.Matches(
            hasLocalFile: true,
            watched: false,
            isExcluded: true,
            genres: new[] { "Action" },
            year: 2024,
            needsReviewOrPending: false,
            localFilter: LibraryTriFilter.All,
            watchedFilter: LibraryTriFilter.All,
            excludedFilter: LibraryTriFilter.Exclude,
            selectedGenre: null,
            yearRange: LibraryYearRange.All,
            matchFilter: LibraryMatchFilter.All);
        Assert.False(hiddenExcluded);

        var shownExcludedOnly = LibraryFilterPolicy.Matches(
            hasLocalFile: true,
            watched: false,
            isExcluded: true,
            genres: new[] { "Action" },
            year: 2024,
            needsReviewOrPending: false,
            localFilter: LibraryTriFilter.All,
            watchedFilter: LibraryTriFilter.All,
            excludedFilter: LibraryTriFilter.Include,
            selectedGenre: null,
            yearRange: LibraryYearRange.All,
            matchFilter: LibraryMatchFilter.All);
        Assert.True(shownExcludedOnly);

        var nonExcludedInExcludedOnly = LibraryFilterPolicy.Matches(
            hasLocalFile: true,
            watched: false,
            isExcluded: false,
            genres: new[] { "Action" },
            year: 2024,
            needsReviewOrPending: false,
            localFilter: LibraryTriFilter.All,
            watchedFilter: LibraryTriFilter.All,
            excludedFilter: LibraryTriFilter.Include,
            selectedGenre: null,
            yearRange: LibraryYearRange.All,
            matchFilter: LibraryMatchFilter.All);
        Assert.False(nonExcludedInExcludedOnly);
    }

    [Fact]
    public void AdvancedFilters_GenreYearAndMatchStatus_DiscriminateCorrectly()
    {
        var matchesAll = LibraryFilterPolicy.Matches(
            hasLocalFile: true,
            watched: true,
            isExcluded: false,
            genres: new[] { "Drama", "Sci-Fi" },
            year: 2016,
            needsReviewOrPending: false,
            localFilter: LibraryTriFilter.Include,
            watchedFilter: LibraryTriFilter.Include,
            excludedFilter: LibraryTriFilter.Exclude,
            selectedGenre: "sci-fi",
            yearRange: LibraryYearRange.Y2010s,
            matchFilter: LibraryMatchFilter.Matched);
        Assert.True(matchesAll);

        var wrongGenre = LibraryFilterPolicy.Matches(
            hasLocalFile: true,
            watched: true,
            isExcluded: false,
            genres: new[] { "Comedy" },
            year: 2016,
            needsReviewOrPending: false,
            localFilter: LibraryTriFilter.All,
            watchedFilter: LibraryTriFilter.All,
            excludedFilter: LibraryTriFilter.Exclude,
            selectedGenre: "Sci-Fi",
            yearRange: LibraryYearRange.Y2010s,
            matchFilter: LibraryMatchFilter.Matched);
        Assert.False(wrongGenre);

        var wrongYear = LibraryFilterPolicy.Matches(
            hasLocalFile: true,
            watched: true,
            isExcluded: false,
            genres: new[] { "Sci-Fi" },
            year: 2023,
            needsReviewOrPending: false,
            localFilter: LibraryTriFilter.All,
            watchedFilter: LibraryTriFilter.All,
            excludedFilter: LibraryTriFilter.Exclude,
            selectedGenre: "Sci-Fi",
            yearRange: LibraryYearRange.Y2010s,
            matchFilter: LibraryMatchFilter.Matched);
        Assert.False(wrongYear);

        var needsReviewFilter = LibraryFilterPolicy.Matches(
            hasLocalFile: true,
            watched: false,
            isExcluded: false,
            genres: new[] { "Sci-Fi" },
            year: 1985,
            needsReviewOrPending: true,
            localFilter: LibraryTriFilter.All,
            watchedFilter: LibraryTriFilter.All,
            excludedFilter: LibraryTriFilter.Exclude,
            selectedGenre: null,
            yearRange: LibraryYearRange.Before1990,
            matchFilter: LibraryMatchFilter.NeedsReview);
        Assert.True(needsReviewFilter);
    }
}
