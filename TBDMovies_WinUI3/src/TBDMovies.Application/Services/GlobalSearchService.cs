using System.Globalization;

namespace TBDMovies.Application.Services;

public enum GlobalSearchEntryKind
{
    Movie,
    Show,
    CustomList,
    Episode,
}

public enum GlobalSearchMatchReason
{
    Title,
    Year,
    Genre,
    FileName,
    FilePath,
    Collection,
}

public sealed record GlobalSearchEntry(
    GlobalSearchEntryKind Kind,
    int Id,
    string Title,
    string? AlternateTitle,
    string? CanonicalTitle,
    int? Year,
    string KindLabel,
    IReadOnlyList<string>? Genres = null,
    IReadOnlyList<string>? FilePaths = null,
    string? CollectionName = null,
    int? RuntimeMinutes = null,
    bool? IsWatched = null,
    int? ShowId = null,
    int? SeasonNumber = null,
    int? EpisodeNumber = null);

public sealed record GlobalSearchResult(
    GlobalSearchEntry Entry,
    GlobalSearchMatchReason MatchReason,
    string? MatchedValue);

/// <summary>
/// Ranks local movies, TV shows, and custom lists for the Ctrl+K quick-search overlay.
/// </summary>
public static class GlobalSearchService
{
    public static IReadOnlyList<GlobalSearchEntry> Search(
        string? query,
        IReadOnlyList<GlobalSearchEntry> entries,
        int maxResults = 15) =>
        SearchWithContext(query, entries, maxResults)
            .Select(r => r.Entry)
            .ToArray();

    public static IReadOnlyList<GlobalSearchResult> SearchWithContext(
        string? query,
        IReadOnlyList<GlobalSearchEntry> entries,
        int maxResults = 15)
    {
        var trimmed = query?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || entries.Count == 0 || maxResults <= 0)
        {
            return [];
        }

        var parsed = ParseQuery(trimmed);
        var scored = new List<(GlobalSearchResult Result, int Rank)>();
        foreach (var entry in entries)
        {
            if (!MatchesFilters(entry, parsed))
            {
                continue;
            }

            if (parsed.CollectionQuery is not null)
            {
                var normalizedCollection = NormalizeForSearch(parsed.CollectionQuery);
                int collRank;
                if (StartsWith(entry.CollectionName, normalizedCollection))
                {
                    collRank = 0;
                }
                else if (Contains(entry.CollectionName, normalizedCollection))
                {
                    collRank = 1;
                }
                else
                {
                    continue;
                }

                if (parsed.TextQuery is not null)
                {
                    var (textRank, _, _) = Score(entry, NormalizeForSearch(parsed.TextQuery));
                    if (textRank == int.MaxValue)
                    {
                        continue;
                    }

                    collRank = collRank * 100 + textRank;
                }

                scored.Add((new GlobalSearchResult(entry, GlobalSearchMatchReason.Collection, entry.CollectionName), collRank));
                continue;
            }

            if (parsed.TextQuery is null)
            {
                var reason = parsed.RequireCollection ? GlobalSearchMatchReason.Collection : GlobalSearchMatchReason.Title;
                var matched = parsed.RequireCollection ? entry.CollectionName : entry.Title;
                scored.Add((new GlobalSearchResult(entry, reason, matched), 0));
                continue;
            }

            var (rank, reason2, matchedValue) = Score(entry, NormalizeForSearch(parsed.TextQuery));
            if (rank < int.MaxValue)
            {
                scored.Add((new GlobalSearchResult(entry, reason2, matchedValue), rank));
            }
        }

        return scored
            .OrderBy(x => x.Rank)
            .ThenBy(x => x.Result.Entry.Title, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(x => x.Result.Entry.Year ?? 0)
            .ThenBy(x => x.Result.Entry.Kind)
            .ThenBy(x => x.Result.Entry.Id)
            .Take(maxResults)
            .Select(x => x.Result)
            .ToArray();
    }

    public static string FormatSubtitle(GlobalSearchResult result, string? formattedYear = null)
    {
        var entry = result.Entry;
        var baseSubtitle = entry.Year is > 0
            ? $"{entry.KindLabel} · {formattedYear ?? entry.Year.Value.ToString(CultureInfo.InvariantCulture)}"
            : entry.KindLabel;

        return result.MatchReason switch
        {
            GlobalSearchMatchReason.Genre when !string.IsNullOrWhiteSpace(result.MatchedValue)
                => $"{baseSubtitle} · {result.MatchedValue}",
            GlobalSearchMatchReason.Collection when !string.IsNullOrWhiteSpace(result.MatchedValue)
                => $"{baseSubtitle} · {result.MatchedValue}",
            GlobalSearchMatchReason.FileName when !string.IsNullOrWhiteSpace(result.MatchedValue)
                => $"{baseSubtitle} · {ExtractFileName(result.MatchedValue)}",
            GlobalSearchMatchReason.FilePath when !string.IsNullOrWhiteSpace(result.MatchedValue)
                => $"{baseSubtitle} · {ExtractParentAndFileName(result.MatchedValue)}",
            _ => baseSubtitle,
        };
    }

