using System.Text.Json;
using TBDMovies.Application.Services;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class QuickUxFeaturesTests
{
    [Fact]
    public void LibraryExportFormatter_FormatCsv_escapes_quotes_commas_newlines_and_preserves_bilingual_and_personal_fields()
    {
        var rows = new[]
        {
            new LibraryExportFormatter.ExportRow(
                Kind: "Movie",
                Title: "Inception, \"The Dream\"\nLine2",
                EnglishTitle: "Inception",
                ArabicTitle: "استهلال",
                Year: 2010,
                TmdbId: "27205",
                Watched: true,
                PersonalRating: 9,
                Favorite: true,
                Watchlist: false,
                Genres: ["Sci-Fi", "Action"]),
            new LibraryExportFormatter.ExportRow(
                Kind: "TV Show",
                Title: "Breaking Bad",
                EnglishTitle: "Breaking Bad",
                ArabicTitle: "اختلال ضال",
                Year: 2008,
                TmdbId: "1396",
                Watched: false,
                PersonalRating: null,
                Favorite: false,
                Watchlist: true,
                Genres: ["Drama"],
                SeasonsCount: 5,
                EpisodesCount: 62,
                WatchedEpisodesCount: 10),
        };

        var csv = LibraryExportFormatter.FormatCsv(rows);

        Assert.StartsWith("Kind,Title,EnglishTitle,ArabicTitle,Year,TmdbId,Watched,PersonalRating,Favorite,Watchlist,Genres,SeasonsCount,EpisodesCount,WatchedEpisodesCount", csv);
        Assert.Contains("\"Inception, \"\"The Dream\"\"\nLine2\"", csv);
        Assert.Contains("استهلال", csv);
        Assert.Contains(",Yes,9,Yes,No,", csv);
        Assert.Contains("5,62,10", csv);
    }

    [Fact]
    public void LibraryExportFormatter_FormatJson_handles_multi_item_movies_shows_and_null_normalization()
    {
        var rows = new[]
        {
            new LibraryExportFormatter.ExportRow(
                Kind: "Movie",
                Title: "الفيل الأزرق",
                EnglishTitle: "The Blue Elephant",
                ArabicTitle: "الفيل الأزرق",
                Year: 2014,
                TmdbId: "281548",
                Watched: true,
                PersonalRating: 8,
                Favorite: true,
                Watchlist: false,
                Genres: ["Mystery"]),
            new LibraryExportFormatter.ExportRow(
                Kind: "TV Show",
                Title: "Local Show",
                EnglishTitle: "Local Show",
                ArabicTitle: null,
                Year: 0,
                TmdbId: "   ",
                Watched: false,
                PersonalRating: null,
                Favorite: false,
                Watchlist: true,
                Genres: [],
                SeasonsCount: 2,
                EpisodesCount: 20,
                WatchedEpisodesCount: 5),
        };

        var json = LibraryExportFormatter.FormatJson(rows, DateTimeOffset.Parse("2026-12-06T00:00:00Z"));
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal(2, root.GetProperty("totalCount").GetInt32());

        var movie = root.GetProperty("items")[0];
        Assert.Equal("الفيل الأزرق", movie.GetProperty("arabicTitle").GetString());
        Assert.Equal(8, movie.GetProperty("personalRating").GetInt32());
        Assert.True(movie.GetProperty("favorite").GetBoolean());

        var show = root.GetProperty("items")[1];
        Assert.Equal("TV Show", show.GetProperty("kind").GetString());
        Assert.Equal(JsonValueKind.Null, show.GetProperty("year").ValueKind);
        Assert.Equal(JsonValueKind.Null, show.GetProperty("tmdbId").ValueKind);
        Assert.Equal(JsonValueKind.Null, show.GetProperty("personalRating").ValueKind);
        Assert.Equal(2, show.GetProperty("seasonsCount").GetInt32());
        Assert.Equal(20, show.GetProperty("episodesCount").GetInt32());
        Assert.Equal(5, show.GetProperty("watchedEpisodesCount").GetInt32());
    }

    [Fact]
    public void LibraryExportFormatter_FormatText_includes_personal_rating_only_when_present()
    {
        var movies = new[]
        {
            new LibraryExportFormatter.ExportRow("Movie", "Inception", "Inception", null, 2010, "27205", true, 9, false, false, []),
            new LibraryExportFormatter.ExportRow("Movie", "Tenet", "Tenet", null, 2020, "577922", false, null, false, false, []),
        };
        var shows = new[]
        {
            new LibraryExportFormatter.ExportRow("TV Show", "Dark", "Dark", null, 2017, "70523", true, 10, false, false, [], 3, 26, 26),
        };

        var text = LibraryExportFormatter.FormatText(movies, shows);
        Assert.Contains("Inception (2010) | TMDB ID: 27205 | Watched: Yes | My Rating: 9/10", text);
        Assert.Contains("Tenet (2020) | TMDB ID: 577922 | Watched: No\n", text.Replace("\r\n", "\n"));
        Assert.Contains("Dark (2017) | TMDB ID: 70523 | 3 Seasons, 26 Episodes | Watched: 26/26 watched | My Rating: 10/10", text);
    }

    [Fact]
    public void GlobalSearchService_ranks_prefix_before_substring_and_year_and_respects_maxResults()
    {
        var entries = new[]
        {
            new GlobalSearchEntry(GlobalSearchEntryKind.Movie, 1, "The Dark Knight", "فارس الظلام", "The Dark Knight", 2008, "Movie"),
            new GlobalSearchEntry(GlobalSearchEntryKind.Movie, 2, "Inception", "استهلال", "Inception", 2010, "Movie"),
            new GlobalSearchEntry(GlobalSearchEntryKind.Show, 3, "Breaking Bad", "اختلال ضال", "Breaking Bad", 2008, "TV Show"),
            new GlobalSearchEntry(GlobalSearchEntryKind.CustomList, 4, "Favorites 2008", null, null, null, "List"),
            new GlobalSearchEntry(GlobalSearchEntryKind.Movie, 5, "A Break in Time", null, "A Break in Time", 2022, "Movie"),
            new GlobalSearchEntry(GlobalSearchEntryKind.Movie, 6, null!, "عنوان عربي", "Canonical Match", 2015, "Movie"),
        };

        Assert.Empty(GlobalSearchService.Search("   ", entries));

        // Null Title must not throw and still matches AlternateTitle / CanonicalTitle
        var canonicalMatches = GlobalSearchService.Search("Canonical", entries);
        Assert.Single(canonicalMatches);
        Assert.Equal(6, canonicalMatches[0].Id);

        // Title substring ("Favorites 2008", rank 3) must precede pure Year matches (rank 6)
        var yearMatches = GlobalSearchService.Search("2008", entries);
        Assert.Equal(3, yearMatches.Count);
        Assert.Equal(4, yearMatches[0].Id);

        // Prefix ("Breaking Bad", rank 0) must precede substring ("A Break in Time", rank 3)
        var breakMatches = GlobalSearchService.Search("Break", entries);
        Assert.Equal(2, breakMatches.Count);
        Assert.Equal(3, breakMatches[0].Id);
        Assert.Equal(5, breakMatches[1].Id);

        // Bilingual Arabic match
        var arabicMatches = GlobalSearchService.Search("استهلال", entries);
        Assert.Single(arabicMatches);
        Assert.Equal(2, arabicMatches[0].Id);

        // maxResults respected
        Assert.Single(GlobalSearchService.Search("2008", entries, maxResults: 1));
    }
}
