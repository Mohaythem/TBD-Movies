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

        Assert.Equal(LibraryYearRange.From2020, LibraryFilterPolicy.FromYear(2024));
        Assert.Equal(LibraryYearRange.Y2010s, LibraryFilterPolicy.FromYear(2016));
        Assert.Equal(LibraryYearRange.Y2000s, LibraryFilterPolicy.FromYear(2005));
        Assert.Equal(LibraryYearRange.Y1990s, LibraryFilterPolicy.FromYear(1994));
        Assert.Equal(LibraryYearRange.Before1990, LibraryFilterPolicy.FromYear(1985));
    }

    [Fact]
    public void PersonalRatingFilter_DiscriminatesExactOneToTenRating_AcrossMultipleItems()
    {
        var ratings = new int?[] { null, 1, 5, 8, 9, 10 };

        var matchedForNine = ratings
            .Where(r => LibraryFilterPolicy.Matches(
                hasLocalFile: true,
                watched: true,
                isExcluded: false,
                genres: new[] { "Drama" },
                year: 2022,
                needsReviewOrPending: false,
                localFilter: LibraryTriFilter.All,
                watchedFilter: LibraryTriFilter.All,
                excludedFilter: LibraryTriFilter.Exclude,
                selectedGenre: null,
                yearRange: LibraryYearRange.All,
                matchFilter: LibraryMatchFilter.All,
                userRating: r,
                ratedOnly: false,
                selectedPersonalRating: 9))
            .ToArray();

        Assert.Single(matchedForNine);
        Assert.Equal(9, matchedForNine[0]);

        var matchedForHalfStar = ratings
            .Where(r => LibraryFilterPolicy.Matches(
                hasLocalFile: true,
                watched: false,
                isExcluded: false,
                genres: Array.Empty<string>(),
                year: 2020,
                needsReviewOrPending: false,
                localFilter: LibraryTriFilter.All,
                watchedFilter: LibraryTriFilter.All,
                excludedFilter: LibraryTriFilter.Exclude,
                selectedGenre: null,
                yearRange: LibraryYearRange.All,
                matchFilter: LibraryMatchFilter.All,
                userRating: r,
                ratedOnly: false,
                selectedPersonalRating: 1))
            .ToArray();

        Assert.Single(matchedForHalfStar);
        Assert.Equal(1, matchedForHalfStar[0]);
    }

    [Fact]
    public void RatedOnlyAndOutOfRangePersonalRating_BehavePredictably()
    {
        var candidateRatings = new int?[] { null, 0, 1, 7, 10, 11 };

        var ratedOnlyMatched = candidateRatings
            .Where(r => LibraryFilterPolicy.Matches(
                hasLocalFile: true,
                watched: false,
                isExcluded: false,
                genres: Array.Empty<string>(),
                year: 2020,
                needsReviewOrPending: false,
                localFilter: LibraryTriFilter.All,
                watchedFilter: LibraryTriFilter.All,
                excludedFilter: LibraryTriFilter.Exclude,
                selectedGenre: null,
                yearRange: LibraryYearRange.All,
                matchFilter: LibraryMatchFilter.All,
                userRating: r,
                ratedOnly: true,
                selectedPersonalRating: null))
            .ToArray();

        Assert.Equal(new int?[] { 1, 7, 10 }, ratedOnlyMatched);

        // Out-of-range selectedPersonalRating normalizes to null and does not filter out items.
        Assert.Null(LibraryFilterPolicy.NormalizePersonalRating(0));
        Assert.Null(LibraryFilterPolicy.NormalizePersonalRating(-1));
        Assert.Null(LibraryFilterPolicy.NormalizePersonalRating(11));
        Assert.Equal(1, LibraryFilterPolicy.NormalizePersonalRating(1));
        Assert.Equal(10, LibraryFilterPolicy.NormalizePersonalRating(10));

        var withInvalidSelectedRating = LibraryFilterPolicy.Matches(
            hasLocalFile: true,
            watched: false,
            isExcluded: false,
            genres: Array.Empty<string>(),
            year: 2020,
            needsReviewOrPending: false,
            localFilter: LibraryTriFilter.All,
            watchedFilter: LibraryTriFilter.All,
            excludedFilter: LibraryTriFilter.Exclude,
            selectedGenre: null,
            yearRange: LibraryYearRange.All,
            matchFilter: LibraryMatchFilter.All,
            userRating: null,
            ratedOnly: false,
            selectedPersonalRating: 99);
        Assert.True(withInvalidSelectedRating);
    }

    [Fact]
    public void LibraryNavigationFilter_FactoriesAndNormalization_ProduceExpectedSlices()
    {
        var watchedAll = LibraryNavigationFilter.ForWatchedAll();
        Assert.Equal("all", watchedAll.MediaTypeFilter);
        Assert.Equal(LibraryTriFilter.Include, watchedAll.WatchedFilter);
        Assert.False(watchedAll.RatedOnly);
        Assert.Null(watchedAll.PersonalRating);

        var watchedMovies = LibraryNavigationFilter.ForWatchedMovies();
        Assert.Equal("movies", watchedMovies.MediaTypeFilter);
        Assert.Equal(LibraryTriFilter.Include, watchedMovies.WatchedFilter);

        var tvShows = LibraryNavigationFilter.ForTvShows();
        Assert.Equal("shows", tvShows.MediaTypeFilter);
        Assert.Equal(LibraryTriFilter.All, tvShows.WatchedFilter);

        var ratedAll = LibraryNavigationFilter.ForRatedAll();
        Assert.Equal("all", ratedAll.MediaTypeFilter);
        Assert.True(ratedAll.RatedOnly);
        Assert.Null(ratedAll.PersonalRating);

        var localMovies = LibraryNavigationFilter.ForLocalMovies();
        Assert.Equal("movies", localMovies.MediaTypeFilter);
        Assert.Equal(LibraryTriFilter.Include, localMovies.LocalFilter);

        var localShows = LibraryNavigationFilter.ForLocalTvShows();
        Assert.Equal("shows", localShows.MediaTypeFilter);
        Assert.Equal(LibraryTriFilter.Include, localShows.LocalFilter);

        var genreFilter = LibraryNavigationFilter.ForGenre("  Sci-Fi  ");
        Assert.NotNull(genreFilter);
        Assert.Equal("Sci-Fi", genreFilter!.Genre);
        Assert.Equal("all", genreFilter.MediaTypeFilter);
        Assert.Null(LibraryNavigationFilter.ForGenre(null));
        Assert.Null(LibraryNavigationFilter.ForGenre("   "));

        var ratingFilter = LibraryNavigationFilter.ForPersonalRating(8);
        Assert.NotNull(ratingFilter);
        Assert.Equal(8, ratingFilter!.PersonalRating);
        Assert.False(ratingFilter.RatedOnly);
        Assert.Null(LibraryNavigationFilter.ForPersonalRating(0));
        Assert.Null(LibraryNavigationFilter.ForPersonalRating(11));

        var yearFilter = LibraryNavigationFilter.ForYear(2015);
        Assert.NotNull(yearFilter);
        Assert.Equal(LibraryYearRange.Y2010s, yearFilter!.YearRange);
        Assert.Null(LibraryNavigationFilter.ForYear(0));

        Assert.Equal("movies", LibraryFilterPolicy.NormalizeMediaTypeFilter("MOVIES"));
        Assert.Equal("shows", LibraryFilterPolicy.NormalizeMediaTypeFilter(" shows "));
        Assert.Equal("all", LibraryFilterPolicy.NormalizeMediaTypeFilter("unknown"));
        Assert.Equal("all", LibraryFilterPolicy.NormalizeMediaTypeFilter(null));
    }

    [Fact]
    public void LibraryNavigationFilter_Slices_DiscriminateMultiItemLibraryAcrossMediaTypes()
    {
        var items = new (string Id, bool IsShow, bool Local, bool Watched, string[] Genres, int? Rating)[]
        {
            ("movie-watched-local-9", false, true, true, ["Action", "Sci-Fi"], 9),
            ("movie-unwatched-cloud-7", false, false, false, ["Drama"], 7),
            ("show-watched-local-unrated", true, true, true, ["Sci-Fi"], null),
            ("show-unwatched-cloud-9", true, false, false, ["Comedy"], 9),
        };

        string[] ApplySlice(LibraryNavigationFilter filter) =>
            items
                .Where(item =>
                    (filter.MediaTypeFilter == "all" ||
                     (filter.MediaTypeFilter == "movies" && !item.IsShow) ||
                     (filter.MediaTypeFilter == "shows" && item.IsShow)) &&
                    LibraryFilterPolicy.Matches(
                        hasLocalFile: item.Local,
                        watched: item.Watched,
                        isExcluded: false,
                        genres: item.Genres,
                        year: 2022,
                        needsReviewOrPending: false,
                        localFilter: filter.LocalFilter,
                        watchedFilter: filter.WatchedFilter,
                        excludedFilter: LibraryTriFilter.Exclude,
                        selectedGenre: filter.Genre,
                        yearRange: filter.YearRange,
                        matchFilter: LibraryMatchFilter.All,
                        userRating: item.Rating,
                        ratedOnly: filter.RatedOnly,
                        selectedPersonalRating: filter.PersonalRating))
                .Select(item => item.Id)
                .ToArray();

        Assert.Equal(["movie-watched-local-9", "show-watched-local-unrated"], ApplySlice(LibraryNavigationFilter.ForWatchedAll()));
        Assert.Equal(["movie-watched-local-9"], ApplySlice(LibraryNavigationFilter.ForWatchedMovies()));
        Assert.Equal(["show-watched-local-unrated", "show-unwatched-cloud-9"], ApplySlice(LibraryNavigationFilter.ForTvShows()));
        Assert.Equal(["movie-watched-local-9", "movie-unwatched-cloud-7", "show-unwatched-cloud-9"], ApplySlice(LibraryNavigationFilter.ForRatedAll()));
        Assert.Equal(["movie-watched-local-9"], ApplySlice(LibraryNavigationFilter.ForLocalMovies()));
        Assert.Equal(["show-watched-local-unrated"], ApplySlice(LibraryNavigationFilter.ForLocalTvShows()));
        Assert.Equal(["movie-watched-local-9", "show-watched-local-unrated"], ApplySlice(LibraryNavigationFilter.ForGenre("Sci-Fi")!));
        Assert.Equal(["movie-watched-local-9", "show-unwatched-cloud-9"], ApplySlice(LibraryNavigationFilter.ForPersonalRating(9)!));
    }
}