    private static (int Rank, GlobalSearchMatchReason Reason, string? MatchedValue) Score(GlobalSearchEntry entry, string query)
    {
        if (StartsWith(entry.Title, query)) return (0, GlobalSearchMatchReason.Title, entry.Title);
        if (StartsWith(entry.AlternateTitle, query)) return (1, GlobalSearchMatchReason.Title, entry.AlternateTitle);
        if (StartsWith(entry.CanonicalTitle, query)) return (2, GlobalSearchMatchReason.Title, entry.CanonicalTitle);

        if (Contains(entry.Title, query)) return (3, GlobalSearchMatchReason.Title, entry.Title);
        if (Contains(entry.AlternateTitle, query)) return (4, GlobalSearchMatchReason.Title, entry.AlternateTitle);
        if (Contains(entry.CanonicalTitle, query)) return (5, GlobalSearchMatchReason.Title, entry.CanonicalTitle);

        if (entry.Year is > 0 &&
            entry.Year.Value.ToString(CultureInfo.InvariantCulture).Contains(query, StringComparison.Ordinal))
        {
            return (6, GlobalSearchMatchReason.Year, entry.Year.Value.ToString(CultureInfo.InvariantCulture));
        }

        var (genreRank, matchedGenre) = MatchList(entry.Genres, query, prefixRank: 7, containsRank: 8);
        if (genreRank < int.MaxValue)
        {
            return (genreRank, GlobalSearchMatchReason.Genre, matchedGenre);
        }

        if (!string.IsNullOrWhiteSpace(entry.CollectionName))
        {
            if (StartsWith(entry.CollectionName, query))
            {
                return (9, GlobalSearchMatchReason.Collection, entry.CollectionName);
            }

            if (Contains(entry.CollectionName, query))
            {
                return (10, GlobalSearchMatchReason.Collection, entry.CollectionName);
            }
        }

        var (fileRank, fileReason, matchedFile) = MatchFilePaths(entry.FilePaths, query);
        if (fileRank < int.MaxValue)
        {
            return (fileRank + 2, fileReason, matchedFile);
        }

        return (int.MaxValue, GlobalSearchMatchReason.Title, null);
    }

    private sealed record ParsedSearchQuery(
        bool RequireUnwatched,
        bool RequireList,
        bool RequireCollection,
        int? MaxRuntimeMinutes,
        int? MinRuntimeMinutes,
        string? CollectionQuery,
        string? TextQuery);

    private static ParsedSearchQuery ParseQuery(string trimmed)
    {
        var tokens = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        bool requireUnwatched = false;
        bool requireList = false;
        bool requireCollection = false;
        int? maxRuntime = null;
        int? minRuntime = null;
        var collectionTerms = new List<string>();
        var textTerms = new List<string>();

        foreach (var token in tokens)
        {
            if (token.StartsWith("unwatched:", StringComparison.OrdinalIgnoreCase))
            {
                requireUnwatched = true;
                var rest = token["unwatched:".Length..];
                if (rest.Length > 0) textTerms.Add(rest);
            }
            else if (token.StartsWith("list:", StringComparison.OrdinalIgnoreCase))
            {
                requireList = true;
                var rest = token["list:".Length..];
                if (rest.Length > 0) textTerms.Add(rest);
            }
            else if (token.StartsWith("collection:", StringComparison.OrdinalIgnoreCase))
            {
                requireCollection = true;
                var rest = token["collection:".Length..];
                if (rest.Length > 0) collectionTerms.Add(rest);
            }
            else if (TryParseRuntimeToken(token, out var isLessThan, out var minutes))
            {
                if (isLessThan)
                {
                    maxRuntime = maxRuntime.HasValue ? Math.Min(maxRuntime.Value, minutes) : minutes;
                }
                else
                {
                    minRuntime = minRuntime.HasValue ? Math.Max(minRuntime.Value, minutes) : minutes;
                }
            }
            else
            {
                textTerms.Add(token);
            }
        }

        string? collectionQuery = null;
        if (collectionTerms.Count > 0)
        {
            collectionQuery = string.Join(' ', collectionTerms);
        }
        else if (requireCollection && textTerms.Count > 0)
        {
            collectionQuery = string.Join(' ', textTerms);
            textTerms.Clear();
        }

        string? textQuery = textTerms.Count > 0 ? string.Join(' ', textTerms) : null;
        return new ParsedSearchQuery(requireUnwatched, requireList, requireCollection, maxRuntime, minRuntime, collectionQuery, textQuery);
    }

