using System.Text.Json;
using TBDMovies.Application.Services;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class QuickUxFeaturesTests
{
    [Fact]
    public void LibraryExportFormatter_FormatCsv_escapes_fields_and_preserves_bilingual_and_personal_fields()
    {
        var rows = new[]
        {
            new LibraryExportFormatter.ExportRow(
                Kind: "Movie",
                Title: "Inception, The Dream",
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
        var lines = csv.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(3, lines.Length);
        Assert.StartsWith("Kind,Title,EnglishTitle,ArabicTitle,Year,TmdbId,Watched,PersonalRating,Favorite,Watchlist,Genres", lines[0]);
        Assert.Contains("\"Inception, The Dream\"", lines[1]);
        Assert.Contains("استهلال", lines[1]);
        Assert.Contains(",Yes,9,Yes,No,", lines[1]);
        Assert.Contains("5,62,10", lines[2]);
    }

    [Fact]
    public void LibraryExportFormatter_FormatJson_produces_valid_utf8_json_with_arabic_and_ratings()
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
        };

        var json = LibraryExportFormatter.FormatJson(rows, DateTimeOffset.Parse("2026-12-06T00:00:00Z"));
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("totalCount").GetInt32());
        var item = root.GetProperty("items")[0];
        Assert.Equal("الفيل الأزرق", item.GetProperty("arabicTitle").GetString());
        Assert.Equal(8, item.GetProperty("personalRating").GetInt32());
        Assert.True(item.GetProperty("favorite").GetBoolean());
    }

    [Fact]
    public void GlobalSearchService_ranks_prefix_matches_and_matches_bilingual_titles_and_years()
    {
        var entries = new[]
        {
            new GlobalSearchEntry(GlobalSearchEntryKind.Movie, 1, "The Dark Knight", "فارس الظلام", "The Dark Knight", 2008, "Movie"),
            new GlobalSearchEntry(GlobalSearchEntryKind.Movie, 2, "Inception", "استهلال", "Inception", 2010, "Movie"),
            new GlobalSearchEntry(GlobalSearchEntryKind.Show, 3, "Breaking Bad", "اختلال ضال", "Breaking Bad", 2008, "TV Show"),
            new GlobalSearchEntry(GlobalSearchEntryKind.CustomList, 4, "Favorites 2008", null, null, null, "List"),
        };

        Assert.Empty(GlobalSearchService.Search("   ", entries));

        var arabicMatches = GlobalSearchService.Search("استهلال", entries);
        Assert.Single(arabicMatches);
        Assert.Equal(2, arabicMatches[0].Id);

        var yearMatches = GlobalSearchService.Search("2008", entries);
        Assert.Equal(3, yearMatches.Count);

        var prefixMatches = GlobalSearchService.Search("Break", entries);
        Assert.Single(prefixMatches);
        Assert.Equal(GlobalSearchEntryKind.Show, prefixMatches[0].Kind);
    }
}
