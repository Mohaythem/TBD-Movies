using System.Globalization;

namespace TBDMovies.Application.Services;

/// <summary>
/// Represents an in-progress movie or episode surfaced at the top of the Ctrl+K Command Palette.
/// </summary>
public sealed record CommandPaletteContinueItem(
    int? MovieId,
    int? ShowId,
    int? EpisodeId,
    string Title,
    int? Year,
    int? SeasonNumber,
    int? EpisodeNumber,
    string? EpisodeTitle,
    string? FilePath,
    double? ResumeSeconds,
    double? DurationSeconds,
    DateTimeOffset StartedAt)
{
    public bool IsPlayable =>
        !string.IsNullOrWhiteSpace(FilePath) && (MovieId is > 0 || EpisodeId is > 0);
}

/// <summary>
/// Declarative bilingual filter-jump command triggered by `&gt;` in the Ctrl+K Command Palette.
/// </summary>
public sealed record CommandPaletteFilterCommand(
    string CommandId,
    string TitleKey,
    string IconGlyph,
    LibraryNavigationFilter? LibraryFilter = null,
    string? SystemListKey = null,
    IReadOnlyList<string>? SearchAliases = null);

/// <summary>
/// Pure, headless business logic for the actionable Ctrl+K Command Palette:
/// Continue Watching selection, Direct Play eligibility, and bilingual EN/AR `&gt;` filter-jump commands.
/// </summary>
public static class CommandPaletteCommands
{
    private const double MinResumeSeconds = 10.0;
    private const double MaxCompletionRatio = 0.80;

    private static readonly CommandPaletteFilterCommand[] s_filterJumpCommands =
    {
        new(
            CommandId: "filter-watchlist",
            TitleKey: "CommandFilterWatchlist",
            IconGlyph: "\uE728",
            SystemListKey: "watch-later",
            SearchAliases: new[]
            {
                "watchlist", "watch later", "to watch",
                "قائمة المشاهدة", "المشاهدة لاحقا", "لاحقا"
            }),
        new(
            CommandId: "filter-unwatched",
            TitleKey: "CommandFilterUnwatched",
            IconGlyph: "\uED1A",
            LibraryFilter: new LibraryNavigationFilter(MediaTypeFilter: "all", WatchedFilter: LibraryTriFilter.Exclude),
            SearchAliases: new[]
            {
                "unwatched", "not watched", "unseen",
                "غير مشاهد", "غير مشاهدة", "لم يشاهد"
            }),
        new(
            CommandId: "filter-favorites",
            TitleKey: "CommandFilterFavorites",
            IconGlyph: "\uE734",
            SystemListKey: "favorites",
            SearchAliases: new[]
            {
                "favorites", "favourites", "fav", "starred",
                "المفضلة", "مفضلة", "مفضل"
            }),
        new(
            CommandId: "filter-local",
            TitleKey: "CommandFilterLocal",
            IconGlyph: "\uEDA2",
            LibraryFilter: new LibraryNavigationFilter(MediaTypeFilter: "all", LocalFilter: LibraryTriFilter.Include),
            SearchAliases: new[]
            {
                "local", "offline", "on disk", "downloaded",
                "محلي", "محلية", "على الجهاز"
            }),
        new(
            CommandId: "filter-movies",
            TitleKey: "CommandFilterMovies",
            IconGlyph: "\uE8B2",
            LibraryFilter: new LibraryNavigationFilter(MediaTypeFilter: "movies"),
            SearchAliases: new[]
            {
                "movies", "films", "movie",
                "أفلام", "الأفلام", "فيلم"
            }),
        new(
            CommandId: "filter-shows",
            TitleKey: "CommandFilterTvShows",
            IconGlyph: "\uE7F4",
            LibraryFilter: LibraryNavigationFilter.ForTvShows(),
            SearchAliases: new[]
            {
                "tv shows", "tv", "shows", "series",
                "مسلسلات", "المسلسلات", "مسلسل"
            }),
    };

    public static IReadOnlyList<CommandPaletteFilterCommand> FilterJumpCommands => s_filterJumpCommands;

    /// <summary>
    /// Selects the top in-progress movies/episodes that have saved playback progress
    /// (at least 10 seconds and below the 80% completion threshold), ordered most recent first.
    /// </summary>
    public static IReadOnlyList<CommandPaletteContinueItem> SelectTopContinueWatching(
        IReadOnlyList<CommandPaletteContinueItem>? items,
        int maxItems = 3)
    {
        if (items is null || items.Count == 0 || maxItems <= 0)
        {
            return Array.Empty<CommandPaletteContinueItem>();
        }

        return items
            .Where(HasSavedProgress)
            .OrderByDescending(i => i.StartedAt)
            .ThenBy(i => i.Title, StringComparer.CurrentCultureIgnoreCase)
            .Take(maxItems)
            .ToArray();
    }

