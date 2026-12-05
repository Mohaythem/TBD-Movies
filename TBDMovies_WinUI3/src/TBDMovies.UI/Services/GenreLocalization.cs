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
}
