using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Personal;
using TBDMovies.Infrastructure.Persistence;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class HistoricalBugPropertyTests
{
    private static readonly char[] AlefVariants = ['ا', 'أ', 'إ', 'آ'];

    private sealed class InMemorySettingsRepository : ISettingsRepository
    {
        private readonly Dictionary<string, string?> _values = new(StringComparer.OrdinalIgnoreCase);

        public string? Get(string key) => _values.TryGetValue(key, out var val) ? val : null;

        public void Set(string key, string value, DateTimeOffset updatedAt) => _values[key] = value;

        public void Set(string key, string? value) => _values[key] = value;

        public void Delete(string key) => _values.Remove(key);
    }

    private static string NextToken(Random rng, int minLen = 3, int maxLen = 10)
    {
        const string chars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
        int len = rng.Next(minLen, maxLen + 1);
        var buf = new char[len];
        for (int i = 0; i < len; i++)
        {
            buf[i] = chars[rng.Next(chars.Length)];
        }
        return new string(buf);
    }

    private static string NextArabicWord(Random rng, int minLen = 4, int maxLen = 9)
    {
        const string letters = "بتثجحخدذرزسشصضطظعغفقكلمنهوي";
        int len = rng.Next(minLen, maxLen + 1);
        var buf = new char[len];
        for (int i = 0; i < len; i++)
        {
            buf[i] = rng.NextDouble() < 0.35
                ? AlefVariants[rng.Next(AlefVariants.Length)]
                : letters[rng.Next(letters.Length)];
        }
        return new string(buf);
    }

    private static string ReplaceAlefs(string input, char targetAlef)
    {
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            sb.Append(Array.IndexOf(AlefVariants, ch) >= 0 ? targetAlef : ch);
        }
        return sb.ToString();
    }

    private static (
        string DbPath,
        SqliteConnection Connection,
        MovieRepository Movies,
        TvShowRepository Shows,
        PersonalLibraryRepository Personal,
        ShowPersonalLibraryRepository ShowPersonal,
        ExternalCsvListImportService Service) CreateCsvFixture()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"tbd_prop_csv_{Guid.NewGuid():N}.db");
        var connStr = $"Data Source={dbPath}";
        new DatabaseMigrator(connStr).Migrate();
        var connection = SqliteConnections.Open(connStr);

        using var fkCmd = connection.CreateCommand();
        fkCmd.CommandText = "PRAGMA foreign_keys;";
        Assert.Equal(1L, Convert.ToInt64(fkCmd.ExecuteScalar(), CultureInfo.InvariantCulture));

        var movies = new MovieRepository(connection);
        var shows = new TvShowRepository(connection);
        var personal = new PersonalLibraryRepository(connStr);
        var showPersonal = new ShowPersonalLibraryRepository(connStr);
        var service = new ExternalCsvListImportService(movies, shows, personal, showPersonal);

        return (dbPath, connection, movies, shows, personal, showPersonal, service);
    }

    private static void CleanupCsvFixture(string dbPath, SqliteConnection connection)
    {
        connection.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }
        }
        catch
        {
        }
    }

    // =========================================================================
    // 1. MediaFolderConfigCodec round-trip & malformed JSON
    // =========================================================================

    [Theory]
    [InlineData(1)]
    [InlineData(42)]
    [InlineData(1337)]
    [InlineData(9001)]
    [InlineData(2026)]
    public void MediaFolderConfigCodec_RoundTrip_IsIdempotentPreservesOrderAndMetadata(int seed)
    {
        var rng = new Random(seed);
        var kinds = Enum.GetValues<MediaFolderKind>();

        for (int trial = 0; trial < 25; trial++)
        {
            int count = rng.Next(1, 20);
            var basePaths = Enumerable.Range(0, Math.Max(1, count / 2 + 1))
                .Select(_ => $"/media/{NextToken(rng, 3, 8)}/{NextToken(rng, 3, 8)}")
                .ToArray();

            var input = new List<MediaFolderEntry>(count);
            for (int i = 0; i < count; i++)
            {
                var rawPath = basePaths[rng.Next(basePaths.Length)];
                if (rng.NextDouble() < 0.3)
                {
                    rawPath = $"  {rawPath.ToUpperInvariant()}  ";
                }
                else if (rng.NextDouble() < 0.3)
                {
                    rawPath = rawPath.ToLowerInvariant();
                }

                input.Add(new MediaFolderEntry(
                    Path: rawPath,
                    Kind: kinds[rng.Next(kinds.Length)],
                    Enabled: rng.Next(2) == 0));
            }

            var serialized1 = MediaFolderConfigCodec.Serialize(input);
            var parsed1 = MediaFolderConfigCodec.Parse(serialized1);
            var serialized2 = MediaFolderConfigCodec.Serialize(parsed1);
            var parsed2 = MediaFolderConfigCodec.Parse(serialized2);

            Assert.Equal(parsed1, parsed2);
            Assert.Equal(serialized1, serialized2);

            // Duplicates merge rather than first-occurrence-wins: first trimmed
            // path wins, a specific kind beats Auto, enabled fails closed (AND).
            var expectedUnique = new List<MediaFolderEntry>();
            var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in input)
            {
                var trimmed = entry.Path.Trim();
                if (seen.TryGetValue(trimmed, out var existingIndex))
                {
                    var existing = expectedUnique[existingIndex];
                    expectedUnique[existingIndex] = existing with
                    {
                        Enabled = existing.Enabled && entry.Enabled,
                        Kind = existing.Kind == MediaFolderKind.Auto ? entry.Kind : existing.Kind
                    };
                }
                else
                {
                    seen[trimmed] = expectedUnique.Count;
                    expectedUnique.Add(entry with { Path = trimmed });
                }
            }

            Assert.Equal(expectedUnique, parsed1);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(42)]
    [InlineData(1337)]
    [InlineData(9001)]
    [InlineData(2026)]
    public void MediaFolderConfigCodec_MalformedJson_NeverEmitsRawJsonAndAlwaysInvokesOnError(int seed)
    {
        var rng = new Random(seed);
        string[] malformedSamples =
        [
            "[",
            "{",
            "[{\"path\":\"C:/Movies\",",
            "{\"path\":\"C:/Movies\",\"enabled\":",
            "[{\"path\":",
            "{not-valid-json}",
            "[1, 2, ",
            "[\"C:/A\", \"C:/B\"",
        ];

        for (int trial = 0; trial < 25; trial++)
        {
            var baseSample = malformedSamples[rng.Next(malformedSamples.Length)];
            var prefix = new string(' ', rng.Next(0, 4));
            var suffix = rng.NextDouble() < 0.5 ? NextToken(rng, 1, 6) : string.Empty;
            var malformed = prefix + baseSample + suffix;
            if (!malformed.TrimStart().StartsWith('[') && !malformed.TrimStart().StartsWith('{'))
            {
                malformed = "[" + malformed;
            }

            int errorCount = 0;
            Exception? captured = null;
            var parsed = MediaFolderConfigCodec.Parse(malformed, ex =>
            {
                errorCount++;
                captured = ex;
            });

            Assert.Equal(1, errorCount);
            Assert.IsAssignableFrom<JsonException>(captured);
            Assert.Empty(parsed);
            Assert.DoesNotContain(parsed, e =>
                e.Path.Contains('{') || e.Path.Contains('}') ||
                e.Path.Contains('[') || e.Path.Contains(']') ||
                e.Path.Contains('"'));
        }
    }

    // =========================================================================
    // 2. ApprovedRootsReader containment & normalization
    // =========================================================================

    [Theory]
    [InlineData(1)]
    [InlineData(42)]
    [InlineData(1337)]
    [InlineData(9001)]
    [InlineData(2026)]
    public void ApprovedRootsReader_SkipNetworkPaths_ExcludesUncDisabledRelativeAndTrailingSlashDuplicates(int seed)
    {
        var rng = new Random(seed);
        var kinds = Enum.GetValues<MediaFolderKind>();

        for (int trial = 0; trial < 25; trial++)
        {
            var settings = new InMemorySettingsRepository();
            var entries = new List<MediaFolderEntry>();
            var enabledLocalExpected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var disabledOnlyCandidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            int count = rng.Next(4, 16);
            for (int i = 0; i < count; i++)
            {
                var token = NextToken(rng, 4, 8);
                int variant = rng.Next(4);
                bool enabled = rng.Next(2) == 0;
                var kind = kinds[rng.Next(kinds.Length)];

                string path;
                if (variant == 0)
                {
                    // UNC path (backslash, forward slash, or extended UNC)
                    path = rng.Next(3) switch
                    {
                        0 => $@"\\nas-{token}\share\media",
                        1 => $"//nas-{token}/share/media/",
                        _ => $@"\\?\UNC\nas-{token}\share\media\\"
                    };
                }
                else if (variant == 1)
                {
                    // Relative path
                    path = rng.Next(2) == 0 ? $"relative/{token}" : $@".\local\{token}";
                }
                else
                {
                    // Local absolute path with varying trailing slashes
                    var baseLocal = Path.Combine(Path.GetTempPath(), $"tbd_root_{seed}_{trial}_{i % 3}");
                    var trailing = new string('/', rng.Next(0, 3)) + new string('\\', rng.Next(0, 2));
                    path = baseLocal + trailing;
                }

                entries.Add(new MediaFolderEntry(path, kind, enabled));
            }

            var serialized = MediaFolderConfigCodec.Serialize(entries);
            settings.Set("ui_media_folders", serialized);

            foreach (var effective in MediaFolderConfigCodec.Parse(serialized))
            {
                if (!Path.IsPathFullyQualified(effective.Path) || ApprovedRootsReader.IsNetworkPath(effective.Path))
                {
                    continue;
                }

                var normalized = Path.GetFullPath(effective.Path).TrimEnd('/', '\\');
                if (effective.Enabled)
                {
                    enabledLocalExpected.Add(normalized);
                    disabledOnlyCandidates.Remove(normalized);
                }
                else if (!enabledLocalExpected.Contains(normalized))
                {
                    disabledOnlyCandidates.Add(normalized);
                }
            }

            // Also mix legacy settings with UNC/relative/trailing-slash duplicates
            string? dataFolder = rng.Next(2) == 0
                ? $@"\\server-{NextToken(rng)}\data\tbd\\"
                : Path.Combine(Path.GetTempPath(), $"tbd_data_{seed}_{trial}") + "///";

            if (!ApprovedRootsReader.IsNetworkPath(dataFolder))
            {
                enabledLocalExpected.Add(Path.GetFullPath(dataFolder.TrimEnd('/', '\\')));
            }

            var legacyUnc = $"//legacy-{NextToken(rng)}/movies/";
            settings.Set("ui_movie_folder", legacyUnc);
            settings.Set("ui_show_folder", $"relative_{NextToken(rng)}");

            var roots = ApprovedRootsReader.ResolveApprovedRoots(
                settings,
                dataFolder: dataFolder,
                skipNetworkPaths: true,
                verifyDirectoryExists: false);

            // Never contains UNC/network paths (even from dataFolder)
            Assert.DoesNotContain(roots, r => ApprovedRootsReader.IsNetworkPath(r));

            // Never contains disabled-only roots
            foreach (var disabled in disabledOnlyCandidates)
            {
                Assert.DoesNotContain(roots, r => string.Equals(r, disabled, StringComparison.OrdinalIgnoreCase));
            }

            // Never contains trailing-slash duplicates or unnormalized trailing slashes
            var normalizedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in roots)
            {
                Assert.False(root.EndsWith('/') || root.EndsWith('\\'), $"Root has trailing slash: {root}");
                Assert.True(normalizedSet.Add(root), $"Duplicate root returned: {root}");
            }

            // Every enabled local root is present
            foreach (var expected in enabledLocalExpected)
            {
                Assert.Contains(expected, roots, StringComparer.OrdinalIgnoreCase);
            }
        }
    }

    // =========================================================================
    // 3. GlobalSearchService ranking, Alef invariance, & subtitle consistency
    // =========================================================================

    [Theory]
    [InlineData(1)]
    [InlineData(42)]
    [InlineData(1337)]
    [InlineData(9001)]
    [InlineData(2026)]
    public void GlobalSearchService_AlefInvariancePermutationDeterminismAndRankMonotonicity(int seed)
    {
        var rng = new Random(seed);
        var kinds = Enum.GetValues<GlobalSearchEntryKind>();

        for (int trial = 0; trial < 20; trial++)
        {
            int entryCount = rng.Next(8, 30);
            var entries = new List<GlobalSearchEntry>(entryCount);
            for (int i = 0; i < entryCount; i++)
            {
                var arabicTitle = $"{NextArabicWord(rng)} {NextArabicWord(rng)}";
                var altTitle = rng.NextDouble() < 0.7 ? $"{NextToken(rng)} {NextArabicWord(rng)}" : null;
                var canonTitle = rng.NextDouble() < 0.6 ? $"{NextToken(rng)}" : null;
                int? year = rng.NextDouble() < 0.8 ? rng.Next(1950, 2027) : null;
                var genres = rng.NextDouble() < 0.7
                    ? new[] { NextArabicWord(rng, 3, 6), NextToken(rng, 4, 8) }
                    : null;
                var files = rng.NextDouble() < 0.7
                    ? new[] { $"/library/{NextToken(rng)}/{NextArabicWord(rng)}.mkv" }
                    : null;

                entries.Add(new GlobalSearchEntry(
                    Kind: kinds[rng.Next(kinds.Length)],
                    Id: i + 1,
                    Title: arabicTitle,
                    AlternateTitle: altTitle,
                    CanonicalTitle: canonTitle,
                    Year: year,
                    KindLabel: "فيلم",
                    Genres: genres,
                    FilePaths: files));
            }

            // Pick a substring from one of the entries containing an Alef, or generate an Arabic query
            var seedEntry = entries[rng.Next(entries.Count)];
            var baseQuery = seedEntry.Title[..Math.Min(4, seedEntry.Title.Length)];
            int maxResults = rng.Next(1, entryCount + 5);

            var baseline = GlobalSearchService.SearchWithContext(baseQuery, entries, maxResults);
            Assert.True(baseline.Count <= maxResults);

            // Alef invariance: substituting ا <-> أ/إ/آ preserves matched IDs and rank order
            foreach (var alef in AlefVariants)
            {
                var mutatedQuery = ReplaceAlefs(baseQuery, alef);
                var mutatedResults = GlobalSearchService.SearchWithContext(mutatedQuery, entries, maxResults);

                Assert.Equal(
                    baseline.Select(r => (r.Entry.Kind, r.Entry.Id, r.MatchReason)),
                    mutatedResults.Select(r => (r.Entry.Kind, r.Entry.Id, r.MatchReason)));
            }

            // Permutation determinism: shuffling input entries preserves exact tie-breaking order
            var shuffled = entries.OrderBy(_ => rng.Next()).ToList();
            var shuffledResults = GlobalSearchService.SearchWithContext(baseQuery, shuffled, maxResults);
            Assert.Equal(
                baseline.Select(r => (r.Entry.Kind, r.Entry.Id)),
                shuffledResults.Select(r => (r.Entry.Kind, r.Entry.Id)));

            // Subtitle consistency
            foreach (var res in baseline)
            {
                var subtitle = GlobalSearchService.FormatSubtitle(res);
                Assert.False(string.IsNullOrWhiteSpace(subtitle));
                Assert.StartsWith(res.Entry.KindLabel, subtitle, StringComparison.Ordinal);
            }
        }

        // Rank monotonicity check across tiers: TitlePrefix < TitleContains < Genre
        // Raw file paths and extensions are intentionally excluded from Quick Search.
        var token = NextToken(rng, 5, 8).ToLowerInvariant();
        var tierEntries = new List<GlobalSearchEntry>
        {
            new(GlobalSearchEntryKind.Movie, 105, "Other A", null, null, 2001, "Movie", null, [$"/dir/{token}/video.mkv"]),
            new(GlobalSearchEntryKind.Movie, 104, "Other B", null, null, 2002, "Movie", null, [$"/dir/{token}_video.mkv"]),
            new(GlobalSearchEntryKind.Movie, 103, "Other C", null, null, 2003, "Movie", [$"{token}Genre"], null),
            new(GlobalSearchEntryKind.Movie, 101, $"{token}Prefix", null, null, 2005, "Movie", null, null),
            new(GlobalSearchEntryKind.Movie, 102, $"Mid{token}Title", null, null, 2004, "Movie", null, null),
        };

        var ranked = GlobalSearchService.SearchWithContext(token, tierEntries, maxResults: 10);
        Assert.Equal([101, 102, 103], ranked.Select(r => r.Entry.Id).ToArray());
    }

    // =========================================================================
    // 4. KeepForeignTitlesInEnglish (LocalizedMetadataView.ResolveTitle)
    // =========================================================================

    [Theory]
    [InlineData(1)]
    [InlineData(42)]
    [InlineData(1337)]
    [InlineData(9001)]
    [InlineData(2026)]
    public void LocalizedMetadataView_ResolveTitle_RespectsKeepForeignTitlesInEnglishInvariant(int seed)
    {
        var rng = new Random(seed);
        string?[] languages = ["en", "fr", "ja", "ko", "ar", "AR", null, ""];

        for (int trial = 0; trial < 50; trial++)
        {
            var origLang = languages[rng.Next(languages.Length)];
            var activeTitle = rng.NextDouble() < 0.85 ? NextArabicWord(rng) : null;
            var englishTitle = rng.Next(3) switch
            {
                0 => NextToken(rng, 4, 12),
                1 => "   ",
                _ => null
            };
            var fallbackTitle = rng.Next(3) switch
            {
                0 => NextToken(rng, 4, 12),
                1 => " ",
                _ => null
            };
            bool keepForeign = rng.Next(2) == 0;
            bool isArabicUi = rng.Next(2) == 0;

            var view = new LocalizedMetadataView(
                EntityId: trial + 1,
                OriginalLanguage: origLang,
                ActiveTitle: activeTitle,
                EnglishTitle: englishTitle,
                Overview: null,
                Tagline: null,
                CollectionName: null);

            var resolved = view.ResolveTitle(keepForeign, isArabicUi, fallbackTitle);

            bool hasNonEmptyEnglish = !string.IsNullOrWhiteSpace(englishTitle);
            bool hasNonEmptyFallback = !string.IsNullOrWhiteSpace(fallbackTitle);
            bool isForeign = !string.Equals(origLang, "ar", StringComparison.OrdinalIgnoreCase);

            if (isArabicUi && keepForeign && isForeign && (hasNonEmptyEnglish || hasNonEmptyFallback))
            {
                var expected = hasNonEmptyEnglish ? englishTitle : fallbackTitle;
                Assert.Equal(expected, resolved);
            }
            else
            {
                Assert.Equal(activeTitle, resolved);
            }
        }
    }

    // =========================================================================
    // 5. ExternalCsvListImportService idempotency, scale monotonicity, & missing TargetListId
    // =========================================================================

    [Theory]
    [InlineData(1)]
    [InlineData(42)]
    [InlineData(1337)]
    public async Task ExternalCsvListImportService_IdempotencyScaleMonotonicityAndMissingTargetListId(int seed)
    {
        var rng = new Random(seed);
        var (dbPath, connection, movies, _, personal, _, service) = CreateCsvFixture();
        try
        {
            var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
            var seededMovies = new List<Movie>();
            for (int i = 0; i < 6; i++)
            {
                var m = movies.Create(new MovieCatalogData(
                    provider: "tmdb",
                    externalId: $"{1000 + seed * 10 + i}",
                    title: $"Film {NextToken(rng, 5, 9)}",
                    originalTitle: null,
                    year: 2000 + i,
                    overview: null,
                    genres: [],
                    runtimeMinutes: 100 + i,
                    rating: null,
                    posterReference: null), now);
                seededMovies.Add(m);
            }

            // 5a. Idempotency across Letterboxd, IMDb, and Generic CSVs
            for (int format = 0; format < 3; format++)
            {
                var sb = new StringBuilder();
                if (format == 0)
                {
                    sb.AppendLine("Date,Name,Year,Letterboxd URI,Rating");
                    foreach (var m in seededMovies.Take(3))
                    {
                        var r = (rng.Next(1, 11) / 2.0).ToString("0.0", CultureInfo.InvariantCulture);
                        sb.AppendLine($"2026-01-01,\"{m.Title}\",{m.Year},https://boxd.it/{NextToken(rng, 4, 6)},{r}");
                    }
                    sb.AppendLine($"2026-01-02,\"Unmatched {NextToken(rng)}\",2025,https://boxd.it/nope,3.5");
                }
                else if (format == 1)
                {
                    sb.AppendLine("Const,Title,Year,Title Type,Your Rating");
                    foreach (var m in seededMovies.Skip(2).Take(3))
                    {
                        var r = rng.Next(1, 11).ToString(CultureInfo.InvariantCulture);
                        sb.AppendLine($"tt{rng.Next(1000000, 9999999)},\"{m.Title}\",{m.Year},movie,{r}");
                    }
                }
                else
                {
                    sb.AppendLine("Title,Year,Rating");
                    foreach (var m in seededMovies.Take(4))
                    {
                        var r = rng.Next(1, 11).ToString(CultureInfo.InvariantCulture);
                        sb.AppendLine($"\"{m.Title}\",{m.Year},{r}");
                    }
                }

                var csv = sb.ToString();
                var opts = new ExternalCsvImportOptions(
                    TargetListName: $"PropList_{seed}_{format}",
                    CreateListIfMissing: true,
                    AddToWatchlist: true,
                    ImportRatings: true,
                    CreateCloudCardsForUnmatched: false);

                var first = await service.ImportFromTextAsync(csv, opts);
                Assert.True(first.Imported > 0);

                var listId = first.TargetListId!.Value;
                int countAfterFirst = personal.ListCustomListItems(listId).Count;
                int ratingsAfterFirst = personal.GetPersonalRatingsByKind("MOVIE").Count;
                int watchlistAfterFirst = personal.ListMovies(PersonalLibrarySection.Watchlist).Count;

                var second = await service.ImportFromTextAsync(csv, opts);
                Assert.Equal(0, second.Imported);
                Assert.Equal(countAfterFirst, personal.ListCustomListItems(listId).Count);
                Assert.Equal(ratingsAfterFirst, personal.GetPersonalRatingsByKind("MOVIE").Count);
                Assert.Equal(watchlistAfterFirst, personal.ListMovies(PersonalLibrarySection.Watchlist).Count);
            }

            // 5b. Generic Rating column with any value > 5 never scales <= 5 values by 2x (monotonicity)
            var highVal = rng.Next(6, 11);
            var lowVals = new[] { 1, 2, 3, 4, 5 };
            var scaleCsv = new StringBuilder("Title,Year,Rating\n");
            foreach (var lv in lowVals)
            {
                scaleCsv.AppendLine($"\"ScaleMovie_{lv}\",2020,{lv}");
            }
            scaleCsv.AppendLine($"\"ScaleMovie_High\",2020,{highVal}");

            var (src, parsedEntries, _) = ExternalCsvListImportService.ParseEntries(scaleCsv.ToString());
            Assert.Equal(ExternalCsvSource.Generic, src);
            Assert.Equal(lowVals.Length + 1, parsedEntries.Count);
            for (int i = 0; i < lowVals.Length; i++)
            {
                // Must NOT be scaled by 2x
                Assert.Equal(lowVals[i], parsedEntries[i].Rating);
            }
            Assert.Equal(highVal, parsedEntries[^1].Rating);
            for (int i = 1; i < parsedEntries.Count; i++)
            {
                Assert.True(parsedEntries[i - 1].Rating <= parsedEntries[i].Rating);
            }

            // 5c. Non-existent TargetListId never throws SQLite FK error
            int missingListId = 900_000 + rng.Next(1, 50_000);
            var missingListCsv = $"Title,Year,Rating\n\"{seededMovies[0].Title}\",{seededMovies[0].Year},8\n";
            var missingSummary = await service.ImportFromTextAsync(
                missingListCsv,
                new ExternalCsvImportOptions(
                    TargetListId: missingListId,
                    CreateListIfMissing: false,
                    AddToWatchlist: true,
                    ImportRatings: true,
                    CreateCloudCardsForUnmatched: false));

            Assert.Null(missingSummary.TargetListId);
        }
        finally
        {
            CleanupCsvFixture(dbPath, connection);
        }
    }

    // =========================================================================
    // 6. LibraryExportFormatter validation parity & determinism
    // =========================================================================

    [Theory]
    [InlineData(1)]
    [InlineData(42)]
    [InlineData(1337)]
    [InlineData(9001)]
    [InlineData(2026)]
    public void LibraryExportFormatter_RatingValidationParityAndDeterminism(int seed)
    {
        var rng = new Random(seed);
        var fixedTimestamp = new DateTimeOffset(2026, 6, 15, 10, 30, 0, TimeSpan.Zero);

        for (int trial = 0; trial < 20; trial++)
        {
            int count = rng.Next(1, 10);
            var rows = new List<LibraryExportFormatter.ExportRow>(count);
            for (int i = 0; i < count; i++)
            {
                int? rating = rng.Next(5) switch
                {
                    0 => null,
                    1 => rng.Next(-10, 1),   // invalid (< 1)
                    2 => rng.Next(11, 50),   // invalid (> 10)
                    _ => rng.Next(1, 11)     // valid (1..10)
                };

                rows.Add(new LibraryExportFormatter.ExportRow(
                    Kind: i % 2 == 0 ? "Movie" : "TV Show",
                    Title: $"Title_{NextToken(rng)}_{i}",
                    EnglishTitle: $"Eng_{NextToken(rng)}",
                    ArabicTitle: null,
                    Year: rng.Next(1970, 2027),
                    TmdbId: rng.Next(100, 99999).ToString(CultureInfo.InvariantCulture),
                    Watched: rng.Next(2) == 0,
                    PersonalRating: rating,
                    Favorite: rng.Next(2) == 0,
                    Watchlist: rng.Next(2) == 0,
                    Genres: ["Drama", "Action"],
                    SeasonsCount: i % 2 == 1 ? 2 : null,
                    EpisodesCount: i % 2 == 1 ? 10 : null,
                    WatchedEpisodesCount: i % 2 == 1 ? 5 : null));
            }

            var json = LibraryExportFormatter.FormatJson(rows, fixedTimestamp);
            var csv = LibraryExportFormatter.FormatCsv(rows);
            var movieRows = rows.Where(r => r.Kind == "Movie").ToArray();
            var showRows = rows.Where(r => r.Kind == "TV Show").ToArray();
            var text1 = LibraryExportFormatter.FormatText(movieRows, showRows, fixedTimestamp);
            var text2 = LibraryExportFormatter.FormatText(movieRows, showRows, fixedTimestamp);

            // FormatText determinism with fixed timestamp
            Assert.Equal(text1, text2);

            // Parity check across JSON, CSV, and Text for valid vs omitted PersonalRating
            using var doc = JsonDocument.Parse(json);
            var jsonItems = doc.RootElement.GetProperty("items").EnumerateArray().ToArray();
            var csvLines = csv.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(rows.Count + 1, csvLines.Length);

            for (int i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                bool expectValid = row.PersonalRating is >= 1 and <= 10;

                var jsonRatingProp = jsonItems[i].GetProperty("personalRating");
                if (expectValid)
                {
                    Assert.Equal(row.PersonalRating!.Value, jsonRatingProp.GetInt32());
                }
                else
                {
                    Assert.Equal(JsonValueKind.Null, jsonRatingProp.ValueKind);
                }

                // PersonalRating is column index 7 in CSV header:
                // Kind,Title,EnglishTitle,ArabicTitle,Year,TmdbId,Watched,PersonalRating,...
                var csvCols = csvLines[i + 1].Split(',');
                var expectedCsvRating = expectValid
                    ? row.PersonalRating!.Value.ToString(CultureInfo.InvariantCulture)
                    : string.Empty;
                Assert.Equal(expectedCsvRating, csvCols[7]);

                // FormatText parity
                var textLine = text1.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None)
                    .First(l => l.Contains(row.Title, StringComparison.Ordinal));
                if (expectValid)
                {
                    Assert.Contains($"My Rating: {row.PersonalRating}/10", textLine, StringComparison.Ordinal);
                }
                else
                {
                    Assert.DoesNotContain("My Rating:", textLine, StringComparison.Ordinal);
                }
            }
        }
    }

    // =========================================================================
    // 7. DatabaseWriteGate cross-DB isolation & URI key equivalence
    // =========================================================================

    [Theory]
    [InlineData(1)]
    [InlineData(42)]
    [InlineData(1337)]
    public async Task DatabaseWriteGate_CrossDbIsolationAndUriKeyEquivalence(int seed)
    {
        var rng = new Random(seed);
        var dbA = Path.Combine(Path.GetTempPath(), $"tbd_gate_a_{seed}_{Guid.NewGuid():N}.db");
        var dbB = Path.Combine(Path.GetTempPath(), $"tbd_gate_b_{seed}_{Guid.NewGuid():N}.db");

        var connA = $"Data Source={dbA}";
        var connB = $"Data Source={dbB}";

        // Holding DB A on the same thread and entering DB B must succeed without false-positive re-entrancy tripwire
        using (DatabaseWriteGate.Enter(connA))
        using (DatabaseWriteGate.Enter(connB))
        {
            Assert.NotEqual(DatabaseWriteGate.KeyFor(connA), DatabaseWriteGate.KeyFor(connB));
        }

        // Equivalent file: URIs and plain paths must produce the exact same key
        var fileUriPlain = new Uri(dbA).AbsoluteUri;
        var equivalents = new[]
        {
            $"Data Source={dbA}",
            $"Data Source=file:{dbA}",
            $"Data Source=file:{dbA}?mode=rwc",
            $"Data Source={fileUriPlain}",
            $"Data Source={fileUriPlain}?cache=shared#frag",
        };

        var expectedKey = DatabaseWriteGate.KeyFor(equivalents[0]);
        foreach (var eq in equivalents)
        {
            Assert.Equal(expectedKey, DatabaseWriteGate.KeyFor(eq));
        }

        // Concurrent tasks across equivalent URI/path connection strings serialize cleanly without deadlock
        int activeWriters = 0;
        int maxObservedConcurrency = 0;
        int completed = 0;

        var tasks = Enumerable.Range(0, 16).Select(i => Task.Run(() =>
        {
            var cs = equivalents[rng.Next(equivalents.Length)];
            using (DatabaseWriteGate.Enter(cs))
            {
                int current = Interlocked.Increment(ref activeWriters);
                int prevMax;
                do
                {
                    prevMax = maxObservedConcurrency;
                    if (current <= prevMax) break;
                }
                while (Interlocked.CompareExchange(ref maxObservedConcurrency, current, prevMax) != prevMax);

                Thread.SpinWait(500);
                Interlocked.Decrement(ref activeWriters);
                Interlocked.Increment(ref completed);
            }
        })).ToArray();

        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(16, completed);
        Assert.Equal(1, maxObservedConcurrency);
    }
}
