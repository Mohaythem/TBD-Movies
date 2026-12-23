using System;
using System.Collections.Generic;
using System.Linq;
using TBDMovies.Application.Dto;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Library.Personal;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class Wave2StatsYearTests
{
    private static MovieListItem MakeMovie(
        int id,
        string title,
        int? year,
        int fileCount = 1,
        bool isMissing = false,
        bool watched = false,
        IReadOnlyList<string>? genres = null,
        int? collectionId = null,
        string? collectionName = null,
        int? runtimeMinutes = 120) =>
        new(
            Id: id,
            Title: title,
            Year: year,
            PosterReference: null,
            IsMissing: isMissing,
            HasPendingMetadata: false,
            FileCount: fileCount,
            Watched: watched,
            Genres: genres,
            CollectionId: collectionId,
            CollectionName: collectionName,
            RuntimeMinutes: runtimeMinutes);

    private static WatchHistoryItem MakeMovieWatch(int id, int movieId, string title, int? year, DateTimeOffset watchedAt) =>
        new(
            Id: id,
            MediaKind: WatchEventMediaKind.Movie,
            MovieId: movieId,
            ShowId: null,
            EpisodeId: null,
            Title: title,
            Year: year,
            ShowTitle: null,
            SeasonNumber: null,
            EpisodeNumber: null,
            ArtworkReference: null,
            BackdropReference: null,
            PosterReference: null,
            WatchedAt: watchedAt,
            IsAvailable: true);

    private static WatchHistoryItem MakeEpisodeWatch(int id, int showId, int episodeId, string title, DateTimeOffset watchedAt) =>
        new(
            Id: id,
            MediaKind: WatchEventMediaKind.Episode,
            MovieId: null,
            ShowId: showId,
            EpisodeId: episodeId,
            Title: title,
            Year: null,
            ShowTitle: "Test Show",
            SeasonNumber: 1,
            EpisodeNumber: episodeId,
            ArtworkReference: null,
            BackdropReference: null,
            PosterReference: null,
            WatchedAt: watchedAt,
            IsAvailable: true);

    [Fact]
    public void Compute_AllTime_AggregatesAvailableYearsRewatchesAndRolling12Months()
    {
        var now = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var movies = new[]
        {
            MakeMovie(1, "The Matrix", 1999, watched: true, genres: new[] { "Sci-Fi", "Action" }, runtimeMinutes: 136),
            MakeMovie(2, "Inception", 2010, watched: true, genres: new[] { "Sci-Fi", "Thriller" }, runtimeMinutes: 148),
            MakeMovie(3, "Unwatched Film", 2022, watched: false, genres: new[] { "Drama" }, runtimeMinutes: 100),
        };

        var events = new[]
        {
            // Matrix watched 3 times across 2023, 2025, 2026 -> 1 initial + 2 rewatches
            MakeMovieWatch(1, 1, "The Matrix", 1999, new DateTimeOffset(2023, 4, 10, 20, 0, 0, TimeSpan.Zero)),
            MakeMovieWatch(2, 1, "The Matrix", 1999, new DateTimeOffset(2025, 8, 5, 20, 0, 0, TimeSpan.Zero)),
            MakeMovieWatch(3, 1, "The Matrix", 1999, new DateTimeOffset(2026, 6, 1, 20, 0, 0, TimeSpan.Zero)),
            // Inception watched once in 2026 -> 1 initial, 0 rewatches
            MakeMovieWatch(4, 2, "Inception", 2010, new DateTimeOffset(2026, 6, 10, 20, 0, 0, TimeSpan.Zero)),
            // Episode 10 watched twice -> 1 initial + 1 rewatch
            MakeEpisodeWatch(5, 100, 10, "Pilot", new DateTimeOffset(2026, 5, 2, 19, 0, 0, TimeSpan.Zero)),
            MakeEpisodeWatch(6, 100, 10, "Pilot", new DateTimeOffset(2026, 6, 12, 19, 0, 0, TimeSpan.Zero)),
        };

        var epRuntimes = new Dictionary<int, int> { [10] = 45 };
        var result = StatsTimeScopeService.Compute(events, movies, StatsTimeScope.AllTime, now, epRuntimes);

        Assert.Equal(new[] { 2026, 2025, 2023 }, result.AvailableYears);
        Assert.Equal(6, result.TotalWatches);
        Assert.Equal(4, result.MovieWatchEvents);
        Assert.Equal(2, result.EpisodeWatchEvents);
        Assert.Equal(2, result.UniqueMoviesWatched);
        Assert.Equal(1, result.UniqueEpisodesWatched);
        Assert.Equal(3, result.RewatchCount); // 2 movie rewatches + 1 episode rewatch
        Assert.Equal(136 * 3 + 148 + 45 * 2, result.EstimatedWatchMinutes);

        // Rolling 12 months ending June 2026: July 2025 .. June 2026
        Assert.Equal(12, result.MonthlyActivity.Count);
        Assert.Equal((2025, 7), (result.MonthlyActivity[0].Year, result.MonthlyActivity[0].Month));
        Assert.Equal((2026, 6), (result.MonthlyActivity[11].Year, result.MonthlyActivity[11].Month));
        Assert.Equal(1, result.MonthlyActivity.Single(m => m.Year == 2025 && m.Month == 8).Count);
        Assert.Equal(1, result.MonthlyActivity.Single(m => m.Year == 2026 && m.Month == 5).Count);
        Assert.Equal(3, result.MonthlyActivity.Single(m => m.Year == 2026 && m.Month == 6).Count);
        Assert.Equal(100.0, result.MonthlyActivity.Single(m => m.Year == 2026 && m.Month == 6).PercentOfMax);
    }

    [Fact]
    public void Compute_SelectedYear_ProducesJanToDecBreakdownAndCrossYearRewatchCount()
    {
        var now = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var movies = new[]
        {
            MakeMovie(1, "Old Favorite", 1995, watched: true, genres: new[] { "Drama" }, runtimeMinutes: 110),
            MakeMovie(2, "New Discovery", 2024, watched: true, genres: new[] { "Comedy" }, runtimeMinutes: 95),
            MakeMovie(3, "Other Year Film", 1984, watched: true, genres: new[] { "Horror" }, runtimeMinutes: 105),
        };

        var events = new[]
        {
            // Movie 1 first watched in 2024, rewatched in Mar 2025 -> counts as rewatch in 2025!
            MakeMovieWatch(1, 1, "Old Favorite", 1995, new DateTimeOffset(2024, 11, 1, 20, 0, 0, TimeSpan.Zero)),
            MakeMovieWatch(2, 1, "Old Favorite", 1995, new DateTimeOffset(2025, 3, 14, 20, 0, 0, TimeSpan.Zero)),
            // Movie 2 first watched in Mar 2025 and rewatched in Nov 2025 -> 1 initial + 1 rewatch in 2025
            MakeMovieWatch(3, 2, "New Discovery", 2024, new DateTimeOffset(2025, 3, 20, 20, 0, 0, TimeSpan.Zero)),
            MakeMovieWatch(4, 2, "New Discovery", 2024, new DateTimeOffset(2025, 11, 2, 20, 0, 0, TimeSpan.Zero)),
            // Movie 3 watched only in 2026 -> excluded from 2025 scope
            MakeMovieWatch(5, 3, "Other Year Film", 1984, new DateTimeOffset(2026, 1, 5, 20, 0, 0, TimeSpan.Zero)),
        };

        var result = StatsTimeScopeService.Compute(events, movies, StatsTimeScope.Year(2025), now);

        Assert.Equal(3, result.TotalWatches);
        Assert.Equal(2, result.UniqueMoviesWatched);
        Assert.Equal(2, result.RewatchCount); // Movie 1 (cross-year) + Movie 2 (second watch in 2025)
        Assert.Equal(110 + 95 * 2, result.EstimatedWatchMinutes);

        // 12 months Jan..Dec 2025
        Assert.Equal(12, result.MonthlyActivity.Count);
        Assert.Equal(Enumerable.Range(1, 12).ToArray(), result.MonthlyActivity.Select(m => m.Month).ToArray());
        Assert.All(result.MonthlyActivity, m => Assert.Equal(2025, m.Year));
        Assert.Equal(2, result.MonthlyActivity[2].Count); // March
        Assert.Equal(100.0, result.MonthlyActivity[2].PercentOfMax);
        Assert.Equal(1, result.MonthlyActivity[10].Count); // November
        Assert.Equal(50.0, result.MonthlyActivity[10].PercentOfMax);
        Assert.Equal(0, result.MonthlyActivity[0].Count); // January

        // Scoped genres & decades exclude 2026-only Movie 3 (Horror / 1980s)
        Assert.DoesNotContain(result.TopGenres, g => g.Genre == "Horror");
        Assert.Contains(result.TopGenres, g => g.Genre == "Drama");
        Assert.Contains(result.TopGenres, g => g.Genre == "Comedy");
        Assert.Equal(new[] { 2020, 1990 }, result.DecadeBreakdown.Select(d => d.Decade).ToArray());
    }

    [Fact]
    public void Compute_Last30Days_ExcludesOlderEvents()
    {
        var now = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var movies = new[]
        {
            MakeMovie(1, "Recent Movie", 2025, watched: true, runtimeMinutes: 100),
            MakeMovie(2, "Old Movie", 2020, watched: true, runtimeMinutes: 120),
        };

        var events = new[]
        {
            MakeMovieWatch(1, 1, "Recent Movie", 2025, now.AddDays(-5)),
            MakeMovieWatch(2, 2, "Old Movie", 2020, now.AddDays(-31)),
        };

        var result = StatsTimeScopeService.Compute(events, movies, StatsTimeScope.Last30Days, now);

        Assert.Equal(1, result.TotalWatches);
        Assert.Equal(1, result.UniqueMoviesWatched);
        Assert.Equal(100, result.EstimatedWatchMinutes);
    }

    [Fact]
    public void Compute_CollectionsProgress_IncludesOwnedOrWatchedAndExcludesUnownedUnwatched()
    {
        var movies = new[]
        {
            // Collection A: 2 of 3 watched, 2 owned -> in-progress (66.7%)
            MakeMovie(1, "LOTR 1", 2001, fileCount: 1, watched: true, collectionId: 10, collectionName: "Lord of the Rings"),
            MakeMovie(2, "LOTR 2", 2002, fileCount: 1, watched: true, collectionId: 10, collectionName: "Lord of the Rings"),
            MakeMovie(3, "LOTR 3", 2003, fileCount: 0, watched: false, collectionId: 10, collectionName: "Lord of the Rings"),

            // Collection B: 2 of 2 watched, 2 owned -> completed (100%)
            MakeMovie(4, "Dune 1", 2021, fileCount: 1, watched: true, collectionId: 20, collectionName: "Dune Collection"),
            MakeMovie(5, "Dune 2", 2024, fileCount: 1, watched: true, collectionId: 20, collectionName: "Dune Collection"),

            // Collection C: 0 watched, 1 owned -> included (0%)
            MakeMovie(6, "Alien 1", 1979, fileCount: 1, watched: false, collectionId: 30, collectionName: "Alien Anthology"),
            MakeMovie(7, "Alien 2", 1986, fileCount: 0, watched: false, collectionId: 30, collectionName: "Alien Anthology"),

            // Collection D: 0 watched, 0 owned (cloud-only unwatched) -> excluded!
            MakeMovie(8, "Cloud Only 1", 2020, fileCount: 0, watched: false, collectionId: 40, collectionName: "Unowned Saga"),

            // Standalone movie without collection -> excluded!
            MakeMovie(9, "Standalone", 2015, fileCount: 1, watched: true, collectionId: null, collectionName: null),
        };

        var result = StatsTimeScopeService.Compute(Array.Empty<WatchHistoryItem>(), movies, StatsTimeScope.AllTime);

        Assert.Equal(3, result.CollectionsProgress.Count);
        Assert.DoesNotContain(result.CollectionsProgress, c => c.CollectionName == "Unowned Saga");

        // In-progress collection comes first
        Assert.Equal("Lord of the Rings", result.CollectionsProgress[0].CollectionName);
        Assert.Equal(2, result.CollectionsProgress[0].WatchedCount);
        Assert.Equal(3, result.CollectionsProgress[0].TotalCount);
        Assert.Equal(2, result.CollectionsProgress[0].OwnedCount);
        Assert.Equal(66.7, result.CollectionsProgress[0].PercentComplete);

        // Completed collection next
        Assert.Equal("Dune Collection", result.CollectionsProgress[1].CollectionName);
        Assert.Equal(100.0, result.CollectionsProgress[1].PercentComplete);

        // Owned-but-unwatched collection last
        Assert.Equal("Alien Anthology", result.CollectionsProgress[2].CollectionName);
        Assert.Equal(0, result.CollectionsProgress[2].WatchedCount);
        Assert.Equal(2, result.CollectionsProgress[2].TotalCount);
        Assert.Equal(0.0, result.CollectionsProgress[2].PercentComplete);
    }

    [Fact]
    public void StatsTimeScope_Year_ThrowsOnInvalidYear()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => StatsTimeScope.Year(1800));
        Assert.Throws<ArgumentOutOfRangeException>(() => StatsTimeScope.Year(10000));
    }

    [Fact]
    public void LibraryFilterPolicy_DecadeFavoritesAndWatchlist_DiscriminateMultiItemLibrary()
    {
        var library = new[]
        {
            (Id: "m-1989-fav", Year: 1989, IsFav: true, InWatchlist: false),
            (Id: "m-1990-wl", Year: 1990, IsFav: false, InWatchlist: true),
            (Id: "m-1999-fav-wl", Year: 1999, IsFav: true, InWatchlist: true),
            (Id: "m-2000-none", Year: 2000, IsFav: false, InWatchlist: false),
        };

        string[] Apply(LibraryNavigationFilter filter) =>
            library
                .Where(item => LibraryFilterPolicy.Matches(
                    hasLocalFile: true,
                    watched: true,
                    isExcluded: false,
                    genres: Array.Empty<string>(),
                    year: item.Year,
                    needsReviewOrPending: false,
                    localFilter: filter.LocalFilter,
                    watchedFilter: filter.WatchedFilter,
                    excludedFilter: LibraryTriFilter.Exclude,
                    selectedGenre: filter.Genre,
                    yearRange: filter.YearRange,
                    matchFilter: LibraryMatchFilter.All,
                    userRating: null,
                    ratedOnly: filter.RatedOnly,
                    selectedPersonalRating: filter.PersonalRating,
                    selectedDecade: filter.Decade,
                    isFavorite: item.IsFav,
                    favoritesOnly: filter.FavoritesOnly,
                    inWatchlist: item.InWatchlist,
                    watchlistOnly: filter.WatchlistOnly))
                .Select(i => i.Id)
                .ToArray();

        // Decade normalization & inclusive [decade, decade + 9] bounds
        var decade1990s = LibraryNavigationFilter.ForDecade(1995);
        Assert.NotNull(decade1990s);
        Assert.Equal(1990, decade1990s!.Decade);
        Assert.Equal(new[] { "m-1990-wl", "m-1999-fav-wl" }, Apply(decade1990s));
        Assert.Null(LibraryNavigationFilter.ForDecade(1700));

        // Favorites filter
        var favFilter = LibraryNavigationFilter.ForFavorites();
        Assert.True(favFilter.FavoritesOnly);
        Assert.Equal(new[] { "m-1989-fav", "m-1999-fav-wl" }, Apply(favFilter));

        // Watchlist filter
        var wlFilter = LibraryNavigationFilter.ForWatchlist();
        Assert.True(wlFilter.WatchlistOnly);
        Assert.Equal(new[] { "m-1990-wl", "m-1999-fav-wl" }, Apply(wlFilter));

        // Collection factory
        var colFilter = LibraryNavigationFilter.ForCollection("  The Matrix Collection  ");
        Assert.NotNull(colFilter);
        Assert.Equal("movies", colFilter!.MediaTypeFilter);
        Assert.Equal("The Matrix Collection", colFilter.Collection);
        Assert.Null(LibraryNavigationFilter.ForCollection("   "));
    }
}
