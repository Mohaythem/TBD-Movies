using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TBDMovies.Application.Diagnostics;
using TBDMovies.Application.External;
using TBDMovies.Application.Repositories;
using TBDMovies.Domain.Core.Safety;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Personal;
using TBDMovies.Domain.Library.Shows;
using TBDMovies.Domain.Media.Matcher;
using TBDMovies.Domain.Metadata.Contracts;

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
    bool ImportRatings = true,
    bool CreateCloudCardsForUnmatched = true);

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
    private readonly IMetadataProvider? _metadataProvider;
    private readonly ICatalogUnitOfWorkFactory? _catalogUnitOfWorkFactory;

    public ExternalCsvListImportService(
        IMovieRepository movies,
        ITvShowRepository? tvShows,
        IPersonalLibraryRepository personal,
        IShowPersonalRepository? showPersonal = null,
        Func<DateTimeOffset>? clock = null,
        IMetadataProvider? metadataProvider = null,
        ICatalogUnitOfWorkFactory? catalogUnitOfWorkFactory = null)
    {
        _movies = movies ?? throw new ArgumentNullException(nameof(movies));
        _tvShows = tvShows;
        _personal = personal ?? throw new ArgumentNullException(nameof(personal));
        _showPersonal = showPersonal;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _metadataProvider = metadataProvider;
        // Optional (audit 2026-12-26 deferred reassessment): when supplied,
        // cloud-card Create+SetCloudOnly(+RegisterAlias) runs in one catalog
        // transaction instead of separate writes with compensating Delete.
        // Null keeps the previous behavior (existing tests / unwired callers).
        // Wiring note for AppServices (not owned by this slice): pass
        // catalogUnitOfWorkFactory: catalogFactory at the construction site.
        _catalogUnitOfWorkFactory = catalogUnitOfWorkFactory;
    }

    public ExternalCsvImportSummary ImportFromFile(string filePath, ExternalCsvImportOptions? options = null)
    {
        var csvText = ReadCsvFile(filePath);
        return ImportFromText(csvText, options);
    }

    public Task<ExternalCsvImportSummary> ImportFromFileAsync(
        string filePath,
        ExternalCsvImportOptions? options = null,
        IMetadataProvider? tmdb = null,
        CancellationToken cancellationToken = default)
    {
        var csvText = ReadCsvFile(filePath);
        return ImportFromTextAsync(csvText, options, tmdb, cancellationToken);
    }

    private const long MaxCsvFileBytes = 25L * 1024L * 1024L;

    private static readonly HashSet<string> ReservedDosDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static bool HasDosDeviceName(string path)
    {
        foreach (var segment in path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = segment.TrimEnd(' ', '.');
            if (ReservedDosDeviceNames.Contains(trimmed))
            {
                return true;
            }

            var dotIndex = trimmed.IndexOf('.');
            if (dotIndex > 0 && ReservedDosDeviceNames.Contains(trimmed[..dotIndex]))
            {
                return true;
            }
        }

        return false;
    }

    private static string ReadCsvFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("File path is required.", nameof(filePath));
        }

        if (PathSafetyGuards.HasAlternateDataStream(filePath))
        {
            throw new InvalidOperationException("Alternate data streams are not permitted for CSV import.");
        }

        if (HasDosDeviceName(filePath))
        {
            throw new InvalidOperationException("Reserved DOS device names are not permitted for CSV import.");
        }

        if (PathSafetyGuards.IsReparsePoint(filePath))
        {
            throw new InvalidOperationException("Reparse points and symbolic links are not permitted for CSV import.");
        }

        var fullPath = Path.GetFullPath(filePath);
        if (PathSafetyGuards.HasAlternateDataStream(fullPath) || HasDosDeviceName(fullPath) || PathSafetyGuards.IsReparsePoint(fullPath))
        {
            throw new InvalidOperationException("CSV file path failed safety validation.");
        }

        using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.CanSeek && stream.Length > MaxCsvFileBytes)
        {
            throw new InvalidOperationException("CSV file exceeds the maximum allowed size of 25 MiB.");
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        long totalBytesRead = 0;
        int bytesRead;
        while ((bytesRead = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            totalBytesRead += bytesRead;
            if (totalBytesRead > MaxCsvFileBytes)
            {
                throw new InvalidOperationException("CSV file exceeds the maximum allowed size of 25 MiB.");
            }

            buffer.Write(chunk, 0, bytesRead);
        }

        buffer.Position = 0;
        using var reader = new StreamReader(buffer, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    public ExternalCsvImportSummary ImportFromText(string csvText, ExternalCsvImportOptions? options = null)
    {
        options ??= new ExternalCsvImportOptions();

        var (source, entries, skippedRows) = ParseEntries(csvText);
        if (entries.Count == 0)
        {
            return EmptySummary(source, skippedRows, options);
        }

        var now = _clock();
        // Build the lookup index before creating any target list so a failure here cannot
        // leave a freshly created empty list behind.
        var index = LibraryLookupIndex.Build(_movies, _tvShows);
        var (targetListId, targetListName) = ResolveTargetList(options, now);
        var applyState = ImportApplyState.Load(_personal, _showPersonal, targetListId, options);

        int matched = 0;
        int imported = 0;
        int skipped = skippedRows;
        int unmatched = 0;
        var unmatchedTitles = new List<string>();

        foreach (var entry in entries)
        {
            // Per-entry isolation: there is no cross-repository transaction (the personal
            // repository is not part of ICatalogUnitOfWork), so one failing row must not
            // abort the import after earlier rows already committed with no summary at all.
            // The row is counted as skipped and the summary stays honest about the outcome;
            // re-importing is idempotent for list/watchlist/rating writes.
            try
            {
                var match = index.Match(entry, out _);
                if (match is null)
                {
                    unmatched++;
                    unmatchedTitles.Add(entry.Title);
                    continue;
                }

                matched++;
                if (ApplyEntry(match, entry, targetListId, options, applyState, now))
                {
                    imported++;
                }
                else
                {
                    skipped++;
                }
            }
            catch (Exception ex)
            {
                // S11: never lose a row failure silently (see TryApply).
                AppDiagnosticsLog.Record(
                    "ExternalCsvImport",
                    $"Row '{entry.Title}' failed and was skipped: {ex.GetType().Name}: {ex.Message}");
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

    public async Task<ExternalCsvImportSummary> ImportFromTextAsync(
        string csvText,
        ExternalCsvImportOptions? options = null,
        IMetadataProvider? tmdb = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new ExternalCsvImportOptions();
        var provider = tmdb ?? _metadataProvider;

        var (source, entries, skippedRows) = ParseEntries(csvText);
        if (entries.Count == 0)
        {
            return EmptySummary(source, skippedRows, options);
        }

        var now = _clock();
        var index = LibraryLookupIndex.Build(_movies, _tvShows);
        var (targetListId, targetListName) = ResolveTargetList(options, now);
        var applyState = ImportApplyState.Load(_personal, _showPersonal, targetListId, options);

        int matched = 0;
        int imported = 0;
        int skipped = skippedRows;
        int unmatched = 0;
        var unmatchedTitles = new List<string>();

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Per-entry isolation, as in the synchronous path. Caller cancellation still
            // propagates (rows already applied stay applied; re-import is idempotent).
            try
            {
                var match = index.Match(entry, out var ambiguousTitle);
                // C-M5: an ambiguous duplicate title must stay unmatched rather
                // than guessing — and must not spawn a cloud card beside the
                // duplicates either. An explicit IMDb id is exact identity, so
                // provider resolution by IMDb remains allowed.
                if (match is null && options.CreateCloudCardsForUnmatched && provider is { IsConfigured: true }
                    && (!ambiguousTitle || !string.IsNullOrWhiteSpace(entry.ImdbId)))
                {
                    match = await TryResolveOrCreateCloudCardAsync(entry, index, provider, now, cancellationToken)
                        .ConfigureAwait(false);
                }

                if (match is null)
                {
                    unmatched++;
                    unmatchedTitles.Add(entry.Title);
                    continue;
                }

                matched++;
                if (ApplyEntry(match, entry, targetListId, options, applyState, now))
                {
                    imported++;
                }
                else
                {
                    skipped++;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // S11: never lose a row failure silently (see TryApply).
                AppDiagnosticsLog.Record(
                    "ExternalCsvImport",
                    $"Row '{entry.Title}' failed and was skipped: {ex.GetType().Name}: {ex.Message}");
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

    private static ExternalCsvImportSummary EmptySummary(
        ExternalCsvSource source,
        int skippedRows,
        ExternalCsvImportOptions options) =>
        new(
            source,
            TotalRows: skippedRows,
            Matched: 0,
            Imported: 0,
            Skipped: skippedRows,
            Unmatched: 0,
            TargetListId: options.TargetListId,
            TargetListName: string.IsNullOrWhiteSpace(options.TargetListName) ? null : options.TargetListName.Trim(),
            UnmatchedTitles: Array.Empty<string>());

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

        bool useFiveStarScale = columns.IsFiveStarScale;
        if (useFiveStarScale && !columns.HasExplicitLetterboxdUri && columns.RatingIndex >= 0)
        {
            for (int i = 1; i < rows.Count; i++)
            {
                if (TryParseRawRating(GetCell(rows[i], columns.RatingIndex), out var rawRating) && rawRating > 5.0)
                {
                    useFiveStarScale = false;
                    if (source == ExternalCsvSource.Letterboxd)
                    {
                        source = ExternalCsvSource.Generic;
                    }
                    break;
                }
            }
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
            var rating = ParseRating(GetCell(row, columns.RatingIndex), useFiveStarScale);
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
            return existingById is null ? (null, null) : (existingById.Id, existingById.Name);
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
        ImportApplyState state,
        DateTimeOffset now)
    {
        // Per-action isolation (audit 2026-12-26 C-M6): list, watchlist and
        // rating writes are independent; one failing sub-write must not block
        // the rest of the row on every re-import, and the summary must count
        // the row imported when any action actually landed. State is recorded
        // only after its write succeeds, so a duplicate row later in the same
        // import retries a write that failed.
        bool applied = false;

        bool TryApply(string action, Action write)
        {
            try
            {
                write();
                return true;
            }
            catch (Exception ex)
            {
                // Audit 2026-12-27 S11: a failed sub-write was swallowed with
                // no trace, so a row could count Imported while e.g. its
                // watchlist write was lost. Log every failed sub-write (the
                // summary counts are unchanged — a user-visible partial count
                // is a product decision, flagged for moha). State is only
                // recorded after success above, so a re-import retries it.
                var yearSuffix = entry.Year is { } year ? $" ({year})" : string.Empty;
                AppDiagnosticsLog.Record(
                    "ExternalCsvImport",
                    $"Sub-write '{action}' failed for '{entry.Title}'{yearSuffix}: " +
                    $"{ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        if (match.Movie is { } movie)
        {
            if (targetListId is { } listId && !state.ListMovieIds.Contains(movie.Id))
            {
                if (TryApply($"add movie {movie.Id} to list {listId}", () => _personal.AddMovieToCustomList(listId, movie.Id, now)))
                {
                    state.ListMovieIds.Add(movie.Id);
                    applied = true;
                }
            }

            if (options.AddToWatchlist && !state.WatchlistedMovies.Contains(movie.Id))
            {
                if (TryApply($"add movie {movie.Id} to watchlist", () => _personal.AddToWatchlist(movie.Id, now)))
                {
                    state.WatchlistedMovies.Add(movie.Id);
                    applied = true;
                }
            }

            if (options.ImportRatings && entry.Rating is { } rating &&
                (!state.MovieRatings.TryGetValue(movie.Id, out var existingRating) || existingRating != rating))
            {
                if (TryApply($"rate movie {movie.Id}", () => _personal.SetPersonalRating("MOVIE", movie.Id, rating, now)))
                {
                    state.MovieRatings[movie.Id] = rating;
                    applied = true;
                }
            }
        }
        else if (match.Show is { } show)
        {
            if (targetListId is { } listId && !state.ListShowIds.Contains(show.Id))
            {
                if (TryApply($"add show {show.Id} to list {listId}", () => _personal.AddShowToCustomList(listId, show.Id, now)))
                {
                    state.ListShowIds.Add(show.Id);
                    applied = true;
                }
            }

            if (options.AddToWatchlist && _showPersonal is not null && !state.WatchlistedShows.Contains(show.Id))
            {
                if (TryApply($"add show {show.Id} to watchlist", () => _showPersonal.SetWatchLater(show.Id, true, now)))
                {
                    state.WatchlistedShows.Add(show.Id);
                    applied = true;
                }
            }

            if (options.ImportRatings && entry.Rating is { } rating &&
                (!state.ShowRatings.TryGetValue(show.Id, out var existingRating) || existingRating != rating))
            {
                if (TryApply($"rate show {show.Id}", () => _personal.SetPersonalRating("SHOW", show.Id, rating, now)))
                {
                    state.ShowRatings[show.Id] = rating;
                    applied = true;
                }
            }
        }

        return applied;
    }

    private async Task<MatchedMedia?> TryResolveOrCreateCloudCardAsync(
        ExternalCsvEntry entry,
        LibraryLookupIndex index,
        IMetadataProvider provider,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        bool isSeries = LibraryLookupIndex.IsSeriesTitleType(entry.TitleType);
        bool isExplicitMovie = LibraryLookupIndex.IsMovieTitleType(entry.TitleType);

        MovieCandidate? movieCandidate = null;
        TvCandidate? tvCandidate = null;

        try
        {
            if (!string.IsNullOrWhiteSpace(entry.ImdbId))
            {
                var found = await provider.FindByImdbIdAsync(entry.ImdbId, cancellationToken).ConfigureAwait(false);
                if (isSeries)
                {
                    tvCandidate = found.Shows.FirstOrDefault();
                    if (tvCandidate is null)
                    {
                        movieCandidate = found.Movies.FirstOrDefault();
                    }
                }
                else
                {
                    movieCandidate = found.Movies.FirstOrDefault();
                    if (movieCandidate is null && !isExplicitMovie)
                    {
                        tvCandidate = found.Shows.FirstOrDefault();
                    }
                }
            }

            if (movieCandidate is null && tvCandidate is null)
            {
                if (!isSeries)
                {
                    var movieCandidates = await provider.SearchMoviesAsync(
                        new MovieSearchQuery(entry.Title, entry.Year),
                        cancellationToken).ConfigureAwait(false);
                    var decision = MetadataScorer.Score(entry.Title, entry.Year, movieCandidates);
                    if (decision.Status == MatchStatus.Matched)
                    {
                        movieCandidate = decision.Candidate;
                    }
                }

                if (movieCandidate is null && (isSeries || !isExplicitMovie) && _tvShows is not null)
                {
                    var tvCandidates = await provider.SearchTvAsync(
                        new TvSearchQuery(entry.Title, entry.Year),
                        cancellationToken).ConfigureAwait(false);
                    var decision = MetadataScorer.Score(entry.Title, entry.Year, tvCandidates);
                    if (decision.Status == MatchStatus.Matched)
                    {
                        tvCandidate = decision.Candidate;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }

        if (movieCandidate is not null)
        {
            var existing = index.FindMovieByTmdbId(movieCandidate.ExternalId)
                ?? _movies.GetByExternalId("TMDB", movieCandidate.ExternalId)
                ?? _movies.GetByExternalId("tmdb", movieCandidate.ExternalId);
            if (existing is not null)
            {
                index.AddMovie(existing, entry.ImdbId);
                return new MatchedMedia(existing, null);
            }

            var created = await CreateCloudMovieAsync(movieCandidate, provider, now, cancellationToken)
                .ConfigureAwait(false);
            index.AddMovie(created, entry.ImdbId);
            return new MatchedMedia(created, null);
        }

        if (tvCandidate is not null && _tvShows is not null)
        {
            var existing = index.FindShowByTmdbId(tvCandidate.ExternalId)
                ?? _tvShows.GetByExternalId("TMDB", tvCandidate.ExternalId)
                ?? _tvShows.GetByExternalId("tmdb", tvCandidate.ExternalId);
            if (existing is not null)
            {
                index.AddShow(existing, entry.ImdbId);
                return new MatchedMedia(null, existing);
            }

            var created = await CreateCloudShowAsync(tvCandidate, provider, now, cancellationToken)
                .ConfigureAwait(false);
            index.AddShow(created, entry.ImdbId);
            return new MatchedMedia(null, created);
        }

        return null;
    }

    private async Task<Movie> CreateCloudMovieAsync(
        MovieCandidate candidate,
        IMetadataProvider provider,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(candidate.ExternalId) || string.IsNullOrWhiteSpace(candidate.Title))
            throw new InvalidOperationException("Metadata candidate is missing its external id or title.");
        MovieMetadata? details = null;
        try
        {
            details = await provider.GetMovieAsync(candidate.ExternalId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Fall back to search/find candidate fields when full details fetch fails.
        }

        var overview = string.IsNullOrWhiteSpace(details?.Overview) ? candidate.Overview : details.Overview;
        var status = string.IsNullOrWhiteSpace(overview) ? MetadataStatus.Pending : MetadataStatus.Ready;
        var data = new MovieCatalogData(
            provider: "TMDB",
            externalId: candidate.ExternalId.Trim(),
            title: (details?.Title ?? candidate.Title).Trim(),
            originalTitle: details?.OriginalTitle ?? candidate.OriginalTitle,
            year: details?.Year ?? candidate.Year,
            overview: string.IsNullOrWhiteSpace(overview) ? null : overview.Trim(),
            genres: details?.Genres ?? ImmutableArray<string>.Empty,
            runtimeMinutes: details?.RuntimeMinutes,
            rating: details?.Rating ?? candidate.Rating,
            posterReference: details?.PosterReference ?? candidate.PosterReference,
            metadataStatus: status,
            backdropReference: details?.BackdropReference ?? candidate.BackdropReference,
            tagline: details?.Tagline,
            collectionId: details?.CollectionId,
            collectionName: details?.CollectionName);

        if (_catalogUnitOfWorkFactory is not null)
        {
            // Atomic Create+SetCloudOnly in one catalog transaction.
            using var uow = _catalogUnitOfWorkFactory.Begin();
            var createdInTx = uow.Movies.Create(data, now);
            uow.Movies.SetCloudOnly(createdInTx.Id, true);
            uow.Commit();
            return createdInTx;
        }

        var created = _movies.Create(data, now);
        try
        {
            _movies.SetCloudOnly(created.Id, true);
        }
        catch
        {
            // Create+SetCloudOnly is not one transaction: without compensation a failure
            // here leaves a regular (non-cloud) catalog card with no file behind.
            try { _movies.Delete(created.Id); } catch { /* best effort */ }
            throw;
        }
        return created;
    }

    private async Task<TvShow> CreateCloudShowAsync(
        TvCandidate candidate,
        IMetadataProvider provider,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(candidate.ExternalId) || string.IsNullOrWhiteSpace(candidate.Title))
            throw new InvalidOperationException("Metadata candidate is missing its external id or title.");
        TvShowMetadata? details = null;
        try
        {
            details = await provider.GetTvShowAsync(candidate.ExternalId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Fall back to search/find candidate fields when full details fetch fails.
        }

        var overview = string.IsNullOrWhiteSpace(details?.Overview) ? candidate.Overview : details.Overview;
        var status = string.IsNullOrWhiteSpace(overview) ? MetadataStatus.Pending : MetadataStatus.Ready;
        var data = new TvShowCatalogData(
            provider: "TMDB",
            externalId: candidate.ExternalId.Trim(),
            title: (details?.Title ?? candidate.Title).Trim(),
            originalTitle: details?.OriginalTitle ?? candidate.OriginalTitle,
            year: details?.FirstAirYear ?? candidate.FirstAirYear,
            overview: string.IsNullOrWhiteSpace(overview) ? null : overview.Trim(),
            genres: details?.Genres ?? ImmutableArray<string>.Empty,
            posterReference: details?.PosterReference ?? candidate.PosterReference,
            metadataStatus: status,
            rating: details?.Rating ?? candidate.Rating,
            backdropReference: details?.BackdropReference ?? candidate.BackdropReference,
            tagline: details?.Tagline);

        if (_catalogUnitOfWorkFactory is not null)
        {
            // Atomic Create+SetCloudOnly+RegisterAlias in one catalog transaction.
            using var uow = _catalogUnitOfWorkFactory.Begin();
            var createdInTx = uow.TvShows.Create(data, now);
            uow.TvShows.SetCloudOnly(createdInTx.Id, true);
            uow.TvShows.RegisterAlias(createdInTx.Id, data.SortTitle, now);
            uow.Commit();
            return createdInTx;
        }

        var created = _tvShows!.Create(data, now);
        try
        {
            _tvShows.SetCloudOnly(created.Id, true);
            _tvShows.RegisterAlias(created.Id, data.SortTitle, now);
        }
        catch
        {
            try { _tvShows.Delete(created.Id); } catch { /* best effort */ }
            throw;
        }
        return created;
    }

    private sealed class ImportApplyState
    {
        public HashSet<int> ListMovieIds { get; } = [];
        public HashSet<int> ListShowIds { get; } = [];
        public HashSet<int> WatchlistedMovies { get; } = [];
        public HashSet<int> WatchlistedShows { get; } = [];
        public Dictionary<int, int> MovieRatings { get; } = [];
        public Dictionary<int, int> ShowRatings { get; } = [];

        public static ImportApplyState Load(
            IPersonalLibraryRepository personal,
            IShowPersonalRepository? showPersonal,
            int? targetListId,
            ExternalCsvImportOptions options)
        {
            var state = new ImportApplyState();

            if (targetListId is { } listId)
            {
                foreach (var item in personal.ListCustomListItems(listId))
                {
                    if (item.Kind == CustomListMediaKind.Movie)
                    {
                        state.ListMovieIds.Add(item.Id);
                    }
                    else if (item.Kind == CustomListMediaKind.Show)
                    {
                        state.ListShowIds.Add(item.Id);
                    }
                }
            }

            if (options.AddToWatchlist)
            {
                foreach (var item in personal.ListMovies(PersonalLibrarySection.Watchlist, int.MaxValue, 0))
                {
                    state.WatchlistedMovies.Add(item.Movie.Id);
                }

                if (showPersonal is not null)
                {
                    foreach (var showId in showPersonal.ListShowIds(PersonalLibrarySection.Watchlist))
                    {
                        state.WatchlistedShows.Add(showId);
                    }
                }
            }

            if (options.ImportRatings)
            {
                foreach (var kv in personal.GetPersonalRatingsByKind("MOVIE"))
                {
                    state.MovieRatings[kv.Key] = kv.Value;
                }

                foreach (var kv in personal.GetPersonalRatingsByKind("SHOW"))
                {
                    state.ShowRatings[kv.Key] = kv.Value;
                }
            }

            return state;
        }
    }

    private sealed record ColumnMap(
        int TitleIndex,
        int YearIndex,
        int ImdbIdIndex,
        int RatingIndex,
        int TitleTypeIndex,
        int UriIndex,
        bool IsFiveStarScale,
        bool HasExplicitLetterboxdUri);

    private static ColumnMap MapColumns(IReadOnlyList<string> headers)
    {
        int titleIdx = -1;
        int yearIdx = -1;
        int imdbIdx = -1;
        int ratingIdx = -1;
        int titleTypeIdx = -1;
        int uriIdx = -1;
        bool isFiveStar = false;
        bool hasExplicitLetterboxdUri = false;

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
            else if (h.Equals("Letterboxd URI", StringComparison.OrdinalIgnoreCase))
            {
                hasExplicitLetterboxdUri = true;
                if (uriIdx < 0)
                {
                    uriIdx = i;
                }
            }
            else if (uriIdx < 0 && h.Equals("URL", StringComparison.OrdinalIgnoreCase))
            {
                uriIdx = i;
            }
        }

        return new ColumnMap(titleIdx, yearIdx, imdbIdx, ratingIdx, titleTypeIdx, uriIdx, isFiveStar, hasExplicitLetterboxdUri);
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
        var trimmed = TrimOrNull(value)?.ToLowerInvariant();
        // Only title ids (tt + digits) are matchable; anything else (person ids, garbage)
        // falls back to title matching instead of poisoning the IMDb index / provider lookup.
        if (trimmed is null || trimmed.Length < 3 || !trimmed.StartsWith("tt", StringComparison.Ordinal))
        {
            return null;
        }

        for (int i = 2; i < trimmed.Length; i++)
        {
            if (!char.IsAsciiDigit(trimmed[i]))
            {
                return null;
            }
        }

        return trimmed;
    }

    private static bool TryParseRawRating(string? value, out double raw)
    {
        raw = 0;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out raw)
               && !double.IsNaN(raw)
               && !double.IsInfinity(raw)
               && raw > 0;
    }

    private static int? ParseRating(string? value, bool useFiveStarScale)
    {
        if (!TryParseRawRating(value, out var raw))
        {
            return null;
        }

        if (useFiveStarScale)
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
        private readonly Dictionary<string, Movie> _moviesByTmdb = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Movie> _moviesByImdb = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(string Title, int Year), Movie> _moviesByTitleYear = new();
        private readonly Dictionary<string, Movie> _moviesByTitle = new(StringComparer.Ordinal);

        private readonly Dictionary<string, TvShow> _showsByTmdb = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, TvShow> _showsByImdb = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(string Title, int Year), TvShow> _showsByTitleYear = new();
        private readonly Dictionary<string, TvShow> _showsByTitle = new(StringComparer.Ordinal);

        // Audit 2026-12-26 C-M5: title keys claimed by more than one distinct
        // row (remake same year, cloud card + local copy, two editions) are
        // ambiguous; title-based matching on them must not silently pick the
        // newest/first row. IMDb/TMDB id matches are unaffected.
        private readonly Dictionary<string, HashSet<int>> _movieTitleIds = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Title, int Year), HashSet<int>> _movieTitleYearIds = new();
        private readonly Dictionary<string, HashSet<int>> _showTitleIds = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Title, int Year), HashSet<int>> _showTitleYearIds = new();

        public static LibraryLookupIndex Build(IMovieRepository movies, ITvShowRepository? tvShows)
        {
            var index = new LibraryLookupIndex();

            foreach (var movie in movies.ListAllIncludingCloud())
            {
                index.AddMovie(movie);
            }

            if (tvShows is not null)
            {
                var allShows = tvShows is ITvShowSummaryReader summaryReader
                    ? summaryReader.ListAllSummaries().Select(s => s.Show)
                    : tvShows.ListAll();

                foreach (var show in allShows)
                {
                    index.AddShow(show);
                }
            }

            return index;
        }

        public void AddMovie(Movie movie, string? extraImdbId = null)
        {
            if (string.Equals(movie.Provider, "tmdb", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(movie.ExternalId))
            {
                _moviesByTmdb.TryAdd(movie.ExternalId.Trim(), movie);
            }
            else if (string.Equals(movie.Provider, "imdb", StringComparison.OrdinalIgnoreCase) &&
                     !string.IsNullOrWhiteSpace(movie.ExternalId))
            {
                _moviesByImdb.TryAdd(movie.ExternalId.Trim(), movie);
            }

            if (!string.IsNullOrWhiteSpace(extraImdbId))
            {
                _moviesByImdb.TryAdd(extraImdbId.Trim(), movie);
            }

            IndexTitle(_moviesByTitle, _moviesByTitleYear, _movieTitleIds, _movieTitleYearIds, movie, movie.Id, movie.Title, movie.Year);
            if (!string.IsNullOrWhiteSpace(movie.OriginalTitle))
            {
                IndexTitle(_moviesByTitle, _moviesByTitleYear, _movieTitleIds, _movieTitleYearIds, movie, movie.Id, movie.OriginalTitle, movie.Year);
            }
        }

        public void AddShow(TvShow show, string? extraImdbId = null)
        {
            if (string.Equals(show.Provider, "tmdb", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(show.ExternalId))
            {
                _showsByTmdb.TryAdd(show.ExternalId.Trim(), show);
            }
            else if (string.Equals(show.Provider, "imdb", StringComparison.OrdinalIgnoreCase) &&
                     !string.IsNullOrWhiteSpace(show.ExternalId))
            {
                _showsByImdb.TryAdd(show.ExternalId.Trim(), show);
            }

            if (!string.IsNullOrWhiteSpace(extraImdbId))
            {
                _showsByImdb.TryAdd(extraImdbId.Trim(), show);
            }

            IndexTitle(_showsByTitle, _showsByTitleYear, _showTitleIds, _showTitleYearIds, show, show.Id, show.Title, show.Year);
            if (!string.IsNullOrWhiteSpace(show.Data.OriginalTitle))
            {
                IndexTitle(_showsByTitle, _showsByTitleYear, _showTitleIds, _showTitleYearIds, show, show.Id, show.Data.OriginalTitle, show.Year);
            }
        }

        public Movie? FindMovieByTmdbId(string tmdbId) =>
            !string.IsNullOrWhiteSpace(tmdbId) && _moviesByTmdb.TryGetValue(tmdbId.Trim(), out var movie)
                ? movie
                : null;

        public TvShow? FindShowByTmdbId(string tmdbId) =>
            !string.IsNullOrWhiteSpace(tmdbId) && _showsByTmdb.TryGetValue(tmdbId.Trim(), out var show)
                ? show
                : null;

        private static void IndexTitle<T>(
            Dictionary<string, T> byTitle,
            Dictionary<(string Title, int Year), T> byTitleYear,
            Dictionary<string, HashSet<int>> titleIds,
            Dictionary<(string Title, int Year), HashSet<int>> titleYearIds,
            T item,
            int itemId,
            string title,
            int? itemYear)
        {
            var norm = MetadataScorer.NormalizeTitle(title);
            if (norm.Length == 0)
            {
                return;
            }

            byTitle.TryAdd(norm, item);
            if (!titleIds.TryGetValue(norm, out var ids))
            {
                ids = [];
                titleIds[norm] = ids;
            }
            // Same row indexed under Title + OriginalTitle (or re-added during
            // the import) shares one id and must not self-ambiguate.
            ids.Add(itemId);
            if (itemYear is { } year)
            {
                byTitleYear.TryAdd((norm, year), item);
                if (!titleYearIds.TryGetValue((norm, year), out var yearIds))
                {
                    yearIds = [];
                    titleYearIds[(norm, year)] = yearIds;
                }
                yearIds.Add(itemId);
            }
        }

        public MatchedMedia? Match(ExternalCsvEntry entry, out bool ambiguousTitle)
        {
            // An explicit Title Type is authoritative: a tvSeries row must not land its
            // rating/list membership on a same-title movie (and vice versa), matching the
            // cloud-card resolution path. Rows without a type keep the either-kind fallback.
            if (IsSeriesTitleType(entry.TitleType))
            {
                return MatchShow(entry, out ambiguousTitle);
            }

            if (IsMovieTitleType(entry.TitleType))
            {
                return MatchMovie(entry, out ambiguousTitle);
            }

            var movieMatch = MatchMovie(entry, out ambiguousTitle);
            if (movieMatch is not null || ambiguousTitle)
            {
                // An ambiguous movie title must not fall through to guessing a
                // same-title show either.
                return movieMatch;
            }
            return MatchShow(entry, out ambiguousTitle);
        }

        private MatchedMedia? MatchMovie(ExternalCsvEntry entry, out bool ambiguousTitle)
        {
            ambiguousTitle = false;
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
                if (_movieTitleYearIds.TryGetValue((norm, year), out var yearIds) && yearIds.Count > 1)
                {
                    ambiguousTitle = true;
                    return null;
                }
                if (_moviesByTitleYear.TryGetValue((norm, year), out var byTitleYear))
                {
                    return new MatchedMedia(byTitleYear, null);
                }

                return null;
            }

            if (_movieTitleIds.TryGetValue(norm, out var ids) && ids.Count > 1)
            {
                ambiguousTitle = true;
                return null;
            }
            return _moviesByTitle.TryGetValue(norm, out var byTitle)
                ? new MatchedMedia(byTitle, null)
                : null;
        }

        private MatchedMedia? MatchShow(ExternalCsvEntry entry, out bool ambiguousTitle)
        {
            ambiguousTitle = false;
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
                if (_showTitleYearIds.TryGetValue((norm, year), out var yearIds) && yearIds.Count > 1)
                {
                    ambiguousTitle = true;
                    return null;
                }
                if (_showsByTitleYear.TryGetValue((norm, year), out var byTitleYear))
                {
                    return new MatchedMedia(null, byTitleYear);
                }

                return null;
            }

            if (_showTitleIds.TryGetValue(norm, out var ids) && ids.Count > 1)
            {
                ambiguousTitle = true;
                return null;
            }
            return _showsByTitle.TryGetValue(norm, out var byTitle)
                ? new MatchedMedia(null, byTitle)
                : null;
        }

        public static bool IsSeriesTitleType(string? titleType) =>
            !string.IsNullOrWhiteSpace(titleType) &&
            (titleType.Contains("Series", StringComparison.OrdinalIgnoreCase) ||
             titleType.Equals("tvSpecial", StringComparison.OrdinalIgnoreCase));

        public static bool IsMovieTitleType(string? titleType) =>
            !string.IsNullOrWhiteSpace(titleType) &&
            (titleType.Equals("movie", StringComparison.OrdinalIgnoreCase) ||
             titleType.Equals("tvMovie", StringComparison.OrdinalIgnoreCase) ||
             titleType.Equals("short", StringComparison.OrdinalIgnoreCase) ||
             titleType.Equals("video", StringComparison.OrdinalIgnoreCase));
    }
}
