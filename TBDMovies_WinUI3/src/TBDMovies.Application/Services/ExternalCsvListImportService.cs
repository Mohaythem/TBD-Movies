using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using TBDMovies.Application.Repositories;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Shows;
using TBDMovies.Domain.Media.Matcher;

namespace TBDMovies.Application.Services;

public enum ExternalCsvSource
{
    Unknown = 0,
    Letterboxd = 1,
    Imdb = 2,
    Generic = 3,
}

public sealed record ExternalCsvEntry(
    string Title,
    int? Year,
    string? ImdbId,
    int? Rating,
    string? TitleType,
    string? ExternalUri);

public sealed record ExternalCsvImportOptions(
    int? TargetListId = null,
    string? TargetListName = null,
    bool CreateListIfMissing = true,
    bool AddToWatchlist = false,
    bool ImportRatings = true);

public sealed record ExternalCsvImportSummary(
    ExternalCsvSource DetectedSource,
    int TotalRows,
    int Matched,
    int Imported,
    int Skipped,
    int Unmatched,
    int? TargetListId,
    string? TargetListName,
    IReadOnlyList<string> UnmatchedTitles);

/// <summary>
/// Parses Letterboxd and IMDb CSV exports (RFC-4180) and imports matched movies/shows into
/// custom lists, watchlist, and personal ratings through the repository write gates.
/// </summary>
public sealed class ExternalCsvListImportService
{
    private readonly IMovieRepository _movies;
    private readonly ITvShowRepository? _tvShows;
    private readonly IPersonalLibraryRepository _personal;
    private readonly IShowPersonalRepository? _showPersonal;
    private readonly Func<DateTimeOffset> _clock;

    public ExternalCsvListImportService(
        IMovieRepository movies,
        ITvShowRepository? tvShows,
        IPersonalLibraryRepository personal,
        IShowPersonalRepository? showPersonal = null,
        Func<DateTimeOffset>? clock = null)
    {
        _movies = movies ?? throw new ArgumentNullException(nameof(movies));
        _tvShows = tvShows;
        _personal = personal ?? throw new ArgumentNullException(nameof(personal));
        _showPersonal = showPersonal;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public ExternalCsvImportSummary ImportFromFile(string filePath, ExternalCsvImportOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("File path is required.", nameof(filePath));
        }

        using var reader = new StreamReader(filePath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var csvText = reader.ReadToEnd();
        return ImportFromText(csvText, options);
    }

    public ExternalCsvImportSummary ImportFromText(string csvText, ExternalCsvImportOptions? options = null)
    {
        options ??= new ExternalCsvImportOptions();

        var (source, entries, skippedRows) = ParseEntries(csvText);
        if (entries.Count == 0)
        {
            return new ExternalCsvImportSummary(
                source,
                TotalRows: skippedRows,
                Matched: 0,
                Imported: 0,
                Skipped: skippedRows,
                Unmatched: 0,
                TargetListId: options.TargetListId,
                TargetListName: string.IsNullOrWhiteSpace(options.TargetListName) ? null : options.TargetListName.Trim(),
                UnmatchedTitles: Array.Empty<string>());
        }

        var now = _clock();
        var (targetListId, targetListName) = ResolveTargetList(options, now);

        var index = LibraryLookupIndex.Build(_movies, _tvShows);

        int matched = 0;
        int imported = 0;
        int skipped = skippedRows;
        int unmatched = 0;
        var unmatchedTitles = new List<string>();

        foreach (var entry in entries)
        {
            var match = index.Match(entry);
            if (match is null)
            {
                unmatched++;
                unmatchedTitles.Add(entry.Title);
                continue;
            }

            matched++;
            bool applied = ApplyEntry(match, entry, targetListId, options, now);
            if (applied)
            {
                imported++;
            }
            else
            {
                skipped++;
            }
        }

        return new ExternalCsvImportSummary(
            DetectedSource: source,
            TotalRows: entries.Count + skippedRows,
            Matched: matched,
            Imported: imported,
            Skipped: skipped,
            Unmatched: unmatched,
            TargetListId: targetListId,
            TargetListName: targetListName,
            UnmatchedTitles: unmatchedTitles);
    }

    public static (ExternalCsvSource Source, IReadOnlyList<ExternalCsvEntry> Entries, int SkippedRows) ParseEntries(string csvText)
    {
        var rows = ParseCsv(csvText);
        if (rows.Count == 0)
        {
            return (ExternalCsvSource.Unknown, Array.Empty<ExternalCsvEntry>(), 0);
        }

        var headers = rows[0];
        var source = DetectSource(headers);
        var columns = MapColumns(headers);

        if (columns.TitleIndex < 0)
        {
            return (source, Array.Empty<ExternalCsvEntry>(), Math.Max(0, rows.Count - 1));
        }

        var entries = new List<ExternalCsvEntry>(Math.Max(0, rows.Count - 1));
        int skipped = 0;

        for (int i = 1; i < rows.Count; i++)
        {
            var row = rows[i];
            var title = GetCell(row, columns.TitleIndex)?.Trim();
            if (string.IsNullOrWhiteSpace(title))
            {
                skipped++;
                continue;
            }

            var year = ParseYear(GetCell(row, columns.YearIndex));
            var imdbId = NormalizeImdbId(GetCell(row, columns.ImdbIdIndex));
            var rating = ParseRating(GetCell(row, columns.RatingIndex), source, columns.IsFiveStarScale);
            var titleType = TrimOrNull(GetCell(row, columns.TitleTypeIndex));
            var externalUri = TrimOrNull(GetCell(row, columns.UriIndex));

            entries.Add(new ExternalCsvEntry(title, year, imdbId, rating, titleType, externalUri));
        }

        return (source, entries, skipped);
    }

    public static ExternalCsvSource DetectSource(IReadOnlyList<string> headers)
    {
        var set = new HashSet<string>(
            headers.Select(h => h.Trim()),
            StringComparer.OrdinalIgnoreCase);

        if (set.Contains("Const") ||
            set.Contains("IMDb ID") ||
            set.Contains("Your Rating") ||
            set.Contains("Title Type"))
        {
            return ExternalCsvSource.Imdb;
        }

        if (set.Contains("Letterboxd URI") ||
            (set.Contains("Name") && set.Contains("Year")) ||
            (set.Contains("Name") && set.Contains("URL") && set.Contains("Rating")))
        {
            return ExternalCsvSource.Letterboxd;
        }

        if (set.Contains("Title") || set.Contains("Name"))
        {
            return ExternalCsvSource.Generic;
        }

        return ExternalCsvSource.Unknown;
    }

    /// <summary>
    /// Parses RFC-4180 CSV text (UTF-8 BOM, CRLF/LF/CR, quoted fields, commas and newlines inside quotes,
    /// and escaped double-quotes <c>""</c>). Completely blank lines are omitted.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<string>> ParseCsv(string? csvText)
    {
        if (string.IsNullOrEmpty(csvText))
        {
            return Array.Empty<IReadOnlyList<string>>();
        }

        var span = csvText.AsSpan();
        if (span[0] == '\uFEFF')
        {
            span = span[1..];
        }

        var rows = new List<IReadOnlyList<string>>();
        var currentRow = new List<string>();
        var field = new StringBuilder();
        bool inQuotes = false;
        int i = 0;

        while (i < span.Length)
        {
            char c = span[i];

            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < span.Length && span[i + 1] == '"')
                    {
                        field.Append('"');
                        i += 2;
                        continue;
                    }

                    inQuotes = false;
                    i++;
                    continue;
                }

                field.Append(c);
                i++;
                continue;
            }

