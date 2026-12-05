using TBDMovies.Application.Services;
using TBDMovies.UI.Services;
using Xunit;

namespace TBDMovies.Tests.UI;

public sealed class WindowAndLibraryPersistenceTests
{
    [Fact]
    public void WindowBoundsPreference_RoundTripsAndClampsToWorkArea()
    {
        var original = new WindowBoundsState(120, 80, 1440, 900, IsMaximized: true);
        var json = WindowBoundsPreference.Serialize(original);
        var parsed = WindowBoundsPreference.Parse(json);

        Assert.NotNull(parsed);
        Assert.Equal(original, parsed);

        // Reject corrupt or undersized payloads
        Assert.Null(WindowBoundsPreference.Parse(null));
        Assert.Null(WindowBoundsPreference.Parse("{bad json"));
        Assert.Null(WindowBoundsPreference.Parse("""{"x":0,"y":0,"width":200,"height":200}"""));

        // Clamp off-screen negative position to monitor work area
        var clamped = WindowBoundsPreference.ClampToWorkArea(
            new WindowBoundsState(-5000, -5000, 1600, 1000, false),
            minWidth: 900,
            minHeight: 600,
            workX: 0,
            workY: 0,
            workWidth: 1920,
            workHeight: 1040);
        Assert.Equal(0, clamped.X);
        Assert.Equal(0, clamped.Y);
        Assert.Equal(1600, clamped.Width);
        Assert.Equal(1000, clamped.Height);
    }

    [Fact]
    public void LibraryStatePreference_RoundTripsAndFallsBackSafely()
    {
        var original = new LibraryStateSnapshot(
            MediaTypeFilter: "shows",
            Sort: "myrating",
            SortDescending: false,
            Local: LibraryTriFilter.Include,
            Watched: LibraryTriFilter.Exclude,
            Excluded: LibraryTriFilter.All,
            Genre: "Sci-Fi",
            Year: LibraryYearRange.Y2010s,
            Match: LibraryMatchFilter.Matched,
            RatedOnly: true);

        var json = LibraryStatePreference.Serialize(original);
        var parsed = LibraryStatePreference.Parse(json);
        Assert.Equal(original, parsed);

        Assert.Equal(LibraryStateSnapshot.Default, LibraryStatePreference.Parse(null));
        Assert.Equal(LibraryStateSnapshot.Default, LibraryStatePreference.Parse("{not-json"));
    }
}