    public static bool HasSavedProgress(CommandPaletteContinueItem? item)
    {
        // Audit 2026-12-29 B: NaN/Infinity progress (corrupt row) is not saved progress.
        // Audit 2026-12-31 B-S2: a present-but-non-finite duration is equally
        // corrupt; it previously fell through the ratio check below and the
        // row counted as in-progress forever. An absent (null) or non-positive
        // finite duration still means "unknown" and keeps the row.
        if (item is null || item.ResumeSeconds is not >= MinResumeSeconds
            || !double.IsFinite(item.ResumeSeconds.Value)
            || (item.DurationSeconds is { } duration && !double.IsFinite(duration)))
        {
            return false;
        }

        if (item.DurationSeconds is > 0 && double.IsFinite(item.DurationSeconds.Value) &&
            item.ResumeSeconds.Value / item.DurationSeconds.Value >= MaxCompletionRatio)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Formats a calm subtitle for a Continue Watching palette row.
    /// </summary>
    public static string FormatContinueSubtitle(
        CommandPaletteContinueItem item,
        string continueLabel,
        string? formattedResumeLabel)
    {
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(continueLabel))
        {
            parts.Add(continueLabel.Trim());
        }

        if (item.SeasonNumber is >= 0 && item.EpisodeNumber is > 0)
        {
            parts.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"S{item.SeasonNumber.Value:D2}E{item.EpisodeNumber.Value:D2}"));
        }

        if (!string.IsNullOrWhiteSpace(formattedResumeLabel))
        {
            parts.Add(formattedResumeLabel.Trim());
        }

        return string.Join(" · ", parts);
    }

    /// <summary>
    /// Returns true when a search result has at least one local media file and can be launched via Direct Play.
    /// </summary>
    public static bool CanDirectPlay(GlobalSearchEntry? entry)
    {
        if (entry is null)
        {
            return false;
        }

        if (entry.Kind is not (GlobalSearchEntryKind.Movie or GlobalSearchEntryKind.Episode or GlobalSearchEntryKind.Show))
        {
            return false;
        }

        return !string.IsNullOrWhiteSpace(GetPrimaryLocalFilePath(entry));
    }

    public static string? GetPrimaryLocalFilePath(GlobalSearchEntry? entry)
    {
        if (entry?.FilePaths is null || entry.FilePaths.Count == 0)
        {
            return null;
        }

        foreach (var path in entry.FilePaths)
        {
            if (!string.IsNullOrWhiteSpace(path))
            {
                return path;
            }
        }

        return null;
    }

    public static bool IsCommandModeQuery(string? rawQuery, out string commandQuery)
    {
        var trimmed = rawQuery?.Trim() ?? string.Empty;
        if (!trimmed.StartsWith('>'))
        {
            commandQuery = string.Empty;
            return false;
        }

        commandQuery = trimmed[1..].Trim();
        return true;
    }

    /// <summary>
    /// Matches bilingual EN/AR filter-jump commands when the query starts with `&gt;`.
    /// Prefix matches rank before substring matches; Arabic alef/teh-marbuta/alef-maksura are normalized.
    /// </summary>
    public static IReadOnlyList<CommandPaletteFilterCommand> MatchFilterJumpCommands(
        string? rawQuery,
        Func<string, string>? localizeTitle = null)
    {
        if (!IsCommandModeQuery(rawQuery, out var commandQuery))
        {
            return Array.Empty<CommandPaletteFilterCommand>();
        }

        if (commandQuery.Length == 0)
        {
            return s_filterJumpCommands;
        }

        var normalizedQuery = NormalizeForBilingualSearch(commandQuery);
        var scored = new List<(CommandPaletteFilterCommand Command, int Rank, int OriginalIndex)>();

        for (var i = 0; i < s_filterJumpCommands.Length; i++)
        {
            var cmd = s_filterJumpCommands[i];
            var rank = ScoreCommand(cmd, normalizedQuery, localizeTitle);
            if (rank < int.MaxValue)
            {
                scored.Add((cmd, rank, i));
            }
        }

        return scored
            .OrderBy(x => x.Rank)
            .ThenBy(x => x.OriginalIndex)
            .Select(x => x.Command)
            .ToArray();
    }

    public static CommandPaletteFilterCommand? FindFilterJumpCommand(string? commandId)
    {
        if (string.IsNullOrWhiteSpace(commandId))
        {
            return null;
        }

        foreach (var cmd in s_filterJumpCommands)
        {
            if (string.Equals(cmd.CommandId, commandId, StringComparison.OrdinalIgnoreCase))
            {
                return cmd;
            }
        }

        return null;
    }

    public static string NormalizeForBilingualSearch(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        if (text.IndexOfAny(new[] { 'أ', 'إ', 'آ', 'ة', 'ى' }) < 0)
        {
            return text;
        }

        return text
            .Replace('أ', 'ا')
            .Replace('إ', 'ا')
            .Replace('آ', 'ا')
            .Replace('ة', 'ه')
            .Replace('ى', 'ي');
    }

    private static int ScoreCommand(
        CommandPaletteFilterCommand cmd,
        string normalizedQuery,
        Func<string, string>? localizeTitle)
    {
        var best = int.MaxValue;

        if (localizeTitle is not null)
        {
            var localized = localizeTitle(cmd.TitleKey);
            if (!string.IsNullOrWhiteSpace(localized))
            {
                var norm = NormalizeForBilingualSearch(localized);
                if (norm.StartsWith(normalizedQuery, StringComparison.CurrentCultureIgnoreCase))
                {
                    best = Math.Min(best, 0);
                }
                else if (norm.Contains(normalizedQuery, StringComparison.CurrentCultureIgnoreCase))
                {
                    best = Math.Min(best, 2);
                }
            }
        }

        if (cmd.SearchAliases is not null)
        {
            foreach (var alias in cmd.SearchAliases)
            {
                if (string.IsNullOrWhiteSpace(alias)) continue;
                var norm = NormalizeForBilingualSearch(alias);
                if (norm.StartsWith(normalizedQuery, StringComparison.CurrentCultureIgnoreCase))
                {
                    best = Math.Min(best, 1);
                }
                else if (norm.Contains(normalizedQuery, StringComparison.CurrentCultureIgnoreCase))
                {
                    best = Math.Min(best, 3);
                }
            }
        }

        return best;
    }
}
