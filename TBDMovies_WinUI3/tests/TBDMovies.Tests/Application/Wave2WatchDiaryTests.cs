using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Library.Personal;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class Wave2WatchDiaryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"tbdmovies_diary_{Guid.NewGuid():N}");
    private readonly string _cs;
    private readonly LibraryRevisionTracker _tracker = new();
    private readonly DateTimeOffset _now = new(2026, 6, 15, 18, 0, 0, TimeSpan.Zero);

    public Wave2WatchDiaryTests()
    {
        Directory.CreateDirectory(_dir);
        _cs = $"Data Source={Path.Combine(_dir, "library.db")}";
        new DatabaseMigrator(_cs).Migrate();
        Exec("PRAGMA foreign_keys = ON;");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch { }
    }

    private WatchDiaryService CreateService(DateTimeOffset? clockNow = null) =>
        new(new ViewingActivityRepository(_cs, _tracker), () => clockNow ?? _now);

    private PersonalLibraryRepository CreatePersonalRepo() => new(_cs, tracker: _tracker);

    [Fact]
    public void GetDiary_ReturnsMoviesAndEpisodesChronologicallyNewestFirst()
    {
        SeedMovie(1, "Blade Runner 2049", 2017);
        SeedMovie(2, "Arrival", 2016);
        SeedShowAndEpisode(10, 100, 1001, "Severance", 2022, 1, 1, "Good News About Hell");

        var personal = CreatePersonalRepo();
        var diary = CreateService();

        var t1 = new DateTimeOffset(2025, 11, 10, 20, 0, 0, TimeSpan.Zero);
        var t2 = new DateTimeOffset(2026, 1, 5, 21, 0, 0, TimeSpan.Zero);
        var t3 = new DateTimeOffset(2026, 3, 20, 19, 30, 0, TimeSpan.Zero);

        personal.AddWatchEvent(1, t1, t1);
        personal.AddEpisodeWatchEvent(1001, t2, t2);
        personal.AddWatchEvent(2, t3, t3);

        var entries = diary.GetDiary();

        Assert.Equal(3, entries.Count);
        Assert.Equal(WatchEventMediaKind.Movie, entries[0].Kind);
        Assert.Equal(2, entries[0].MediaId);
        Assert.Equal("Arrival", entries[0].Title);
        Assert.Equal(2016, entries[0].Year);
        Assert.Equal(t3, entries[0].WatchedAt);
        Assert.False(entries[0].IsRewatch);

        Assert.Equal(WatchEventMediaKind.Episode, entries[1].Kind);
        Assert.Equal(10, entries[1].MediaId);
        Assert.Equal(1001, entries[1].EpisodeId);
        Assert.Equal("Severance", entries[1].ShowTitle);
        Assert.Equal("Good News About Hell", entries[1].Title);
        Assert.Equal(1, entries[1].SeasonNumber);
        Assert.Equal(1, entries[1].EpisodeNumber);
        Assert.Equal(2022, entries[1].Year);
        Assert.Equal(t2, entries[1].WatchedAt);
        Assert.False(entries[1].IsRewatch);

        Assert.Equal(WatchEventMediaKind.Movie, entries[2].Kind);
        Assert.Equal(1, entries[2].MediaId);
        Assert.Equal("Blade Runner 2049", entries[2].Title);
        Assert.Equal(t1, entries[2].WatchedAt);
    }

    [Fact]
    public void GetDiary_FiltersByYearMonthAndKindWithDiscriminatingExclusions()
    {
        SeedMovie(1, "Dune", 2021);
        SeedMovie(2, "Dune: Part Two", 2024);
        SeedShowAndEpisode(10, 100, 1001, "Andor", 2022, 1, 1, "Kassa");
        SeedShowAndEpisode(10, 100, 1002, "Andor", 2022, 1, 2, "That Would Be Me");

        var personal = CreatePersonalRepo();
        var diary = CreateService();

        personal.AddWatchEvent(1, new DateTimeOffset(2024, 5, 10, 20, 0, 0, TimeSpan.Zero), _now);
        personal.AddWatchEvent(2, new DateTimeOffset(2026, 2, 14, 20, 0, 0, TimeSpan.Zero), _now);
        personal.AddEpisodeWatchEvent(1001, new DateTimeOffset(2026, 2, 15, 20, 0, 0, TimeSpan.Zero), _now);
        personal.AddEpisodeWatchEvent(1002, new DateTimeOffset(2026, 4, 1, 20, 0, 0, TimeSpan.Zero), _now);

        var year2026 = diary.GetDiary(year: 2026);
        Assert.Equal(3, year2026.Count);
        Assert.DoesNotContain(year2026, e => e.MediaId == 1);

        var feb2026 = diary.GetDiary(year: 2026, month: 2);
        Assert.Equal(2, feb2026.Count);
        Assert.DoesNotContain(feb2026, e => e.EpisodeId == 1002);
        Assert.DoesNotContain(feb2026, e => e.MediaId == 1);

        var moviesOnly = diary.GetDiary(kind: WatchEventMediaKind.Movie);
        Assert.Equal(2, moviesOnly.Count);
        Assert.All(moviesOnly, e => Assert.Equal(WatchEventMediaKind.Movie, e.Kind));

        var tvFeb2026 = diary.GetDiary(year: 2026, month: 2, kind: WatchEventMediaKind.Episode);
        Assert.Single(tvFeb2026);
        Assert.Equal(1001, tvFeb2026[0].EpisodeId);

        var years = diary.GetAvailableYears();
        Assert.Equal(new[] { 2026, 2024 }, years);
    }

    [Fact]
    public void LogRewatch_AppendsEventAndComputesChronologicalRewatchFlag()
    {
        SeedMovie(1, "Interstellar", 2014);
        SeedMovie(2, "Inception", 2010);

        var personal = CreatePersonalRepo();
        personal.AddToWatchlist(1, _now);

        var diary = CreateService();
        var revBefore = _tracker.PlaybackRevision;

        var first = diary.LogRewatch(1, new DateTimeOffset(2025, 6, 1, 20, 0, 0, TimeSpan.Zero));
        Assert.False(first.IsRewatch);
        Assert.True(personal.IsMovieWatched(1));
        // D7 (2026-12-24): a backdated log must not wipe current watchlist state; only a
        // recent, latest watch clears it (covered in Audit20261224Slice1Tests).
        Assert.NotNull(personal.GetState(1).WatchlistAddedAt);
        Assert.True(_tracker.PlaybackRevision > revBefore);

        var rewatch = diary.LogRewatch(1, new DateTimeOffset(2026, 3, 15, 21, 0, 0, TimeSpan.Zero));
        Assert.True(rewatch.IsRewatch);
        Assert.Equal(1, rewatch.MediaId);

        // Backdate an even earlier watch; it becomes the first watch and both later entries become rewatches.
        var backdated = diary.LogRewatch(1, new DateTimeOffset(2023, 1, 10, 18, 0, 0, TimeSpan.Zero));
        Assert.False(backdated.IsRewatch);

        var allForMovie1 = diary.GetDiary(kind: WatchEventMediaKind.Movie)
            .Where(e => e.MediaId == 1)
            .ToArray();
        Assert.Equal(3, allForMovie1.Length);
        Assert.True(allForMovie1[0].IsRewatch);  // 2026
        Assert.True(allForMovie1[1].IsRewatch);  // 2025
        Assert.False(allForMovie1[2].IsRewatch); // 2023

        // Filtering by 2026 still marks the 2026 entry as a rewatch (global ordinal).
        var only2026 = diary.GetDiary(year: 2026);
        Assert.Single(only2026);
        Assert.True(only2026[0].IsRewatch);
        Assert.False(personal.IsMovieWatched(2));
    }

    [Fact]
    public void UpdateWatchEventDate_UpdatesTimestampReordersDiaryAndRecalculatesRewatch()
    {
        SeedMovie(1, "The Matrix", 1999);
        var diary = CreateService();

        var e1 = diary.LogRewatch(1, new DateTimeOffset(2025, 1, 1, 20, 0, 0, TimeSpan.Zero));
        var e2 = diary.LogRewatch(1, new DateTimeOffset(2026, 1, 1, 20, 0, 0, TimeSpan.Zero));
        Assert.False(e1.IsRewatch);
        Assert.True(e2.IsRewatch);

        var revBefore = _tracker.PlaybackRevision;
        var movedEarlier = new DateTimeOffset(2024, 5, 5, 19, 0, 0, TimeSpan.Zero);
        var updated = diary.UpdateWatchEventDate(e2.EventId, movedEarlier);

        Assert.Equal(e2.EventId, updated.EventId);
        Assert.Equal(movedEarlier, updated.WatchedAt);
        Assert.False(updated.IsRewatch);
        Assert.True(_tracker.PlaybackRevision > revBefore);

        var entries = diary.GetDiary();
        Assert.Equal(2, entries.Count);
        Assert.Equal(e1.EventId, entries[0].EventId);
        Assert.True(entries[0].IsRewatch);
        Assert.Equal(e2.EventId, entries[1].EventId);
        Assert.False(entries[1].IsRewatch);
    }

    [Fact]
    public void DeleteWatchEvent_PreservesWatchedStateWhileEventsRemainAndClearsWhenLastRemoved()
    {
        SeedMovie(1, "Parasite", 2019);
        SeedShowAndEpisode(10, 100, 1001, "Shogun", 2024, 1, 1, "Anjin");

        var personal = CreatePersonalRepo();
        var diary = CreateService();

        var m1 = diary.LogRewatch(1, new DateTimeOffset(2025, 2, 1, 20, 0, 0, TimeSpan.Zero));
        var m2 = diary.LogRewatch(1, new DateTimeOffset(2026, 2, 1, 20, 0, 0, TimeSpan.Zero));
        var ep = personal.AddEpisodeWatchEvent(1001, new DateTimeOffset(2026, 3, 1, 20, 0, 0, TimeSpan.Zero), _now);

        // Delete one of two movie watches: movie stays watched.
        var firstDelete = diary.DeleteWatchEvent(m2.EventId);
        Assert.Equal(m2.EventId, firstDelete.EventId);
        Assert.Equal(WatchEventMediaKind.Movie, firstDelete.Kind);
        Assert.Equal(1, firstDelete.MediaId);
        Assert.Equal(1, firstDelete.RemainingEventCount);
        Assert.True(firstDelete.IsStillWatched);
        Assert.True(personal.IsMovieWatched(1));

        // Delete the final movie watch: watched state clears.
        var lastDelete = diary.DeleteWatchEvent(m1.EventId);
        Assert.Equal(0, lastDelete.RemainingEventCount);
        Assert.False(lastDelete.IsStillWatched);
        Assert.False(personal.IsMovieWatched(1));

        // Episode watch is untouched until explicitly deleted.
        Assert.Contains(1001, personal.GetWatchedEpisodeIds(10));
        var epDelete = diary.DeleteWatchEvent(ep.Id);
        Assert.Equal(WatchEventMediaKind.Episode, epDelete.Kind);
        Assert.Equal(10, epDelete.MediaId);
        Assert.Equal(1001, epDelete.EpisodeId);
        Assert.Equal(0, epDelete.RemainingEventCount);
        Assert.False(epDelete.IsStillWatched);
        Assert.DoesNotContain(1001, personal.GetWatchedEpisodeIds(10));
    }

    [Fact]
    public void ValidationAndCultureInvariantTimestamps_AreEnforced()
    {
        SeedMovie(1, "Spirited Away", 2001);
        var diary = CreateService();

        Assert.Throws<ArgumentOutOfRangeException>(() => diary.LogRewatch(0, _now));
        Assert.Throws<ArgumentOutOfRangeException>(() => diary.UpdateWatchEventDate(0, _now));
        Assert.Throws<ArgumentOutOfRangeException>(() => diary.DeleteWatchEvent(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => diary.GetDiary(month: 13));
        Assert.Throws<KeyNotFoundException>(() => diary.LogRewatch(9999, _now));
        Assert.Throws<KeyNotFoundException>(() => diary.UpdateWatchEventDate(9999, _now));
        Assert.Throws<KeyNotFoundException>(() => diary.DeleteWatchEvent(9999));

        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("ar-SA");
            var logged = diary.LogRewatch(1, new DateTimeOffset(2026, 4, 10, 15, 30, 0, TimeSpan.Zero));
            var rawStored = ScalarString($"SELECT watched_at FROM watch_events WHERE id = {logged.EventId};");
            Assert.StartsWith("2026-04-10T15:30:00", rawStored, StringComparison.Ordinal);

            var edited = diary.UpdateWatchEventDate(logged.EventId, new DateTimeOffset(2025, 12, 25, 10, 0, 0, TimeSpan.Zero));
            var rawEdited = ScalarString($"SELECT watched_at FROM watch_events WHERE id = {edited.EventId};");
            Assert.StartsWith("2025-12-25T10:00:00", rawEdited, StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    private void SeedMovie(int id, string title, int year)
    {
        Exec($"""
            INSERT INTO movies(id, provider, external_id, title, year, date_added, created_at, updated_at, genres, metadata_status)
            VALUES ({id}, 'tmdb', 'm{id}', '{title.Replace("'", "''")}', {year}, '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z', '[]', 'READY');
            """);
    }

    private void SeedShowAndEpisode(
        int showId,
        int seasonId,
        int episodeId,
        string showTitle,
        int year,
        int seasonNumber,
        int episodeNumber,
        string episodeTitle)
    {
        var escapedShow = showTitle.Replace("'", "''");
        Exec($"""
            INSERT OR IGNORE INTO tv_shows(id, provider, external_id, title, sort_title, year, date_added, created_at, updated_at, genres, metadata_status)
            VALUES ({showId}, 'tmdb', 's{showId}', '{escapedShow}', '{escapedShow.ToLowerInvariant()}', {year}, '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z', '[]', 'READY');
            INSERT OR IGNORE INTO tv_seasons(id, show_id, season_number, created_at, updated_at)
            VALUES ({seasonId}, {showId}, {seasonNumber}, '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
            INSERT INTO tv_episodes(id, season_id, episode_number, title, created_at, updated_at)
            VALUES ({episodeId}, {seasonId}, {episodeNumber}, '{episodeTitle.Replace("'", "''")}', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
            """);
    }

    private void Exec(string sql)
    {
        using var conn = new SqliteConnection(_cs);
        conn.Open();
        using var fk = conn.CreateCommand();
        fk.CommandText = "PRAGMA foreign_keys = ON;";
        fk.ExecuteNonQuery();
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
}
