using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Dto;
using TBDMovies.Application.Playback;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Library.Personal;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Xunit;

namespace TBDMovies.Tests.Application;

/// <summary>
/// 2026-12-24 daily audit, slice 1 (diary/stats/playback backend):
/// D1 orphan-aware delete remaining count, D2/A6 local-time bucketing,
/// A2 date-edit time-of-day, A3 idempotent atomic catch-up batch,
/// A5 live progress at/after 80%, D7 LogRewatch guards, A4 episode runtimes.
/// </summary>
public sealed class Audit20261224Slice1Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"tbdmovies_slice1_{Guid.NewGuid():N}");
    private readonly string _cs;
    private readonly LibraryRevisionTracker _tracker = new();
    private readonly DateTimeOffset _now = new(2026, 6, 15, 18, 0, 0, TimeSpan.Zero);

    // Fixed UTC+2 (Cairo in winter) so boundary tests are zone-database independent.
    private static readonly TimeZoneInfo PlusTwo = TimeZoneInfo.CreateCustomTimeZone(
        "TestPlusTwo", TimeSpan.FromHours(2), "Test UTC+2", "Test UTC+2");

    public Audit20261224Slice1Tests()
    {
        Directory.CreateDirectory(_dir);
        _cs = $"Data Source={Path.Combine(_dir, "library.db")}";
        new DatabaseMigrator(_cs).Migrate();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch { }
    }

    private WatchDiaryService CreateDiary(DateTimeOffset? clockNow = null) =>
        new(new ViewingActivityRepository(_cs, _tracker, PlusTwo), () => clockNow ?? _now);

    private PersonalLibraryRepository CreatePersonal() => new(_cs, tracker: _tracker);

    // ---- D1: remaining count includes title-resolved orphan events ----

    [Fact]
    public void DeleteWatchEvent_MovieRemainingCountIncludesOrphanTitleResolvedEvent()
    {
        SeedMovie(1, "Dune", 2021);
        var personal = CreatePersonal();
        var diary = CreateDiary();

        var linked = personal.AddWatchEvent(1, new DateTimeOffset(2026, 1, 10, 20, 0, 0, TimeSpan.Zero), _now);
        // Orphan from an earlier delete/re-add: no movie_id, resolved by title/year in the diary.
        var orphanId = InsertOrphanMovieEvent("Dune", 2021, "2025-05-01T20:00:00.0000000+00:00");
        Assert.Equal(2, diary.GetDiary().Count);

        var afterLinkedDelete = diary.DeleteWatchEvent(linked.Id);
        Assert.Equal(1, afterLinkedDelete.RemainingEventCount);
        Assert.True(afterLinkedDelete.IsStillWatched);
        Assert.Equal(1, afterLinkedDelete.MediaId);

        var afterOrphanDelete = diary.DeleteWatchEvent(orphanId);
        Assert.Equal(0, afterOrphanDelete.RemainingEventCount);
        Assert.False(afterOrphanDelete.IsStillWatched);
        // Resolved identity is reported so the caller can push the Trakt unwatch for movie 1.
        Assert.Equal(1, afterOrphanDelete.MediaId);
    }

    [Fact]
    public void DeleteWatchEvent_EpisodeRemainingCountIncludesOrphanTitleResolvedEvent()
    {
        SeedShowAndEpisode(10, 100, 1001, "Andor", 2022, 1, 1, "Kassa");
        var personal = CreatePersonal();
        var diary = CreateDiary();

        var linked = personal.AddEpisodeWatchEvent(1001, new DateTimeOffset(2026, 2, 1, 20, 0, 0, TimeSpan.Zero), _now);
        var orphanId = InsertOrphanEpisodeEvent("Andor", 1, 1, "2025-05-01T20:00:00.0000000+00:00");

        var afterLinkedDelete = diary.DeleteWatchEvent(linked.Id);
        Assert.Equal(1, afterLinkedDelete.RemainingEventCount);
        Assert.True(afterLinkedDelete.IsStillWatched);
        Assert.Equal(10, afterLinkedDelete.MediaId);
        Assert.Equal(1001, afterLinkedDelete.EpisodeId);

        var afterOrphanDelete = diary.DeleteWatchEvent(orphanId);
        Assert.Equal(0, afterOrphanDelete.RemainingEventCount);
        Assert.Equal(10, afterOrphanDelete.MediaId);
        Assert.Equal(1001, afterOrphanDelete.EpisodeId);
    }

    // ---- D2/A6: local-time bucketing ----

    [Fact]
    public void Diary_YearMonthFilterBucketsInLocalTime()
    {
        SeedMovie(1, "Boundary", 2026);
        var personal = CreatePersonal();
        var diary = CreateDiary();

        // 2026-12-31 22:30 UTC = 2027-01-01 00:30 at UTC+2.
        // Audit 2026-12-26 A-H1: createdAt must not precede a future watch.
        var watchedAt = new DateTimeOffset(2026, 12, 31, 22, 30, 0, TimeSpan.Zero);
        personal.AddWatchEvent(1, watchedAt, watchedAt);

        Assert.Single(diary.GetDiary(year: 2027));
        Assert.Empty(diary.GetDiary(year: 2026));
        Assert.Single(diary.GetDiary(year: 2027, month: 1));
        Assert.Empty(diary.GetDiary(year: 2026, month: 12));
        Assert.Single(diary.GetDiary(month: 1));
        Assert.Equal(new[] { 2027 }, diary.GetAvailableYears());
    }

    [Fact]
    public void Stats_YearAndMonthBucketInLocalTime()
    {
        var events = new[]
        {
            new WatchHistoryItem(
                Id: 1,
                MediaKind: WatchEventMediaKind.Movie,
                MovieId: 1,
                ShowId: null,
                EpisodeId: null,
                Title: "Boundary",
                Year: 2026,
                ShowTitle: null,
                SeasonNumber: null,
                EpisodeNumber: null,
                ArtworkReference: null,
                BackdropReference: null,
                PosterReference: null,
                WatchedAt: new DateTimeOffset(2026, 12, 31, 22, 30, 0, TimeSpan.Zero),
                IsAvailable: true),
        };
        var now = new DateTimeOffset(2027, 6, 15, 12, 0, 0, TimeSpan.Zero);

        var in2027 = StatsTimeScopeService.Compute(
            events, Array.Empty<MovieListItem>(), StatsTimeScope.Year(2027), now, timeZone: PlusTwo);
        Assert.Equal(1, in2027.TotalWatches);
        Assert.Equal(new[] { 2027 }, in2027.AvailableYears);
        Assert.Equal(1, in2027.MonthlyActivity.Single(m => m.Month == 1).Count);
        Assert.Equal(0, in2027.MonthlyActivity.Single(m => m.Month == 12).Count);

        var in2026 = StatsTimeScopeService.Compute(
            events, Array.Empty<MovieListItem>(), StatsTimeScope.Year(2026), now, timeZone: PlusTwo);
        Assert.Equal(0, in2026.TotalWatches);
    }

    [Fact]
    public void AddWatchEvent_NormalizesStoredTimestampToUtc()
    {
        SeedMovie(1, "Offsets", 2024);
        var personal = CreatePersonal();
        var watchedLocal = new DateTimeOffset(2026, 3, 10, 22, 30, 0, TimeSpan.FromHours(2));
        var ev = personal.AddWatchEvent(1, watchedLocal, watchedLocal);

        var raw = ScalarString($"SELECT watched_at FROM watch_events WHERE id = {ev.Id};");
        Assert.StartsWith("2026-03-10T20:30:00", raw, StringComparison.Ordinal);
        Assert.EndsWith("+00:00", raw, StringComparison.Ordinal);
    }

    // ---- A2: date edit preserves time-of-day, exposes previous ----

    [Fact]
    public void UpdateWatchEventDate_DateOnlyValuePreservesLocalTimeOfDayAndReturnsPrevious()
    {
        SeedMovie(1, "Matrix", 1999);
        var diary = CreateDiary();
        // 18:30 UTC = 20:30 local (UTC+2).
        var original = new DateTimeOffset(2025, 6, 1, 18, 30, 0, TimeSpan.Zero);
        var entry = diary.LogRewatch(1, original);

        // CalendarDatePicker-style value: local midnight on the new date.
        var pickerDate = new DateTimeOffset(2026, 3, 10, 0, 0, 0, TimeSpan.FromHours(2));
        var result = diary.UpdateWatchEventDateReturningPrevious(entry.EventId, pickerDate);

        Assert.Equal(original, result.PreviousWatchedAt);
        var newLocal = TimeZoneInfo.ConvertTime(result.NewWatchedAt, PlusTwo);
        Assert.Equal(new DateTime(2026, 3, 10, 20, 30, 0), newLocal.DateTime);
        Assert.Equal(result.NewWatchedAt, result.Entry.WatchedAt);

        // A value carrying an explicit time is used exactly as given.
        var explicitTime = new DateTimeOffset(2026, 4, 1, 9, 15, 0, TimeSpan.Zero);
        var second = diary.UpdateWatchEventDateReturningPrevious(entry.EventId, explicitTime);
        Assert.Equal(explicitTime, second.NewWatchedAt);
        Assert.Equal(result.NewWatchedAt, second.PreviousWatchedAt);
    }

    [Fact]
    public void UpdateWatchEventDate_AndLogRewatch_RejectFutureDates()
    {
        SeedMovie(1, "Future", 2026);
        var diary = CreateDiary();
        var entry = diary.LogRewatch(1, _now.AddDays(-1));

        Assert.Throws<ArgumentOutOfRangeException>(
            () => diary.UpdateWatchEventDate(entry.EventId, _now.AddDays(2)));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => diary.LogRewatch(1, _now.AddDays(2)));
    }

    // ---- A3: catch-up batch idempotent + atomic ----

    [Fact]
    public void AddEpisodeWatchEventsIfUnwatched_SkipsWatchedAndDuplicatesAtomically()
    {
        SeedShowAndEpisode(10, 100, 1001, "Show", 2022, 1, 1, "E1");
        SeedShowAndEpisode(10, 100, 1002, "Show", 2022, 1, 2, "E2");
        SeedShowAndEpisode(10, 100, 1003, "Show", 2022, 1, 3, "E3");
        SeedShowAndEpisode(10, 100, 1004, "Show", 2022, 1, 4, "E4");
        var personal = CreatePersonal();
        var service = new WatchHistoryService(personal, () => _now);

        personal.AddEpisodeWatchEvent(1001, _now.AddDays(-3), _now);

        var inserted = service.RecordEpisodeWatchesIfUnwatched(new[] { 1001, 1002, 1002, 1003 }, _now);
        Assert.Equal(new[] { 1002, 1003 }, inserted.OrderBy(id => id).ToArray());

        // Double-click / stale snapshot: nothing new is inserted.
        Assert.Empty(service.RecordEpisodeWatchesIfUnwatched(new[] { 1001, 1002, 1003 }, _now));
        Assert.Equal(3, ScalarInt("SELECT COUNT(*) FROM watch_events WHERE media_kind = 'EPISODE';"));

        // Unknown id: whole batch rolls back, the valid episode is not marked either.
        Assert.Throws<KeyNotFoundException>(
            () => service.RecordEpisodeWatchesIfUnwatched(new[] { 1004, 9999 }, _now));
        Assert.Equal(3, ScalarInt("SELECT COUNT(*) FROM watch_events WHERE media_kind = 'EPISODE';"));
        Assert.DoesNotContain(1004, personal.GetWatchedEpisodeIds(10));
    }

    // ---- A5: live progress at/after 80% ----

    [Theory]
    [InlineData(850.0, 1000.0, "Clear")] // 85%
    [InlineData(800.0, 1000.0, "Clear")] // exactly 80%
    [InlineData(799.0, 1000.0, "Save")]
    [InlineData(500.0, 1000.0, "Save")]
    [InlineData(500.0, null, "Save")]
    [InlineData(9.0, 1000.0, "Skip")]
    [InlineData(double.NaN, 1000.0, "Skip")]
    public void ResolveLiveProgressSave_AlignsWithWatchedThreshold(
        double position, double? duration, string expectedName)
    {
        var (action, savedPosition) = PlaybackTrackingService.ResolveLiveProgressSave(position, duration);
        Assert.Equal(expectedName, action.ToString());
        if (expectedName == "Save")
            Assert.Equal(position, savedPosition);
    }

    // ---- D7: LogRewatch guards ----

    [Fact]
    public void LogRewatch_BackdatedPreservesActiveViewingAndWatchlist_RecentClears_Idempotent()
    {
        SeedMovie(1, "Rewatch", 2020);
        var personal = CreatePersonal();
        var diary = CreateDiary();

        personal.AddToWatchlist(1, _now.AddDays(-2));
        Exec($"""
            INSERT INTO active_viewings(media_kind, movie_id, title_snapshot, path, started_at)
            VALUES ('MOVIE', 1, 'Rewatch', 'C:\Movies\rewatch.mkv', '{_now.AddHours(-1):O}');
            """);

        // Backdated historical log: current resume/watchlist state survives.
        diary.LogRewatch(1, new DateTimeOffset(2020, 5, 1, 20, 0, 0, TimeSpan.Zero));
        Assert.Equal(1, ScalarInt("SELECT COUNT(*) FROM active_viewings WHERE movie_id = 1;"));
        Assert.NotNull(personal.GetState(1).WatchlistAddedAt);

        // Recent, latest log: side effects apply.
        var recent = diary.LogRewatch(1, _now);
        Assert.Equal(0, ScalarInt("SELECT COUNT(*) FROM active_viewings WHERE movie_id = 1;"));
        Assert.Null(personal.GetState(1).WatchlistAddedAt);

        // Double-submit of the same instant returns the same event, no duplicate.
        var again = diary.LogRewatch(1, _now);
        Assert.Equal(recent.EventId, again.EventId);
        Assert.Equal(2, ScalarInt("SELECT COUNT(*) FROM watch_events WHERE movie_id = 1;"));
    }

    // ---- A4: episode runtime plumbing ----

    [Fact]
    public void GetEpisodeRuntimeMinutes_FeedsEstimatedWatchMinutes()
    {
        SeedShowAndEpisode(10, 100, 1001, "Show", 2022, 1, 1, "E1", runtimeMinutes: 47);
        SeedShowAndEpisode(10, 100, 1002, "Show", 2022, 1, 2, "E2");
        var service = new WatchHistoryService(CreatePersonal(), () => _now);

        var runtimes = service.GetEpisodeRuntimeMinutes();
        Assert.Equal(47, runtimes[1001]);
        Assert.False(runtimes.ContainsKey(1002));

        var events = new[]
        {
            new WatchHistoryItem(
                Id: 1, MediaKind: WatchEventMediaKind.Episode, MovieId: null, ShowId: 10,
                EpisodeId: 1001, Title: "E1", Year: null, ShowTitle: "Show", SeasonNumber: 1,
                EpisodeNumber: 1, ArtworkReference: null, BackdropReference: null,
                PosterReference: null, WatchedAt: _now, IsAvailable: true),
        };
        var summary = StatsTimeScopeService.Compute(
            events, Array.Empty<MovieListItem>(), StatsTimeScope.AllTime, _now, runtimes, PlusTwo);
        Assert.Equal(47, summary.EstimatedWatchMinutes);
    }

    // ---- seeding helpers ----

    private void SeedMovie(int id, string title, int year)
    {
        Exec($"""
            INSERT INTO movies(id, provider, external_id, title, year, date_added, created_at, updated_at, genres, metadata_status)
            VALUES ({id}, 'tmdb', 'm{id}', '{title.Replace("'", "''")}', {year}, '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z', '[]', 'READY');
            """);
    }

    private void SeedShowAndEpisode(
        int showId, int seasonId, int episodeId, string showTitle, int year,
        int seasonNumber, int episodeNumber, string episodeTitle, int? runtimeMinutes = null)
    {
        var escapedShow = showTitle.Replace("'", "''");
        var runtime = runtimeMinutes?.ToString(CultureInfo.InvariantCulture) ?? "NULL";
        Exec($"""
            INSERT OR IGNORE INTO tv_shows(id, provider, external_id, title, sort_title, year, date_added, created_at, updated_at, genres, metadata_status)
            VALUES ({showId}, 'tmdb', 's{showId}', '{escapedShow}', '{escapedShow.ToLowerInvariant()}', {year}, '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z', '[]', 'READY');
            INSERT OR IGNORE INTO tv_seasons(id, show_id, season_number, created_at, updated_at)
            VALUES ({seasonId}, {showId}, {seasonNumber}, '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
            INSERT INTO tv_episodes(id, season_id, episode_number, title, runtime_minutes, created_at, updated_at)
            VALUES ({episodeId}, {seasonId}, {episodeNumber}, '{episodeTitle.Replace("'", "''")}', {runtime}, '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
            """);
    }

    private long InsertOrphanMovieEvent(string title, int year, string watchedAtIso)
    {
        Exec($"""
            INSERT INTO watch_events(media_kind, movie_id, watched_at, created_at, title_snapshot, year_snapshot)
            VALUES ('MOVIE', NULL, '{watchedAtIso}', '{watchedAtIso}', '{title.Replace("'", "''")}', {year});
            """);
        return ScalarLong("SELECT MAX(id) FROM watch_events;");
    }

    private long InsertOrphanEpisodeEvent(string showTitle, int season, int episode, string watchedAtIso)
    {
        Exec($"""
            INSERT INTO watch_events(media_kind, episode_id, watched_at, created_at, title_snapshot,
                                     show_title_snapshot, season_number_snapshot, episode_number_snapshot)
            VALUES ('EPISODE', NULL, '{watchedAtIso}', '{watchedAtIso}', 'Ep',
                    '{showTitle.Replace("'", "''")}', {season}, {episode});
            """);
        return ScalarLong("SELECT MAX(id) FROM watch_events;");
    }

    private void Exec(string sql)
    {
        using var conn = TestDb.OpenForeignKeysOn(_cs);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private string ScalarString(string sql)
    {
        using var conn = new SqliteConnection(_cs);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private int ScalarInt(string sql) => Convert.ToInt32(ScalarString(sql), CultureInfo.InvariantCulture);

    private long ScalarLong(string sql) => Convert.ToInt64(ScalarString(sql), CultureInfo.InvariantCulture);
}
