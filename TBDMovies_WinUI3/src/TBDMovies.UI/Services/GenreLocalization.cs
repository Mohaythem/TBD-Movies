using UiLanguage = TBDMovies.Domain.Configuration.UiLanguage;

namespace TBDMovies.UI.Services;

/// <summary>Bidirectional translation helper for standard TMDB movie and TV genres.</summary>
public static class GenreLocalization
{
    private static readonly (string English, string Arabic)[] StandardGenres =
    [
        ("Action", "أكشن"),
        ("Adventure", "مغامرة"),
        ("Animation", "رسوم متحركة"),
        ("Comedy", "كوميديا"),
        ("Crime", "جريمة"),
        ("Documentary", "وثائقي"),
        ("Drama", "دراما"),
        ("Family", "عائلي"),
        ("Fantasy", "فانتازيا"),
        ("History", "تاريخ"),
        ("Horror", "رعب"),
        ("Music", "موسيقى"),
        ("Mystery", "غموض"),
        ("Romance", "رومانسي"),
        ("Science Fiction", "خيال علمي"),
        ("TV Movie", "فيلم تلفزيوني"),
        ("Thriller", "إثارة"),
        ("War", "حرب"),
        ("Western", "غربي"),
        ("Action & Adventure", "أكشن ومغامرة"),
        ("Kids", "أطفال"),
        ("News", "أخبار"),
        ("Reality", "تلفزيون الواقع"),
        ("Sci-Fi & Fantasy", "خيال علمي وفانتازيا"),
        ("Soap", "دراما يومية"),
        ("Talk", "حواري"),
        ("War & Politics", "حرب وسياسة"),
    ];

    private static readonly IReadOnlyDictionary<string, string> EnglishToArabic =
        StandardGenres.ToDictionary(pair => pair.English, pair => pair.Arabic, StringComparer.OrdinalIgnoreCase);

    private static readonly IReadOnlyDictionary<string, string> ArabicToEnglish =
        StandardGenres.ToDictionary(pair => pair.Arabic, pair => pair.English, StringComparer.OrdinalIgnoreCase);

    /// <summary>Translates a standard TMDB movie or TV genre name to the requested UI language when known.</summary>
    public static string Translate(string? genre, UiLanguage language)
    {
        if (string.IsNullOrWhiteSpace(genre))
        {
            return string.Empty;
        }

        var trimmed = genre.Trim();
        if (language == UiLanguage.Arabic)
        {
            return EnglishToArabic.TryGetValue(trimmed, out var arabic) ? arabic : trimmed;
        }

        return ArabicToEnglish.TryGetValue(trimmed, out var english) ? english : trimmed;
    }

    /// <summary>
    /// Returns each genre alongside its English/Arabic translation (preferred language first)
    /// so quick search matches queries in either language.
    /// </summary>
    public static IReadOnlyList<string> ExpandBilingual(IReadOnlyList<string>? genres, UiLanguage preferredLanguage)
    {
        if (genres is null || genres.Count == 0)
        {
            return Array.Empty<string>();
        }

        var secondaryLanguage = preferredLanguage == UiLanguage.Arabic ? UiLanguage.English : UiLanguage.Arabic;
        var expanded = new List<string>(genres.Count * 2);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var genre in genres)
        {
            if (string.IsNullOrWhiteSpace(genre))
            {
                continue;
            }

            var primary = Translate(genre, preferredLanguage);
            if (!string.IsNullOrWhiteSpace(primary) && seen.Add(primary))
            {
                expanded.Add(primary);
            }

            var secondary = Translate(genre, secondaryLanguage);
            if (!string.IsNullOrWhiteSpace(secondary) && seen.Add(secondary))
            {
                expanded.Add(secondary);
            }
        }

        return expanded.ToArray();
    }
}
