using System.Globalization;
using System.Text;
using System.Text.Json;

namespace TBDMovies.Application.Services;

/// <summary>
/// Formats the user's movies and TV shows into rich CSV, JSON, or plain-text exports.
/// </summary>
public static class LibraryExportFormatter
{
    public sealed record ExportRow(
        string Kind,
        string Title,
        string? EnglishTitle,
        string? ArabicTitle,
        int? Year,
        string? TmdbId,
        bool Watched,
        int? PersonalRating,
        bool Favorite,
        bool Watchlist,
        IReadOnlyList<string> Genres,
        int? SeasonsCount = null,
        int? EpisodesCount = null,
        int? WatchedEpisodesCount = null);

    public static string FormatCsv(IReadOnlyList<ExportRow> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Kind,Title,EnglishTitle,ArabicTitle,Year,TmdbId,Watched,PersonalRating,Favorite,Watchlist,Genres,SeasonsCount,EpisodesCount,WatchedEpisodesCount");
        foreach (var row in rows)
        {
            sb.Append(CsvCell(row.Kind)).Append(',');
            sb.Append(CsvCell(row.Title)).Append(',');
            sb.Append(CsvCell(row.EnglishTitle)).Append(',');
            sb.Append(CsvCell(row.ArabicTitle)).Append(',');
            sb.Append(row.Year is > 0 ? row.Year.Value.ToString(CultureInfo.InvariantCulture) : string.Empty).Append(',');
            sb.Append(CsvCell(row.TmdbId)).Append(',');
            sb.Append(row.Watched ? "Yes" : "No").Append(',');
            sb.Append(row.PersonalRating is >= 1 and <= 10 ? row.PersonalRating.Value.ToString(CultureInfo.InvariantCulture) : string.Empty).Append(',');
            sb.Append(row.Favorite ? "Yes" : "No").Append(',');
            sb.Append(row.Watchlist ? "Yes" : "No").Append(',');
            sb.Append(CsvCell(string.Join("; ", row.Genres ?? Array.Empty<string>()))).Append(',');
            sb.Append(row.SeasonsCount?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',');
            sb.Append(row.EpisodesCount?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',');
            sb.AppendLine(row.WatchedEpisodesCount?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);
        }
        return sb.ToString();
    }

    public static string FormatJson(IReadOnlyList<ExportRow> rows, DateTimeOffset? generatedAt = null)
    {
        var payload = new
        {
            generatedAt = (generatedAt ?? DateTimeOffset.UtcNow).ToString("O", CultureInfo.InvariantCulture),
            totalCount = rows.Count,
            items = rows.Select(r => new
            {
                kind = r.Kind,
                title = r.Title,
                englishTitle = r.EnglishTitle,
                arabicTitle = r.ArabicTitle,
                year = r.Year is > 0 ? r.Year : null,
                tmdbId = string.IsNullOrWhiteSpace(r.TmdbId) ? null : r.TmdbId,
                watched = r.Watched,
                personalRating = r.PersonalRating is >= 1 and <= 10 ? r.PersonalRating : null,
                favorite = r.Favorite,
                watchlist = r.Watchlist,
                genres = r.Genres ?? Array.Empty<string>(),
                seasonsCount = r.SeasonsCount,
                episodesCount = r.EpisodesCount,
                watchedEpisodesCount = r.WatchedEpisodesCount,
            }),
        };

        return JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
    }

    public static string FormatText(IReadOnlyList<ExportRow> movies, IReadOnlyList<ExportRow> shows, DateTimeOffset? generatedAt = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("================================================================================");
        sb.AppendLine("TBD Movies - Library Export");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Generated: {(generatedAt ?? DateTimeOffset.Now):yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Total Movies: {movies.Count} | Total TV Shows: {shows.Count}");
        sb.AppendLine("================================================================================");
        sb.AppendLine();

        sb.AppendLine("--- SECTION 1: MOVIES ---");
        sb.AppendLine();
        if (movies.Count == 0)
        {
            sb.AppendLine("(No movies in library)");
        }
        else
        {
            for (int i = 0; i < movies.Count; i++)
            {
                var movie = movies[i];
                var yearStr = movie.Year is > 0 ? movie.Year.Value.ToString(CultureInfo.InvariantCulture) : "N/A";
                var tmdbId = string.IsNullOrWhiteSpace(movie.TmdbId) ? "N/A" : movie.TmdbId;
                var watched = movie.Watched ? "Yes" : "No";
                var rating = movie.PersonalRating is >= 1 and <= 10 ? $" | My Rating: {movie.PersonalRating}/10" : string.Empty;
                sb.AppendLine(CultureInfo.InvariantCulture, $"{i + 1}. {movie.Title} ({yearStr}) | TMDB ID: {tmdbId} | Watched: {watched}{rating}");
            }
        }
        sb.AppendLine();

        sb.AppendLine("--- SECTION 2: TV SHOWS ---");
        sb.AppendLine();
        if (shows.Count == 0)
        {
            sb.AppendLine("(No TV shows in library)");
        }
        else
        {
            for (int i = 0; i < shows.Count; i++)
            {
                var show = shows[i];
                var yearStr = show.Year is > 0 ? show.Year.Value.ToString(CultureInfo.InvariantCulture) : "N/A";
                var tmdbId = string.IsNullOrWhiteSpace(show.TmdbId) ? "N/A" : show.TmdbId;
                var seasons = show.SeasonsCount ?? 0;
                var episodes = show.EpisodesCount ?? 0;
                var watchedEps = show.WatchedEpisodesCount ?? 0;
                var seasonText = $"{seasons} {(seasons == 1 ? "Season" : "Seasons")}";
                var episodeText = $"{episodes} {(episodes == 1 ? "Episode" : "Episodes")}";
                var rating = show.PersonalRating is >= 1 and <= 10 ? $" | My Rating: {show.PersonalRating}/10" : string.Empty;
                sb.AppendLine(CultureInfo.InvariantCulture, $"{i + 1}. {show.Title} ({yearStr}) | TMDB ID: {tmdbId} | {seasonText}, {episodeText} | Watched: {watchedEps}/{episodes} watched{rating}");
            }
        }

        return sb.ToString();
    }

    private static string CsvCell(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        // Audit 2026-12-29 B: spreadsheet apps also treat a formula char after leading
        // whitespace as a formula, so check both the raw first char (\t/\r) and the
        // first non-whitespace character.
        var firstNonWhitespace = value.AsSpan().TrimStart();
        var safeValue = (value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
                        || (firstNonWhitespace.Length > 0 && firstNonWhitespace[0] is '=' or '+' or '-' or '@')
            ? "'" + value
            : value;
        if (safeValue.Contains('"') || safeValue.Contains(',') || safeValue.Contains('\n') || safeValue.Contains('\r'))
        {
            return "\"" + safeValue.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        }
        return safeValue;
    }
}