            if (c == '"' && field.Length == 0)
            {
                inQuotes = true;
                i++;
                continue;
            }

            if (c == ',')
            {
                currentRow.Add(field.ToString());
                field.Clear();
                i++;
                continue;
            }

            if (c == '\r' || c == '\n')
            {
                if (c == '\r' && i + 1 < span.Length && span[i + 1] == '\n')
                {
                    i += 2;
                }
                else
                {
                    i++;
                }

                currentRow.Add(field.ToString());
                field.Clear();
                AddNonBlankRow(rows, currentRow);
                currentRow = new List<string>();
                continue;
            }

            field.Append(c);
            i++;
        }

        if (field.Length > 0 || currentRow.Count > 0)
        {
            currentRow.Add(field.ToString());
            AddNonBlankRow(rows, currentRow);
        }

        return rows;
    }

    private static void AddNonBlankRow(List<IReadOnlyList<string>> rows, List<string> currentRow)
    {
        if (currentRow.Count == 1 && string.IsNullOrWhiteSpace(currentRow[0]))
        {
            return;
        }

        rows.Add(currentRow);
    }

    private (int? ListId, string? ListName) ResolveTargetList(ExternalCsvImportOptions options, DateTimeOffset now)
    {
        if (options.TargetListId is { } explicitId && explicitId > 0)
        {
            var existingById = _personal.ListCustomLists().FirstOrDefault(l => l.Id == explicitId);
            return (explicitId, existingById?.Name ?? options.TargetListName?.Trim());
        }

        var trimmedName = options.TargetListName?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedName))
        {
            return (null, null);
        }

        var existing = _personal.ListCustomLists()
            .FirstOrDefault(l => string.Equals(l.Name.Trim(), trimmedName, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            return (existing.Id, existing.Name);
        }

        if (!options.CreateListIfMissing)
        {
            return (null, trimmedName);
        }

        var createdId = _personal.CreateCustomList(trimmedName, now);
        return (createdId, trimmedName);
    }

    private bool ApplyEntry(
        MatchedMedia match,
        ExternalCsvEntry entry,
        int? targetListId,
        ExternalCsvImportOptions options,
        DateTimeOffset now)
    {
        bool applied = false;

        if (match.Movie is { } movie)
        {
            if (targetListId is { } listId)
            {
                _personal.AddMovieToCustomList(listId, movie.Id, now);
                applied = true;
            }

            if (options.AddToWatchlist)
            {
                _personal.AddToWatchlist(movie.Id, now);
                applied = true;
            }

            if (options.ImportRatings && entry.Rating is { } rating)
            {
                _personal.SetPersonalRating("MOVIE", movie.Id, rating, now);
                applied = true;
            }
        }
        else if (match.Show is { } show)
        {
            if (targetListId is { } listId)
            {
                _personal.AddShowToCustomList(listId, show.Id, now);
                applied = true;
            }

            if (options.AddToWatchlist && _showPersonal is not null)
            {
                _showPersonal.SetWatchLater(show.Id, true, now);
                applied = true;
            }

            if (options.ImportRatings && entry.Rating is { } rating)
            {
                _personal.SetPersonalRating("SHOW", show.Id, rating, now);
                applied = true;
            }
        }

        return applied;
    }

    private sealed record ColumnMap(
        int TitleIndex,
        int YearIndex,
        int ImdbIdIndex,
        int RatingIndex,
        int TitleTypeIndex,
        int UriIndex,
        bool IsFiveStarScale);

    private static ColumnMap MapColumns(IReadOnlyList<string> headers)
    {
        int titleIdx = -1;
        int yearIdx = -1;
        int imdbIdx = -1;
        int ratingIdx = -1;
        int titleTypeIdx = -1;
        int uriIdx = -1;
        bool isFiveStar = false;

        for (int i = 0; i < headers.Count; i++)
        {
            var h = headers[i].Trim();
            if (titleIdx < 0 && (h.Equals("Name", StringComparison.OrdinalIgnoreCase) || h.Equals("Title", StringComparison.OrdinalIgnoreCase)))
            {
                titleIdx = i;
            }
            else if (yearIdx < 0 && h.Equals("Year", StringComparison.OrdinalIgnoreCase))
            {
                yearIdx = i;
            }
            else if (imdbIdx < 0 && (h.Equals("Const", StringComparison.OrdinalIgnoreCase) || h.Equals("IMDb ID", StringComparison.OrdinalIgnoreCase)))
            {
                imdbIdx = i;
            }
            else if (ratingIdx < 0 && h.Equals("Your Rating", StringComparison.OrdinalIgnoreCase))
            {
                ratingIdx = i;
                isFiveStar = false;
            }
            else if (ratingIdx < 0 && h.Equals("Rating", StringComparison.OrdinalIgnoreCase))
            {
                ratingIdx = i;
                isFiveStar = true;
            }
            else if (titleTypeIdx < 0 && h.Equals("Title Type", StringComparison.OrdinalIgnoreCase))
            {
                titleTypeIdx = i;
            }
            else if (uriIdx < 0 && (h.Equals("Letterboxd URI", StringComparison.OrdinalIgnoreCase) || h.Equals("URL", StringComparison.OrdinalIgnoreCase)))
            {
                uriIdx = i;
            }
        }

        return new ColumnMap(titleIdx, yearIdx, imdbIdx, ratingIdx, titleTypeIdx, uriIdx, isFiveStar);
    }

    private static string? GetCell(IReadOnlyList<string> row, int index) =>
        index >= 0 && index < row.Count ? row[index] : null;

    private static string? TrimOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static int? ParseYear(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var year)
               && year is >= 1 and <= 9999
            ? year
            : null;
    }

    private static string? NormalizeImdbId(string? value)
    {
        var trimmed = TrimOrNull(value);
        return trimmed is null ? null : trimmed.ToLowerInvariant();
    }

    private static int? ParseRating(string? value, ExternalCsvSource source, bool isFiveStarColumn)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (!double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var raw) ||
            double.IsNaN(raw) ||
            double.IsInfinity(raw) ||
            raw <= 0)
        {
            return null;
        }

        if (source == ExternalCsvSource.Letterboxd || (source != ExternalCsvSource.Imdb && isFiveStarColumn && raw <= 5.0))
        {
            if (raw > 5.0)
            {
                return null;
            }

            return (int)Math.Clamp(Math.Round(raw * 2.0, MidpointRounding.AwayFromZero), 1, 10);
        }

        if (raw < 1.0 || raw > 10.0)
        {
            return null;
        }

        return (int)Math.Clamp(Math.Round(raw, MidpointRounding.AwayFromZero), 1, 10);
    }

    private sealed record MatchedMedia(Movie? Movie, TvShow? Show);

    private sealed class LibraryLookupIndex
    {
        private readonly Dictionary<string, Movie> _moviesByImdb = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(string Title, int Year), Movie> _moviesByTitleYear = new();
        private readonly Dictionary<string, Movie> _moviesByTitle = new(StringComparer.Ordinal);

        private readonly Dictionary<string, TvShow> _showsByImdb = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(string Title, int Year), TvShow> _showsByTitleYear = new();
        private readonly Dictionary<string, TvShow> _showsByTitle = new(StringComparer.Ordinal);

        public static LibraryLookupIndex Build(IMovieRepository movies, ITvShowRepository? tvShows)
        {
            var index = new LibraryLookupIndex();

            foreach (var movie in movies.ListAllIncludingCloud())
            {
                if (string.Equals(movie.Provider, "imdb", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(movie.ExternalId))
                {
                    index._moviesByImdb.TryAdd(movie.ExternalId.Trim(), movie);
                }

                IndexMovieTitle(index, movie, movie.Title);
                if (!string.IsNullOrWhiteSpace(movie.OriginalTitle))
                {
                    IndexMovieTitle(index, movie, movie.OriginalTitle);
                }
            }

            if (tvShows is not null)
            {
                foreach (var show in tvShows.ListAll())
                {
                    if (string.Equals(show.Provider, "imdb", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(show.ExternalId))
                    {
                        index._showsByImdb.TryAdd(show.ExternalId.Trim(), show);
                    }

                    var norm = MetadataScorer.NormalizeTitle(show.Title);
                    if (norm.Length == 0)
                    {
                        continue;
                    }

                    index._showsByTitle.TryAdd(norm, show);
                    if (show.Year is { } year)
                    {
                        index._showsByTitleYear.TryAdd((norm, year), show);
                    }
                }
            }

            return index;
        }

        private static void IndexMovieTitle(LibraryLookupIndex index, Movie movie, string title)
        {
            var norm = MetadataScorer.NormalizeTitle(title);
            if (norm.Length == 0)
            {
                return;
            }

            index._moviesByTitle.TryAdd(norm, movie);
            if (movie.Year is { } year)
            {
                index._moviesByTitleYear.TryAdd((norm, year), movie);
            }
        }

        public MatchedMedia? Match(ExternalCsvEntry entry)
        {
            bool preferShow = IsSeriesTitleType(entry.TitleType);
            if (preferShow)
            {
                return MatchShow(entry) ?? MatchMovie(entry);
            }

            return MatchMovie(entry) ?? MatchShow(entry);
        }

        private MatchedMedia? MatchMovie(ExternalCsvEntry entry)
        {
            if (!string.IsNullOrWhiteSpace(entry.ImdbId) &&
                _moviesByImdb.TryGetValue(entry.ImdbId, out var byImdb))
            {
                return new MatchedMedia(byImdb, null);
            }

            var norm = MetadataScorer.NormalizeTitle(entry.Title);
            if (norm.Length == 0)
            {
                return null;
            }

            if (entry.Year is { } year)
            {
                if (_moviesByTitleYear.TryGetValue((norm, year), out var byTitleYear))
                {
                    return new MatchedMedia(byTitleYear, null);
                }

                return null;
            }

            return _moviesByTitle.TryGetValue(norm, out var byTitle)
                ? new MatchedMedia(byTitle, null)
                : null;
        }

        private MatchedMedia? MatchShow(ExternalCsvEntry entry)
        {
            if (!string.IsNullOrWhiteSpace(entry.ImdbId) &&
                _showsByImdb.TryGetValue(entry.ImdbId, out var byImdb))
            {
                return new MatchedMedia(null, byImdb);
            }

            var norm = MetadataScorer.NormalizeTitle(entry.Title);
            if (norm.Length == 0)
            {
                return null;
            }

            if (entry.Year is { } year)
            {
                if (_showsByTitleYear.TryGetValue((norm, year), out var byTitleYear))
                {
                    return new MatchedMedia(null, byTitleYear);
                }

                return null;
            }

            return _showsByTitle.TryGetValue(norm, out var byTitle)
                ? new MatchedMedia(null, byTitle)
                : null;
        }

        private static bool IsSeriesTitleType(string? titleType) =>
            !string.IsNullOrWhiteSpace(titleType) &&
            (titleType.Contains("Series", StringComparison.OrdinalIgnoreCase) ||
             titleType.Equals("tvSpecial", StringComparison.OrdinalIgnoreCase));
    }
}
