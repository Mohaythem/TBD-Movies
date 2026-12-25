using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Metadata;
using TBDMovies.Infrastructure.Persistence;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Xunit;

namespace TBDMovies.Tests.Infrastructure;

/// <summary>
/// 2026-12-25 slice 4 pick 2: GetLibraryStatistics monthly activity and
/// watch streaks bucket in the injected local zone, not UTC, and skip
/// unparseable watched_at rows.
/// </summary>
public sealed class Audit20261225Slice4Tests : IDisposable
{
    // Fixed UTC+2 (Cairo in winter) so boundary tests are zone-database independent.
    private static readonly TimeZoneInfo PlusTwo = TimeZoneInfo.CreateCustomTimeZone(
        "TestPlusTwoSlice4", TimeSpan.FromHours(2), "Test UTC+2", "Test UTC+2");

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"tbdmovies_slice4_{Guid.NewGuid():N}");
    private readonly string _connectionString;
    private readonly PersonalLibraryRepository _personal;
    private readonly int _movieId;

    public Audit20261225Slice4Tests()
    {
        Directory.CreateDirectory(_dir);
        _connectionString = $"Data Source={Path.Combine(_dir, "library.db")}";
        new DatabaseMigrator(_connectionString).Migrate();

        using var connection = SqliteConnections.Open(_connectionString);
        var movie = new MovieRepository(connection).Create(new MovieCatalogData(
            provider: "tmdb", externalId: "1", title: "Boundary Movie", originalTitle: null, year: 2026,
            overview: null, genres: ["Drama"], runtimeMinutes: 100, rating: null,
            posterReference: null, metadataStatus: MetadataStatus.Ready),
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        _movieId = movie.Id;
        _personal = new PersonalLibraryRepository(_connectionString);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch { }
    }

    private void AddWatch(DateTimeOffset watchedAtUtc) =>
        _personal.AddWatchEvent(_movieId, watchedAtUtc, watchedAtUtc);

    [Fact]
    public void MonthlyActivity_LateUtcJanuaryWatch_CountsInLocalFebruary()
    {
        // 2026-01-31T23:30Z is 2026-02-01 01:30 in UTC+2: February locally,
        // January in UTC. "Now" is mid-February local so both months are in
        // the trailing six-month window.
        AddWatch(new DateTimeOffset(2026, 1, 31, 23, 30, 0, TimeSpan.Zero));
        var now = new DateTimeOffset(2026, 2, 15, 12, 0, 0, TimeSpan.Zero);

        var stats = _personal.GetLibraryStatistics(PlusTwo, now);

        var january = Assert.Single(stats.MonthlyActivity, m => m.Year == 2026 && m.Month == 1);
        var february = Assert.Single(stats.MonthlyActivity, m => m.Year == 2026 && m.Month == 2);
        Assert.Equal(0, january.Count);
        Assert.Equal(1, february.Count);
        Assert.Equal(february, stats.MonthlyActivity[^1]);
    }

    [Fact]
    public void MonthlyActivity_SameInstantInUtcZone_CountsInJanuary()
    {
        AddWatch(new DateTimeOffset(2026, 1, 31, 23, 30, 0, TimeSpan.Zero));
        var now = new DateTimeOffset(2026, 2, 15, 12, 0, 0, TimeSpan.Zero);

        var stats = _personal.GetLibraryStatistics(TimeZoneInfo.Utc, now);

        Assert.Equal(1, Assert.Single(stats.MonthlyActivity, m => m.Year == 2026 && m.Month == 1).Count);
        Assert.Equal(0, Assert.Single(stats.MonthlyActivity, m => m.Year == 2026 && m.Month == 2).Count);
    }

    [Fact]
    public void Streaks_SplitAtLocalMidnight_NotUtcMidnight()
    {
        // Both watches fall on 2026-06-01 in UTC, but straddle local
        // midnight in UTC+2 (23:30 on Jun 1, 00:30 on Jun 2), so locally
        // they are two consecutive days.
        AddWatch(new DateTimeOffset(2026, 6, 1, 21, 30, 0, TimeSpan.Zero));
        AddWatch(new DateTimeOffset(2026, 6, 1, 22, 30, 0, TimeSpan.Zero));
        // Local "today" is Jun 2 (2026-06-02T10:00Z = 12:00 local).
        var now = new DateTimeOffset(2026, 6, 2, 10, 0, 0, TimeSpan.Zero);

        var stats = _personal.GetLibraryStatistics(PlusTwo, now);

        Assert.Equal(2, stats.LongestWatchStreakDays);
        Assert.Equal(2, stats.CurrentWatchStreakDays);
    }

    [Fact]
    public void Streaks_TwoUtcDaysOnOneLocalDay_CountOnce()
    {
        // 2026-06-01T22:30Z and 2026-06-02T20:30Z are different UTC days but
        // the same local day (Jun 2, 00:30 and 22:30 in UTC+2).
        AddWatch(new DateTimeOffset(2026, 6, 1, 22, 30, 0, TimeSpan.Zero));
        AddWatch(new DateTimeOffset(2026, 6, 2, 20, 30, 0, TimeSpan.Zero));
        var now = new DateTimeOffset(2026, 6, 2, 21, 0, 0, TimeSpan.Zero);

        var stats = _personal.GetLibraryStatistics(PlusTwo, now);

        Assert.Equal(1, stats.LongestWatchStreakDays);
        Assert.Equal(1, stats.CurrentWatchStreakDays);
    }

    [Fact]
    public void CurrentStreak_AnchorsOnLocalToday_NotUtcToday()
    {
        // Watch at 2026-06-02T22:30Z = Jun 3 00:30 local. At
        // 2026-06-02T23:00Z the UTC date is still Jun 2 but local today is
        // Jun 3, so the streak is current locally.
        AddWatch(new DateTimeOffset(2026, 6, 2, 22, 30, 0, TimeSpan.Zero));
        var now = new DateTimeOffset(2026, 6, 2, 23, 0, 0, TimeSpan.Zero);

        var stats = _personal.GetLibraryStatistics(PlusTwo, now);

        Assert.Equal(1, stats.CurrentWatchStreakDays);
        // The current month is local June either way; the watch must land in it.
        Assert.Equal(1, stats.MonthlyActivity[^1].Count);
        Assert.Equal(6, stats.MonthlyActivity[^1].Month);
    }

    [Fact]
    public void GarbageWatchedAtRows_AreSkipped_NotBucketedByPrefix()
    {
        AddWatch(new DateTimeOffset(2026, 2, 10, 12, 0, 0, TimeSpan.Zero));
        using (var connection = SqliteConnections.Open(_connectionString))
        using (var command = connection.CreateCommand())
        {
            // Would have bucketed into 2026-02 by substr/date-prefix before.
            command.CommandText = """
                INSERT INTO watch_events(media_kind, movie_id, watched_at, created_at, title_snapshot)
                VALUES ('MOVIE', $movie, '2026-02-not-a-date', '2026-02-10T12:00:00.0000000+00:00', 'Boundary Movie'),
                       ('MOVIE', $movie, 'garbage', '2026-02-10T12:00:00.0000000+00:00', 'Boundary Movie');
                """;
            command.Parameters.AddWithValue("$movie", _movieId);
            command.ExecuteNonQuery();
        }

        var now = new DateTimeOffset(2026, 2, 15, 12, 0, 0, TimeSpan.Zero);
        var stats = _personal.GetLibraryStatistics(PlusTwo, now);

        Assert.Equal(1, Assert.Single(stats.MonthlyActivity, m => m.Year == 2026 && m.Month == 2).Count);
        Assert.Equal(1, stats.LongestWatchStreakDays);
    }
}
