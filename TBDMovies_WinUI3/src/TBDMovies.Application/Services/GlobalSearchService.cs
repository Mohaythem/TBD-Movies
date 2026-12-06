using System.Globalization;

namespace TBDMovies.Application.Services;

public enum GlobalSearchEntryKind
{
    Movie,
    Show,
    CustomList,
}

public sealed record GlobalSearchEntry(
    GlobalSearchEntryKind Kind,
    int Id,
    string Title,
    string? AlternateTitle,
    string? CanonicalTitle,
    int? Year,
    string KindLabel);

/// <summary>
/// Ranks local movies, TV shows, and custom lists for the Ctrl+K quick-search overlay.
/// </summary>
public static class GlobalSearchService
{
    public static IReadOnlyList<GlobalSearchEntry> Search(
        string? query,
        IReadOnlyList<GlobalSearchEntry> entries,
        int maxResults = 15)
    {
        var trimmed = query?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || entries.Count == 0 || maxResults <= 0)
        {
            return [];
        }

        var scored = new List<(GlobalSearchEntry Entry, int Rank)>();
        foreach (var entry in entries)
        {
            var rank = Score(entry, trimmed);
            if (rank < int.MaxValue)
            {
                scored.Add((entry, rank));
            }
        }

        return scored
            .OrderBy(x => x.Rank)
            .ThenBy(x => x.Entry.Title, StringComparer.CurrentCultureIgnoreCase)
            .Take(maxResults)
            .Select(x => x.Entry)
            .ToArray();
    }

    private static int Score(GlobalSearchEntry entry, string query)
    {
        var hasTitle = !string.IsNullOrWhiteSpace(entry.Title);
        if (hasTitle && entry.Title.StartsWith(query, StringComparison.CurrentCultureIgnoreCase)) return 0;
        if (!string.IsNullOrWhiteSpace(entry.AlternateTitle) &&
            entry.AlternateTitle.StartsWith(query, StringComparison.CurrentCultureIgnoreCase)) return 1;
        if (!string.IsNullOrWhiteSpace(entry.CanonicalTitle) &&
            entry.CanonicalTitle.StartsWith(query, StringComparison.CurrentCultureIgnoreCase)) return 2;

        if (hasTitle && entry.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)) return 3;
        if (!string.IsNullOrWhiteSpace(entry.AlternateTitle) &&
            entry.AlternateTitle.Contains(query, StringComparison.CurrentCultureIgnoreCase)) return 4;
        if (!string.IsNullOrWhiteSpace(entry.CanonicalTitle) &&
            entry.CanonicalTitle.Contains(query, StringComparison.CurrentCultureIgnoreCase)) return 5;

        if (entry.Year is > 0 &&
            entry.Year.Value.ToString(CultureInfo.InvariantCulture).Contains(query, StringComparison.Ordinal))
        {
            return 6;
        }

        return int.MaxValue;
    }
}
