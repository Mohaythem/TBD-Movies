using System;
using System.Globalization;
using TBDMovies.Application.Text;

namespace TBDMovies.UI.Services;

/// <summary>Search display text without losing the catalog's canonical title.</summary>
internal static class MediaTitleSearch
{
    public static bool Matches(string title, string? canonicalTitle, int year, string query)
    {
        // Fold Arabic/Persian digits on both sides so a query typed with an
        // Arabic keyboard ("٢٠٠٨") matches the ASCII year/title digits and
        // vice versa. A missing year (0) must never match a "0" query.
        var foldedQuery = AsciiDigits.FoldToAscii(query);
        return AsciiDigits.FoldToAscii(title).Contains(foldedQuery, StringComparison.CurrentCultureIgnoreCase)
            || (canonicalTitle is not null
                && AsciiDigits.FoldToAscii(canonicalTitle).Contains(foldedQuery, StringComparison.CurrentCultureIgnoreCase))
            || (year > 0
                && year.ToString(CultureInfo.InvariantCulture).Contains(foldedQuery, StringComparison.Ordinal));
    }
}