    private static bool TryParseRuntimeToken(string token, out bool isLessThan, out int minutes)
    {
        isLessThan = false;
        minutes = 0;
        if (token.Length < 3) return false;

        if (token[0] == '<') isLessThan = true;
        else if (token[0] == '>') isLessThan = false;
        else return false;

        if (char.ToLowerInvariant(token[^1]) != 'm') return false;

        return int.TryParse(token.AsSpan(1, token.Length - 2), NumberStyles.None, CultureInfo.InvariantCulture, out minutes)
            && minutes > 0;
    }

    private static bool MatchesFilters(GlobalSearchEntry entry, ParsedSearchQuery parsed)
    {
        if (parsed.RequireUnwatched && entry.IsWatched != false) return false;
        if (parsed.RequireList && entry.Kind != GlobalSearchEntryKind.CustomList) return false;
        if (parsed.RequireCollection && string.IsNullOrWhiteSpace(entry.CollectionName)) return false;

        if (parsed.MaxRuntimeMinutes.HasValue &&
            (entry.RuntimeMinutes is null or <= 0 || entry.RuntimeMinutes.Value >= parsed.MaxRuntimeMinutes.Value))
        {
            return false;
        }

        if (parsed.MinRuntimeMinutes.HasValue &&
            (entry.RuntimeMinutes is null or <= 0 || entry.RuntimeMinutes.Value <= parsed.MinRuntimeMinutes.Value))
        {
            return false;
        }

        return true;
    }

    private static (int Rank, string? MatchedValue) MatchList(
        IReadOnlyList<string>? values,
        string query,
        int prefixRank,
        int containsRank)
    {
        if (values is null || values.Count == 0)
        {
            return (int.MaxValue, null);
        }

        string? containsMatch = null;
        foreach (var value in values)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            if (StartsWith(value, query))
            {
                return (prefixRank, value);
            }

            if (containsMatch is null && Contains(value, query))
            {
                containsMatch = value;
            }
        }

        return containsMatch is not null ? (containsRank, containsMatch) : (int.MaxValue, null);
    }

    private static (int Rank, GlobalSearchMatchReason Reason, string? MatchedValue) MatchFilePaths(
        IReadOnlyList<string>? filePaths,
        string query)
    {
        if (filePaths is null || filePaths.Count == 0)
        {
            return (int.MaxValue, GlobalSearchMatchReason.FileName, null);
        }

        string? fileNameContains = null;
        string? fullPathContains = null;

        foreach (var path in filePaths)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            var fileName = ExtractFileName(path);

            if (StartsWith(fileName, query))
            {
                return (9, GlobalSearchMatchReason.FileName, path);
            }

            if (fileNameContains is null && Contains(fileName, query))
            {
                fileNameContains = path;
            }
            else if (fullPathContains is null && Contains(path, query))
            {
                fullPathContains = path;
            }
        }

        if (fileNameContains is not null) return (10, GlobalSearchMatchReason.FileName, fileNameContains);
        if (fullPathContains is not null) return (11, GlobalSearchMatchReason.FilePath, fullPathContains);
        return (int.MaxValue, GlobalSearchMatchReason.FileName, null);
    }

    private static bool StartsWith(string? candidate, string normalizedQuery) =>
        !string.IsNullOrWhiteSpace(candidate) &&
        NormalizeForSearch(candidate).StartsWith(normalizedQuery, StringComparison.CurrentCultureIgnoreCase);

    private static bool Contains(string? candidate, string normalizedQuery) =>
        !string.IsNullOrWhiteSpace(candidate) &&
        NormalizeForSearch(candidate).Contains(normalizedQuery, StringComparison.CurrentCultureIgnoreCase);

    private static string NormalizeForSearch(string text)
    {
        if (text.IndexOfAny(['أ', 'إ', 'آ']) < 0)
        {
            return text;
        }

        return text
            .Replace('أ', 'ا')
            .Replace('إ', 'ا')
            .Replace('آ', 'ا');
    }

    private static string ExtractFileName(string path)
    {
        var trimmed = path.TrimEnd('/', '\\');
        var lastSep = trimmed.LastIndexOfAny(['/', '\\']);
        return lastSep >= 0 && lastSep < trimmed.Length - 1
            ? trimmed[(lastSep + 1)..]
            : trimmed;
    }

    private static string ExtractParentAndFileName(string path)
    {
        var trimmed = path.TrimEnd('/', '\\');
        var lastSep = trimmed.LastIndexOfAny(['/', '\\']);
        if (lastSep <= 0)
        {
            return ExtractFileName(trimmed);
        }

        var parentSep = trimmed.LastIndexOfAny(['/', '\\'], lastSep - 1);
        return parentSep >= 0
            ? trimmed[(parentSep + 1)..]
            : trimmed;
    }
}
