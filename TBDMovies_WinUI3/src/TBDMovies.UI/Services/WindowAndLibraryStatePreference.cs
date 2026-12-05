using System;
using System.Text.Json;
using TBDMovies.Application.Services;

namespace TBDMovies.UI.Services;

public sealed record WindowBoundsState(int X, int Y, int Width, int Height, bool IsMaximized);

public static class WindowBoundsPreference
{
    private const int MinValidWidth = 400;
    private const int MinValidHeight = 300;

    public static WindowBoundsState? Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            if (!root.TryGetProperty("width", out var wProp) || !wProp.TryGetInt32(out var width) || width < MinValidWidth)
                return null;
            if (!root.TryGetProperty("height", out var hProp) || !hProp.TryGetInt32(out var height) || height < MinValidHeight)
                return null;

            var x = root.TryGetProperty("x", out var xProp) && xProp.TryGetInt32(out var xVal) ? xVal : 0;
            var y = root.TryGetProperty("y", out var yProp) && yProp.TryGetInt32(out var yVal) ? yVal : 0;
            var isMaximized = root.TryGetProperty("isMaximized", out var mProp) && mProp.ValueKind == JsonValueKind.True;

            return new WindowBoundsState(x, y, width, height, isMaximized);
        }
        catch
        {
            return null;
        }
    }

    public static string Serialize(WindowBoundsState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return JsonSerializer.Serialize(new
        {
            x = state.X,
            y = state.Y,
            width = Math.Max(MinValidWidth, state.Width),
            height = Math.Max(MinValidHeight, state.Height),
            isMaximized = state.IsMaximized
        });
    }

    public static WindowBoundsState ClampToWorkArea(
        WindowBoundsState saved,
        int minWidth,
        int minHeight,
        int workX,
        int workY,
        int workWidth,
        int workHeight)
    {
        var width = Math.Clamp(saved.Width, minWidth, Math.Max(minWidth, workWidth));
        var height = Math.Clamp(saved.Height, minHeight, Math.Max(minHeight, workHeight));
        var maxX = workX + Math.Max(0, workWidth - width);
        var maxY = workY + Math.Max(0, workHeight - height);
        var x = Math.Clamp(saved.X, workX, maxX);
        var y = Math.Clamp(saved.Y, workY, maxY);
        return new WindowBoundsState(x, y, width, height, saved.IsMaximized);
    }
}

public sealed record LibraryStateSnapshot(
    string MediaTypeFilter,
    string Sort,
    bool SortDescending,
    LibraryTriFilter Local,
    LibraryTriFilter Watched,
    LibraryTriFilter Excluded,
    string? Genre,
    LibraryYearRange Year,
    LibraryMatchFilter Match,
    bool RatedOnly = false)
{
    public static LibraryStateSnapshot Default { get; } = new(
        MediaTypeFilter: "all",
        Sort: "recent",
        SortDescending: true,
        Local: LibraryTriFilter.All,
        Watched: LibraryTriFilter.All,
        Excluded: LibraryTriFilter.Exclude,
        Genre: null,
        Year: LibraryYearRange.All,
        Match: LibraryMatchFilter.All,
        RatedOnly: false);
}

public static class LibraryStatePreference
{
    public static LibraryStateSnapshot Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return LibraryStateSnapshot.Default;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return LibraryStateSnapshot.Default;

            var mediaType = root.TryGetProperty("mediaType", out var mtProp) && mtProp.ValueKind == JsonValueKind.String
                ? mtProp.GetString()?.Trim().ToLowerInvariant() switch
                {
                    "movies" => "movies",
                    "shows" => "shows",
                    _ => "all"
                }
                : "all";

            var sort = root.TryGetProperty("sort", out var sProp) && sProp.ValueKind == JsonValueKind.String
                ? sProp.GetString()?.Trim().ToLowerInvariant() switch
                {
                    "title" => "title",
                    "added" => "added",
                    "year" => "year",
                    "rating" => "rating",
                    "myrating" => "myrating",
                    _ => "recent"
                }
                : "recent";

            var sortDesc = root.TryGetProperty("sortDescending", out var sdProp)
                ? sdProp.ValueKind != JsonValueKind.False
                : sort != "title";

            var local = ParseTri(root, "local", LibraryTriFilter.All);
            var watched = ParseTri(root, "watched", LibraryTriFilter.All);
            var excluded = ParseTri(root, "excluded", LibraryTriFilter.Exclude);

            var genre = root.TryGetProperty("genre", out var gProp) && gProp.ValueKind == JsonValueKind.String
                ? gProp.GetString()?.Trim()
                : null;
            if (string.IsNullOrWhiteSpace(genre)) genre = null;

            var year = root.TryGetProperty("year", out var yProp) && yProp.ValueKind == JsonValueKind.String &&
                       Enum.TryParse<LibraryYearRange>(yProp.GetString(), ignoreCase: true, out var yr) &&
                       Enum.IsDefined(yr)
                ? yr
                : LibraryYearRange.All;

            var match = root.TryGetProperty("match", out var mProp) && mProp.ValueKind == JsonValueKind.String &&
                        Enum.TryParse<LibraryMatchFilter>(mProp.GetString(), ignoreCase: true, out var mf) &&
                        Enum.IsDefined(mf)
                ? mf
                : LibraryMatchFilter.All;

            var ratedOnly = root.TryGetProperty("ratedOnly", out var roProp) && roProp.ValueKind == JsonValueKind.True;

            return new LibraryStateSnapshot(mediaType, sort, sortDesc, local, watched, excluded, genre, year, match, ratedOnly);
        }
        catch
        {
            return LibraryStateSnapshot.Default;
        }
    }

    public static string Serialize(LibraryStateSnapshot state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return JsonSerializer.Serialize(new
        {
            mediaType = state.MediaTypeFilter,
            sort = state.Sort,
            sortDescending = state.SortDescending,
            local = state.Local.ToString(),
            watched = state.Watched.ToString(),
            excluded = state.Excluded.ToString(),
            genre = state.Genre,
            year = state.Year.ToString(),
            match = state.Match.ToString(),
            ratedOnly = state.RatedOnly
        });
    }

    private static LibraryTriFilter ParseTri(JsonElement root, string name, LibraryTriFilter fallback)
    {
        if (root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String &&
            Enum.TryParse<LibraryTriFilter>(prop.GetString(), ignoreCase: true, out var parsed) &&
            Enum.IsDefined(parsed))
        {
            return parsed;
        }
        return fallback;
    }
}
