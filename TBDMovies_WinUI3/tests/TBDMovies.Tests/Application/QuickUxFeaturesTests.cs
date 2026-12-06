using System.Text.Json;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Media.Discovery;
using TBDMovies.Domain.Metadata;
using TBDMovies.Infrastructure.Persistence;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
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

    [Fact]
    public void GlobalSearchService_matches_genres_and_file_paths_with_clean_ranking_and_subtitles()
    {
        var entries = new[]
        {
            new GlobalSearchEntry(
                GlobalSearchEntryKind.Movie, 1, "Action Jackson", null, null, 1988, "Movie",
                Genres: ["Comedy"], FilePaths: [@"D:\Movies\action_jackson.mkv"]),
            new GlobalSearchEntry(
                GlobalSearchEntryKind.Movie, 2, "Last Action Hero", null, null, 1993, "Movie",
                Genres: ["Adventure"]),
            new GlobalSearchEntry(
                GlobalSearchEntryKind.Movie, 3, "Mad Max", null, null, 2015, "Movie",
                Genres: ["Action", "Sci-Fi"]),
            new GlobalSearchEntry(
                GlobalSearchEntryKind.Show, 4, "24", null, null, 2001, "TV Show",
                Genres: ["Live Action Drama"]),
            new GlobalSearchEntry(
                GlobalSearchEntryKind.Movie, 5, "Untitled Clip", null, null, 2021, "Movie",
                FilePaths: [@"D:\Clips\action_trailer_4k.mp4"]),
            new GlobalSearchEntry(
                GlobalSearchEntryKind.Show, 6, "Mystery Tape", null, null, 2020, "TV Show",
                FilePaths: ["/mnt/media/archive/best_action_scene.mkv"]),
            new GlobalSearchEntry(
                GlobalSearchEntryKind.Movie, 7, "Folder Match Only", null, null, 2019, "Movie",
                FilePaths: [@"D:\Archive\Action\disc1.mkv"]),
        };

        var results = GlobalSearchService.SearchWithContext("action", entries);

        Assert.Equal([1, 2, 3, 4, 5, 6, 7], results.Select(r => r.Entry.Id).ToArray());

        Assert.Equal(GlobalSearchMatchReason.Title, results[0].MatchReason);
        Assert.Equal("Movie · 1988", GlobalSearchService.FormatSubtitle(results[0]));

        Assert.Equal(GlobalSearchMatchReason.Genre, results[2].MatchReason);
        Assert.Equal("Movie · 2015 · Action", GlobalSearchService.FormatSubtitle(results[2]));

        Assert.Equal(GlobalSearchMatchReason.FileName, results[4].MatchReason);
        Assert.Equal("Movie · 2021 · action_trailer_4k.mp4", GlobalSearchService.FormatSubtitle(results[4]));

        Assert.Equal(GlobalSearchMatchReason.FileName, results[5].MatchReason);
        Assert.Equal("TV Show · 2020 · best_action_scene.mkv", GlobalSearchService.FormatSubtitle(results[5]));

        Assert.Equal(GlobalSearchMatchReason.FilePath, results[6].MatchReason);
        Assert.Equal(@"Movie · 2019 · Action\disc1.mkv", GlobalSearchService.FormatSubtitle(results[6]));
    }

    [Fact]
    public void GlobalSearchService_handles_edge_cases_for_genres_and_file_paths()
    {
        var entries = new[]
        {
            new GlobalSearchEntry(
                GlobalSearchEntryKind.Movie, 1, "Noir Film", null, null, 2020, "Movie",
                Genres: [null!, "   ", "Film-Noir"],
                FilePaths: [null!, "   ", @"D:\Movies\2020_rip.mkv"]),
            new GlobalSearchEntry(
                GlobalSearchEntryKind.CustomList, 2, "Weekend Watch", null, null, null, "List",
                Genres: null,
                FilePaths: null),
        };

        // Year (rank 6) outranks filename substring (rank 10)
        var yearMatch = GlobalSearchService.SearchWithContext("2020", entries);
        Assert.Single(yearMatch);
        Assert.Equal(GlobalSearchMatchReason.Year, yearMatch[0].MatchReason);

        // Genre substring match when no title/year matches
        var genreMatch = GlobalSearchService.SearchWithContext("noir", entries);
        Assert.Single(genreMatch);
        Assert.Equal(GlobalSearchMatchReason.Title, genreMatch[0].MatchReason);

        var subGenreMatch = GlobalSearchService.SearchWithContext("Film-Noir", entries);
        Assert.Single(subGenreMatch);
        Assert.Equal(GlobalSearchMatchReason.Genre, subGenreMatch[0].MatchReason);
        Assert.Equal("Movie · 2020 · Film-Noir", GlobalSearchService.FormatSubtitle(subGenreMatch[0]));

        // Discriminating negative cases
        Assert.Empty(GlobalSearchService.SearchWithContext("Horror", entries));
        Assert.Empty(GlobalSearchService.SearchWithContext("noir", entries, maxResults: 0));
        Assert.Empty(GlobalSearchService.SearchWithContext("rip", Array.Empty<GlobalSearchEntry>()));
    }

    [Fact]
    public void GlobalSearchService_matches_arabic_genres_with_or_without_hamza()
    {
        var entries = new[]
        {
            new GlobalSearchEntry(
                GlobalSearchEntryKind.Movie, 10, "Mad Max", "ماد ماكس", "Mad Max", 2015, "فيلم",
                Genres: ["أكشن", "Action", "إثارة", "Thriller"]),
            new GlobalSearchEntry(
                GlobalSearchEntryKind.Movie, 11, "The Godfather", "العراب", "The Godfather", 1972, "فيلم",
                Genres: ["دراما", "Drama"]),
        };

        var actionWithoutHamza = GlobalSearchService.SearchWithContext("اكشن", entries);
        Assert.Single(actionWithoutHamza);
        Assert.Equal(10, actionWithoutHamza[0].Entry.Id);
        Assert.Equal(GlobalSearchMatchReason.Genre, actionWithoutHamza[0].MatchReason);
        Assert.Equal("فيلم · 2015 · أكشن", GlobalSearchService.FormatSubtitle(actionWithoutHamza[0]));

        var thrillerWithoutHamza = GlobalSearchService.SearchWithContext("اثارة", entries);
        Assert.Single(thrillerWithoutHamza);
        Assert.Equal(10, thrillerWithoutHamza[0].Entry.Id);

        var dramaArabic = GlobalSearchService.SearchWithContext("دراما", entries);
        Assert.Single(dramaArabic);
        Assert.Equal(11, dramaArabic[0].Entry.Id);
    }

    [Fact]
    public void GlobalSearchService_ranks_deterministically_by_year_kind_and_id_on_tie()
    {
        var entries = new[]
        {
            new GlobalSearchEntry(GlobalSearchEntryKind.Show, 20, "Same", null, null, 2020, "TV Show"),
            new GlobalSearchEntry(GlobalSearchEntryKind.Movie, 30, "Same", null, null, 2020, "Movie"),
            new GlobalSearchEntry(GlobalSearchEntryKind.Movie, 10, "Same", null, null, 2020, "Movie"),
            new GlobalSearchEntry(GlobalSearchEntryKind.Movie, 99, "Same", null, null, 2010, "Movie"),
        };

        var results = GlobalSearchService.SearchWithContext("Same", entries);
        Assert.Equal([99, 10, 30, 20], results.Select(r => r.Entry.Id).ToArray());
    }

    [Fact]
    public void LibraryExportFormatter_FormatJson_ignores_out_of_range_ratings_and_FormatText_uses_generatedAt()
    {
        var rows = new[]
        {
            new LibraryExportFormatter.ExportRow("Movie", "Low", null, null, 2020, "1", true, 0, false, false, []),
            new LibraryExportFormatter.ExportRow("Movie", "High", null, null, 2021, "2", true, 11, false, false, []),
            new LibraryExportFormatter.ExportRow("Movie", "Valid", null, null, 2022, "3", true, 8, false, false, []),
        };

        var json = LibraryExportFormatter.FormatJson(rows, DateTimeOffset.Parse("2026-12-06T00:00:00Z"));
        using var doc = JsonDocument.Parse(json);
        var items = doc.RootElement.GetProperty("items");
        Assert.Equal(JsonValueKind.Null, items[0].GetProperty("personalRating").ValueKind);
        Assert.Equal(JsonValueKind.Null, items[1].GetProperty("personalRating").ValueKind);
        Assert.Equal(8, items[2].GetProperty("personalRating").GetInt32());

        var text = LibraryExportFormatter.FormatText(rows, [], new DateTimeOffset(2026, 12, 6, 14, 30, 45, TimeSpan.Zero));
        Assert.Contains("Generated: 2026-12-06 14:30:45", text);
    }

    [Fact]
    public void GlobalSearchService_matches_collections_and_supports_smart_query_tokens()
    {
        var entries = new[]
        {
            new GlobalSearchEntry(
                GlobalSearchEntryKind.Movie, 1, "Toy Story", null, null, 1995, "Movie",
                Genres: ["Animation"],
                CollectionName: "Toy Story Collection",
                RuntimeMinutes: 81,
                IsWatched: true),
            new GlobalSearchEntry(
                GlobalSearchEntryKind.Movie, 2, "Toy Story 2", null, null, 1999, "Movie",
                Genres: ["Animation"],
                CollectionName: "Toy Story Collection",
                RuntimeMinutes: 92,
                IsWatched: false),
            new GlobalSearchEntry(
                GlobalSearchEntryKind.Movie, 3, "Oppenheimer", null, null, 2023, "Movie",
                Genres: ["Drama"],
                CollectionName: null,
                RuntimeMinutes: 180,
                IsWatched: false),
            new GlobalSearchEntry(
                GlobalSearchEntryKind.CustomList, 10, "Weekend Favorites", null, null, null, "List"),
        };

        var plainCollection = GlobalSearchService.SearchWithContext("Story Collection", entries);
        Assert.Equal(2, plainCollection.Count);
        Assert.Equal(GlobalSearchMatchReason.Collection, plainCollection[0].MatchReason);
        Assert.Equal("Movie · 1995 · Toy Story Collection", GlobalSearchService.FormatSubtitle(plainCollection[0]));

        var unwatchedShort = GlobalSearchService.Search("unwatched: <95m", entries);
        Assert.Single(unwatchedShort);
        Assert.Equal(2, unwatchedShort[0].Id);

        var longMovies = GlobalSearchService.Search(">120m", entries);
        Assert.Single(longMovies);
        Assert.Equal(3, longMovies[0].Id);

        var collectionPrefix = GlobalSearchService.SearchWithContext("collection:toy", entries);
        Assert.Equal(2, collectionPrefix.Count);
        Assert.All(collectionPrefix, r => Assert.Equal(GlobalSearchMatchReason.Collection, r.MatchReason));

        var listPrefix = GlobalSearchService.Search("list:weekend", entries);
        Assert.Single(listPrefix);
        Assert.Equal(GlobalSearchEntryKind.CustomList, listPrefix[0].Kind);
        Assert.Equal(10, listPrefix[0].Id);
    }

    [Fact]
    public void LibraryService_exposes_collection_runtime_and_bulk_active_playback_progress()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"tbd_test_bulk_prog_{Guid.NewGuid():N}.db");
        var connStr = $"Data Source={dbPath}";
        try
        {
            new DatabaseMigrator(connStr).Migrate();
            using var connection = SqliteConnections.Open(connStr);

            var movieRepo = new MovieRepository(connection);
            var mediaFileRepo = new MediaFileRepository(connection);
            var personalRepo = new PersonalLibraryRepository(connStr);
            var service = new LibraryService(movieRepo, mediaFileRepo, personalRepo);

            var now = DateTimeOffset.UtcNow;
            var movie1 = movieRepo.Create(new MovieCatalogData(
                provider: "tmdb", externalId: "501", title: "Dune", originalTitle: null, year: 2021, overview: null,
                genres: ["Sci-Fi"], runtimeMinutes: 155, rating: 8.0, posterReference: null, metadataStatus: MetadataStatus.Ready,
                collectionId: 726871, collectionName: "Dune Collection"), now);
            var movie2 = movieRepo.Create(new MovieCatalogData(
                provider: "tmdb", externalId: "502", title: "Short Film", originalTitle: null, year: 2022, overview: null,
                genres: ["Drama"], runtimeMinutes: 45, rating: 7.0, posterReference: null, metadataStatus: MetadataStatus.Ready), now);

            var file1 = mediaFileRepo.Add(new VerifiedMediaFileFacts(
                Path.Combine(Path.GetTempPath(), "dune.mkv"), 1_000_000, ".mkv", "1080p", "x264", "BluRay", now), movie1.Id);
            var file2 = mediaFileRepo.Add(new VerifiedMediaFileFacts(
                Path.Combine(Path.GetTempPath(), "short.mkv"), 500_000, ".mkv", "1080p", "x264", "WEB", now), movie2.Id);

            personalRepo.SavePlaybackProgress(file1.Id, 1200, 9300, now);
            personalRepo.SavePlaybackProgress(file2.Id, 0, 2700, now);

            var movies = service.ListMovies();
            var duneItem = Assert.Single(movies, m => m.Id == movie1.Id);
            Assert.Equal(726871, duneItem.CollectionId);
            Assert.Equal("Dune Collection", duneItem.CollectionName);
            Assert.Equal(155, duneItem.RuntimeMinutes);

            var progress = service.ListActivePlaybackProgress();
            Assert.Single(progress);
            Assert.True(progress.TryGetValue(movie1.Id, out var duneProg));
            Assert.Equal(1200, duneProg.PositionSeconds);
            Assert.Equal(9300, duneProg.DurationSeconds);
            Assert.False(progress.ContainsKey(movie2.Id));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
        }
    }
}
