using System.Globalization;
using TBDMovies.Application.Dto;
using TBDMovies.Application.Repositories;
using TBDMovies.Domain.Library.Personal;
using Microsoft.Data.Sqlite;

namespace TBDMovies.Infrastructure.Persistence.Repositories;

/// <summary>Active viewings are separate from the append-only completed-watch event stream.</summary>
public sealed class ViewingActivityRepository(
    string connectionString,
    ILibraryRevisionTracker? tracker = null,
    TimeZoneInfo? timeZone = null) : IViewingActivityRepository
{
    // Diary year/month filters bucket in local time, matching the UI's ToLocalTime() headers.
    // watched_at is stored as a UTC instant; converting per event (not a fixed offset) keeps
    // DST boundaries correct. Injectable so tests can pin a zone (e.g. Africa/Cairo).
    private readonly TimeZoneInfo _timeZone = timeZone ?? TimeZoneInfo.Local;

    public IReadOnlyList<ActiveViewingItem> ListActive(int limit)
    {
        // A-L5: a negative LIMIT means "unlimited" in SQLite.
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        using var connection = SqliteConnections.Open(connectionString);
        using var command = connection.CreateCommand();
        command.CommandText = ContinueWatchingQuery;
        command.Parameters.AddWithValue("$limit", limit);
        return ReadActive(command);
    }

    public ActiveViewingItem RecordSuccessfulPlay(string path, DateTimeOffset startedAt)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new ArgumentException("Path must be absolute.", nameof(path));

        using var gate = DatabaseWriteGate.Enter(connectionString);
        using var connection = SqliteConnections.Open(connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        int mediaId;
        int? movieId;
        using (var find = Command(connection, transaction,
            "SELECT id, movie_id FROM media_files WHERE path_key = $key AND status = 'PRESENT';"))
        {
            find.Parameters.AddWithValue("$key", MediaFileRepository.PathKey(path));
            using var reader = find.ExecuteReader();
            if (!reader.Read()) throw new KeyNotFoundException("The registered present media file was not found.");
            mediaId = reader.GetInt32(0);
            movieId = reader.IsDBNull(1) ? null : reader.GetInt32(1);
        }

        int? episodeId;
        using (var episode = Command(connection, transaction,
            "SELECT episode_id FROM episode_media_files WHERE media_file_id = $media;"))
        {
            episode.Parameters.AddWithValue("$media", mediaId);
            episodeId = episode.ExecuteScalar() is long value ? checked((int)value) : null;
        }
        if (movieId is null && episodeId is null)
            throw new InvalidOperationException("The file has no movie or episode association.");
        if (movieId is not null && episodeId is not null)
            throw new InvalidDataException("The file has conflicting movie and episode associations.");

        using (var upsert = Command(connection, transaction, movieId is not null ? MovieUpsert : EpisodeUpsert))
        {
            upsert.Parameters.AddWithValue("$id", (object?)movieId ?? episodeId!.Value);
            upsert.Parameters.AddWithValue("$media", mediaId);
            upsert.Parameters.AddWithValue("$path", path);
            upsert.Parameters.AddWithValue("$started", startedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            upsert.ExecuteNonQuery();
        }
        using var result = Command(connection, transaction,
            SingleActiveQuery + (movieId is not null ? " AND a.movie_id = $id;" : " AND a.episode_id = $id;"));
        result.Parameters.AddWithValue("$id", (object?)movieId ?? episodeId!.Value);
        var item = ReadActive(result).Single();
        transaction.Commit();
        tracker?.IncrementPlayback();
        return item;
    }

    public IReadOnlyList<WatchHistoryEntry> ListRecentCompleted(int limit, int offset = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        using var connection = SqliteConnections.Open(connectionString);
        using var command = connection.CreateCommand();
        command.CommandText = RecentQuery;
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$offset", offset);
        using var reader = command.ExecuteReader();
        var result = new List<WatchHistoryEntry>();
        while (reader.Read())
        {
            result.Add(new WatchHistoryEntry(
                reader.GetInt32(0), reader.GetString(1) == "MOVIE" ? WatchEventMediaKind.Movie : WatchEventMediaKind.Episode,
                Int(reader, 2), Int(reader, 3), Int(reader, 4), reader.GetString(5), Int(reader, 6),
                Text(reader, 7), Int(reader, 8), Int(reader, 9), Text(reader, 10), Text(reader, 11), Text(reader, 12),
                MovieRepository.ParseTimestamp(reader.GetString(13)),
                MovieRepository.ParseTimestamp(reader.GetString(14)), reader.GetInt32(15) != 0));
        }
        return result;
    }

    public IReadOnlyList<WatchDiaryEntry> ListWatchDiary(
        int? year = null,
        int? month = null,
        WatchEventMediaKind? kind = null,
        int limit = 500,
        int offset = 0)
    {
        if (month is < 1 or > 12)
            throw new ArgumentOutOfRangeException(nameof(month), "Month must be between 1 and 12.");
        if (year is < 1 or > 9999)
            throw new ArgumentOutOfRangeException(nameof(year), "Year must be between 1 and 9999.");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);

        using var connection = SqliteConnections.Open(connectionString);

        // Year/month are LOCAL calendar buckets (the UI headers use ToLocalTime), while
        // watched_at is a stored UTC instant. Translate the bucket to UTC instant range(s)
        // instead of strftime('%Y'/'%m', watched_at), which bucketed in UTC and disagreed
        // with the header at month/year boundaries. A month without a year needs one range
        // per year present in the data.
        var ranges = LocalBucketRanges(connection, year, month);
        var rangeCondition = "1 = 1";
        if (ranges is not null)
        {
            if (ranges.Count == 0)
                return Array.Empty<WatchDiaryEntry>();
            rangeCondition = "(" + string.Join(" OR ", ranges.Select((_, i) =>
                $"(julianday(n.watched_at) >= julianday($from{i}) AND julianday(n.watched_at) < julianday($to{i}))")) + ")";
        }

        using var command = connection.CreateCommand();
        command.CommandText = WatchDiaryBaseCte + string.Format(
            CultureInfo.InvariantCulture, WatchDiaryListSelect, rangeCondition);
        command.Parameters.AddWithValue("$kind", kind switch
        {
            WatchEventMediaKind.Movie => "MOVIE",
            WatchEventMediaKind.Episode => "EPISODE",
            _ => (object)DBNull.Value,
        });
        if (ranges is not null)
        {
            for (var i = 0; i < ranges.Count; i++)
            {
                command.Parameters.AddWithValue($"$from{i}", ranges[i].FromUtcIso);
                command.Parameters.AddWithValue($"$to{i}", ranges[i].ToUtcIso);
            }
        }
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$offset", offset);
        return ReadDiaryEntries(command);
    }

    /// <summary>
    /// UTC instant ranges covering the requested local year/month bucket, or null when no
    /// year/month filter was requested. Local midnight boundaries are converted with the
    /// zone's offset on that date, so DST transitions inside the bucket stay correct.
    /// </summary>
    private List<(string FromUtcIso, string ToUtcIso)>? LocalBucketRanges(
        SqliteConnection connection, int? year, int? month)
    {
        if (year is null && month is null)
            return null;

        var years = new List<int>();
        if (year.HasValue)
        {
            years.Add(year.Value);
        }
        else
        {
            // Month-only: one range per local year that has any event. Bounds come from the
            // stored instants converted to local years (min/max), padded by one year each side
            // so a boundary event cannot fall outside the generated ranges. julianday (not
            // lexical MIN/MAX over the raw text) so mixed-offset rows order by instant and a
            // malformed legacy watched_at yields NULL and is ignored instead of throwing.
            using var bounds = connection.CreateCommand();
            bounds.CommandText = "SELECT MIN(julianday(watched_at)), MAX(julianday(watched_at)) FROM watch_events;";
            using var reader = bounds.ExecuteReader();
            if (!reader.Read() || reader.IsDBNull(0) || reader.IsDBNull(1))
                return new List<(string, string)>();
            var minYear = TimeZoneInfo.ConvertTime(JulianDayToUtc(reader.GetDouble(0)), _timeZone).Year;
            var maxYear = TimeZoneInfo.ConvertTime(JulianDayToUtc(reader.GetDouble(1)), _timeZone).Year;
            for (var y = Math.Max(1, minYear - 1); y <= Math.Min(9998, maxYear + 1); y++)
                years.Add(y);
        }

        var ranges = new List<(string, string)>(years.Count);
        foreach (var y in years)
        {
            var startLocal = month.HasValue
                ? new DateTime(y, month.Value, 1, 0, 0, 0, DateTimeKind.Unspecified)
                : new DateTime(y, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);
            var endLocal = startLocal.Year >= 9999
                ? DateTime.MaxValue
                : month.HasValue ? startLocal.AddMonths(1) : startLocal.AddYears(1);
            ranges.Add((LocalToUtcIso(startLocal), LocalToUtcIso(endLocal)));
        }
        return ranges;
    }

    // Julian day -> UTC instant (OA date epoch is JD 2415018.5). Only the year
    // is consumed, and the caller pads by a year each side.
    private static DateTimeOffset JulianDayToUtc(double julianDay) =>
        new(DateTime.SpecifyKind(DateTime.FromOADate(julianDay - 2415018.5), DateTimeKind.Utc));

    private static bool TryParseTimestamp(string? value, out DateTimeOffset parsed) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out parsed);

    private string LocalToUtcIso(DateTime localUnspecified) =>
        new DateTimeOffset(localUnspecified, _timeZone.GetUtcOffset(localUnspecified))
            .ToUniversalTime()
            .ToString("O", CultureInfo.InvariantCulture);

    public IReadOnlyList<int> ListWatchDiaryYears()
    {
        using var connection = SqliteConnections.Open(connectionString);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT watched_at FROM watch_events
             WHERE watched_at IS NOT NULL AND TRIM(watched_at) <> '';
            """;
        // Local years, matching ListWatchDiary's bucketing and the UI headers. Converted in
        // C# (per-event zone offset) rather than strftime, which bucketed in UTC.
        var years = new SortedSet<int>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            // One malformed legacy row must not kill the whole years list.
            if (!TryParseTimestamp(reader.GetString(0), out var instant)) continue;
            var local = TimeZoneInfo.ConvertTime(instant, _timeZone);
            if (local.Year > 0) years.Add(local.Year);
        }
        return years.Reverse().ToArray();
    }

    public WatchDiaryEntry LogRewatch(int movieId, DateTimeOffset watchedAt, DateTimeOffset createdAt)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(movieId);
        // A future-dated log is never a real watch; it would pollute Last-30-days/available
        // years and sort ahead of genuine history. Small skew allowance for clock rounding.
        if (watchedAt > createdAt.AddMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(watchedAt), "Watch date cannot be in the future.");

        using var gate = DatabaseWriteGate.Enter(connectionString);
        using var connection = SqliteConnections.Open(connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);

        using (var exists = Command(connection, transaction, "SELECT 1 FROM movies WHERE id = $movie;"))
        {
            exists.Parameters.AddWithValue("$movie", movieId);
            if (exists.ExecuteScalar() is null)
                throw new KeyNotFoundException($"Movie {movieId} was not found.");
        }

        var watchedIso = watchedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        var createdIso = createdAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

        // Idempotency: a double-submit of the same (movie, instant) returns the existing
        // event instead of appending a duplicate rewatch.
        long? existingId;
        using (var duplicate = Command(connection, transaction, """
            SELECT id FROM watch_events
             WHERE media_kind = 'MOVIE' AND movie_id = $movie
               AND julianday(watched_at) = julianday($watched)
             ORDER BY id LIMIT 1;
            """))
        {
            duplicate.Parameters.AddWithValue("$movie", movieId);
            duplicate.Parameters.AddWithValue("$watched", watchedIso);
            existingId = duplicate.ExecuteScalar() is long value ? value : null;
        }
        if (existingId.HasValue)
        {
            using var readExisting = Command(connection, transaction, WatchDiaryBaseCte + WatchDiarySingleSelect);
            readExisting.Parameters.AddWithValue("$id", existingId.Value);
            var existingEntry = ReadDiaryEntries(readExisting).Single();
            transaction.Commit();
            return existingEntry;
        }

        // Side effects (clearing Continue Watching / watchlist) only make sense when this
        // log is the current, latest watch. A backdated historical entry must not wipe a
        // resume point or watchlist entry the user created afterwards.
        bool isLatest;
        using (var later = Command(connection, transaction, """
            SELECT 1 FROM watch_events
             WHERE media_kind = 'MOVIE' AND movie_id = $movie
               AND julianday(watched_at) > julianday($watched)
             LIMIT 1;
            """))
        {
            later.Parameters.AddWithValue("$movie", movieId);
            later.Parameters.AddWithValue("$watched", watchedIso);
            isLatest = later.ExecuteScalar() is null;
        }
        var applySideEffects = isLatest && watchedAt >= createdAt.AddDays(-1);

        long eventId;
        using (var insert = Command(connection, transaction, """
            INSERT INTO watch_events(
                media_kind, movie_id, watched_at, created_at, title_snapshot, year_snapshot,
                artwork_reference, poster_reference)
            SELECT 'MOVIE', id, $watched, $created, title, year,
                   COALESCE(backdrop_path, poster_path), poster_path
              FROM movies WHERE id = $movie;
            SELECT last_insert_rowid();
            """))
        {
            insert.Parameters.AddWithValue("$movie", movieId);
            insert.Parameters.AddWithValue("$watched", watchedIso);
            insert.Parameters.AddWithValue("$created", createdIso);
            eventId = (long)(insert.ExecuteScalar() ?? throw new InvalidOperationException("Watch insert returned no ID."));
        }

        var watchlistRemoved = 0;
        if (applySideEffects)
        {
            // Per-row guard as well: only clear state that predates this watch (a resume or
            // watchlist entry created after watchedAt belongs to a newer viewing intention).
            using (var active = Command(connection, transaction, """
                DELETE FROM active_viewings
                 WHERE movie_id = $movie AND julianday(started_at) <= julianday($watched);
                """))
            {
                active.Parameters.AddWithValue("$movie", movieId);
                active.Parameters.AddWithValue("$watched", watchedIso);
                active.ExecuteNonQuery();
            }

            using var clearWatchlist = Command(connection, transaction, """
                DELETE FROM movie_personal_state
                 WHERE movie_id = $movie AND preference = 'NO_OPINION' AND watchlist_added_at IS NOT NULL
                   AND julianday(watchlist_added_at) <= julianday($watched);
                UPDATE movie_personal_state
                   SET watchlist_added_at = NULL, updated_at = $created
                 WHERE movie_id = $movie AND watchlist_added_at IS NOT NULL
                   AND julianday(watchlist_added_at) <= julianday($watched);
                """);
            clearWatchlist.Parameters.AddWithValue("$movie", movieId);
            clearWatchlist.Parameters.AddWithValue("$created", createdIso);
            clearWatchlist.Parameters.AddWithValue("$watched", watchedIso);
            watchlistRemoved = clearWatchlist.ExecuteNonQuery();
        }

        WatchDiaryEntry entry;
        using (var read = Command(connection, transaction, WatchDiaryBaseCte + WatchDiarySingleSelect))
        {
            read.Parameters.AddWithValue("$id", eventId);
            entry = ReadDiaryEntries(read).Single();
        }

        transaction.Commit();
        if (watchlistRemoved > 0)
        {
            tracker?.IncrementPersonal();
        }
        tracker?.IncrementPlayback();
        return entry;
    }

    public WatchDiaryEntry UpdateWatchEventDate(long eventId, DateTimeOffset newDate) =>
        UpdateWatchEventDateReturningPrevious(eventId, newDate).Entry;

    public WatchEventDateEditResult UpdateWatchEventDateReturningPrevious(long eventId, DateTimeOffset newDate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(eventId);

        using var gate = DatabaseWriteGate.Enter(connectionString);
        using var connection = SqliteConnections.Open(connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);

        DateTimeOffset previousWatchedAt;
        using (var find = Command(connection, transaction, "SELECT watched_at FROM watch_events WHERE id = $id;"))
        {
            find.Parameters.AddWithValue("$id", eventId);
            var raw = find.ExecuteScalar() as string
                ?? throw new KeyNotFoundException($"Watch event {eventId} was not found.");
            previousWatchedAt = MovieRepository.ParseTimestamp(raw);
        }

        // Date pickers hand back local midnight; collapsing the edit to midnight loses the
        // original time-of-day and shifts the UTC instant into the previous evening. A
        // date-only value keeps the original local time-of-day on the new local date. A
        // value that already carries a time is used exactly as given.
        var effective = newDate;
        if (newDate.TimeOfDay == TimeSpan.Zero)
        {
            var originalLocal = TimeZoneInfo.ConvertTime(previousWatchedAt, _timeZone);
            var combinedLocal = newDate.Date.Add(originalLocal.TimeOfDay);
            effective = new DateTimeOffset(combinedLocal, _timeZone.GetUtcOffset(combinedLocal));
        }

        // The service validates the picker value (today 00:00 passes), but the
        // grafted original time-of-day can push the effective instant into the
        // future — which would then be stored and pushed to Trakt. Reject the
        // effective value (same 5-minute skew allowance as LogRewatch).
        if (effective > DateTimeOffset.UtcNow.AddMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(newDate), "Watch date cannot be in the future.");

        using (var update = Command(connection, transaction, "UPDATE watch_events SET watched_at = $watched WHERE id = $id;"))
        {
            update.Parameters.AddWithValue("$watched", effective.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            update.Parameters.AddWithValue("$id", eventId);
            if (update.ExecuteNonQuery() == 0)
                throw new KeyNotFoundException($"Watch event {eventId} was not found.");
        }

        WatchDiaryEntry entry;
        using (var read = Command(connection, transaction, WatchDiaryBaseCte + WatchDiarySingleSelect))
        {
            read.Parameters.AddWithValue("$id", eventId);
            entry = ReadDiaryEntries(read).Single();
        }

        transaction.Commit();
        tracker?.IncrementPlayback();
        return new WatchEventDateEditResult(entry, previousWatchedAt, effective.ToUniversalTime());
    }

    public WatchEventDeleteResult DeleteWatchEvent(long eventId)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(eventId);

        using var gate = DatabaseWriteGate.Enter(connectionString);
        using var connection = SqliteConnections.Open(connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);

        WatchEventMediaKind kind;
        int? movieId;
        int? episodeId;
        int? showId;
        DateTimeOffset watchedAt;

        // Resolve identity exactly like the diary does (WatchDiaryBaseCte): an event orphaned
        // by an earlier delete/re-add has movie_id/episode_id NULL but still displays as a
        // watch of the title-matched movie/episode. The remaining count MUST use that same
        // resolution — counting only linked ids reported 0 while orphan events remained, and
        // the caller then pushed a timestamp-less Trakt history/remove that wipes ALL remote
        // plays for a title the user still sees as watched locally.
        using (var find = Command(connection, transaction, WatchDiaryBaseCte + """
            SELECT n.media_kind, n.resolved_movie_id, n.resolved_episode_id, se.show_id, n.watched_at
              FROM numbered n
              LEFT JOIN tv_episodes e ON e.id = n.resolved_episode_id
              LEFT JOIN tv_seasons se ON se.id = e.season_id
             WHERE n.id = $id;
            """))
        {
            find.Parameters.AddWithValue("$id", eventId);
            using var reader = find.ExecuteReader();
            if (!reader.Read())
                throw new KeyNotFoundException($"Watch event {eventId} was not found.");
            kind = reader.GetString(0) == "MOVIE" ? WatchEventMediaKind.Movie : WatchEventMediaKind.Episode;
            movieId = Int(reader, 1);
            episodeId = Int(reader, 2);
            showId = Int(reader, 3);
            watchedAt = MovieRepository.ParseTimestamp(reader.GetString(4));
        }

        using (var delete = Command(connection, transaction, "DELETE FROM watch_events WHERE id = $id;"))
        {
            delete.Parameters.AddWithValue("$id", eventId);
            delete.ExecuteNonQuery();
        }

        int remainingCount = 0;
        if (kind == WatchEventMediaKind.Movie && movieId.HasValue)
        {
            using var count = Command(connection, transaction, WatchDiaryBaseCte + """
                SELECT COUNT(*) FROM numbered
                 WHERE media_kind = 'MOVIE' AND resolved_movie_id = $movieId;
                """);
            count.Parameters.AddWithValue("$movieId", movieId.Value);
            remainingCount = Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
        else if (kind == WatchEventMediaKind.Episode && episodeId.HasValue)
        {
            using var count = Command(connection, transaction, WatchDiaryBaseCte + """
                SELECT COUNT(*) FROM numbered
                 WHERE media_kind = 'EPISODE' AND resolved_episode_id = $episodeId;
                """);
            count.Parameters.AddWithValue("$episodeId", episodeId.Value);
            remainingCount = Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        transaction.Commit();
        tracker?.IncrementPlayback();
        return new WatchEventDeleteResult(
            eventId,
            kind,
            kind == WatchEventMediaKind.Movie ? movieId : showId,
            episodeId,
            watchedAt,
            remainingCount);
    }

    private static IReadOnlyList<WatchDiaryEntry> ReadDiaryEntries(SqliteCommand command)
    {
        var result = new List<WatchDiaryEntry>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(new WatchDiaryEntry(
                reader.GetInt64(0),
                reader.GetString(1) == "MOVIE" ? WatchEventMediaKind.Movie : WatchEventMediaKind.Episode,
                Int(reader, 2),
                Int(reader, 3),
                reader.GetString(4),
                Int(reader, 5),
                Text(reader, 6),
                Int(reader, 7),
                Int(reader, 8),
                MovieRepository.ParseTimestamp(reader.GetString(9)),
                MovieRepository.ParseTimestamp(reader.GetString(10)),
                reader.GetInt32(11) != 0));
        }
        return result;
    }

    private static IReadOnlyList<ActiveViewingItem> ReadActive(SqliteCommand command)
    {
        var result = new List<ActiveViewingItem>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(new ActiveViewingItem(Int(reader, 0), Int(reader, 1), Int(reader, 2), reader.GetString(3),
                Int(reader, 4), Int(reader, 5), Int(reader, 6), Text(reader, 7), Text(reader, 8),
                MovieRepository.ParseTimestamp(reader.GetString(9)), Text(reader, 10), Text(reader, 11), Text(reader, 12)));
        }
        return result;
    }

    private static int? Int(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);
    private static string? Text(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    private const string ContinueWatchingQuery = """
        WITH active_shows AS (
            SELECT se.show_id, MAX(w.watched_at) AS last_watched_at
            FROM watch_events w
            JOIN tv_episodes e ON e.id = w.episode_id
            JOIN tv_seasons se ON se.id = e.season_id
            WHERE w.media_kind = 'EPISODE' AND w.episode_id IS NOT NULL
            GROUP BY se.show_id
        ),
        next_up_candidates AS (
            SELECT
                NULL AS movie_id,
                ashow.show_id,
                e.id AS episode_id,
                COALESCE(NULLIF(s.custom_display_title, ''), s.title, '') AS title,
                s.year AS year,
                se.season_number,
                e.episode_number,
                COALESCE(e.title, CAST(e.episode_number AS TEXT)) AS episode_title,
                mf.current_path AS path,
                ashow.last_watched_at AS started_at,
                COALESCE(e.still_path, s.backdrop_path) AS artwork_reference,
                s.backdrop_path AS backdrop_reference,
                s.poster_path AS poster_reference,
                ROW_NUMBER() OVER (
                    PARTITION BY ashow.show_id
                    ORDER BY CASE WHEN se.season_number = 0 THEN 1 ELSE 0 END, se.season_number ASC, e.episode_number ASC, mf.id ASC
                ) AS ep_rank
            FROM active_shows ashow
            JOIN tv_shows s ON s.id = ashow.show_id
            JOIN tv_seasons se ON se.show_id = s.id
            JOIN tv_episodes e ON e.season_id = se.id
            JOIN episode_media_files ef ON ef.episode_id = e.id
            JOIN media_files mf ON mf.id = ef.media_file_id AND mf.status = 'PRESENT'
            WHERE NOT EXISTS (
                  SELECT 1 FROM watch_events w2
                   WHERE w2.media_kind = 'EPISODE' AND w2.episode_id = e.id
              )
        ),
        next_up_episodes AS (
            SELECT movie_id, show_id, episode_id, title, year, season_number, episode_number, episode_title,
                   path, started_at, artwork_reference, backdrop_reference, poster_reference
            FROM next_up_candidates
            WHERE ep_rank = 1
        ),
        legacy_active AS (
            SELECT a.movie_id, se.show_id, a.episode_id,
                   COALESCE(NULLIF(m.custom_display_title, ''), m.title, NULLIF(s.custom_display_title, ''), s.title, a.title_snapshot, '') AS title,
                   COALESCE(m.year, s.year, a.year_snapshot) AS year,
                   COALESCE(se.season_number, a.season_number_snapshot) AS season_number,
                   COALESCE(e.episode_number, a.episode_number_snapshot) AS episode_number,
                   COALESCE(e.title, a.episode_title_snapshot) AS episode_title,
                   COALESCE(CASE WHEN played.status = 'PRESENT' THEN played.current_path END,
                   (SELECT mf.current_path FROM media_files mf
                     WHERE (a.media_kind = 'MOVIE' AND mf.movie_id = a.movie_id)
                        OR (a.media_kind = 'EPISODE' AND EXISTS (
                            SELECT 1 FROM episode_media_files ef WHERE ef.episode_id = a.episode_id AND ef.media_file_id = mf.id))
                     ORDER BY CASE WHEN mf.status = 'PRESENT' THEN 0 ELSE 1 END,
                              mf.id LIMIT 1)) AS path,
                   a.started_at,
                   a.artwork_reference,
                   a.backdrop_reference,
                   a.poster_reference
              FROM active_viewings a
              LEFT JOIN movies m ON m.id = a.movie_id
              LEFT JOIN tv_episodes e ON e.id = a.episode_id
              LEFT JOIN tv_seasons se ON se.id = e.season_id
              LEFT JOIN tv_shows s ON s.id = se.show_id
              LEFT JOIN media_files played ON played.id = a.media_file_id
                AND (played.status = 'PRESENT' AND (played.movie_id = a.movie_id OR EXISTS (
                    SELECT 1 FROM episode_media_files ef WHERE ef.episode_id = a.episode_id AND ef.media_file_id = played.id)))
             WHERE (se.show_id IS NULL OR NOT EXISTS (SELECT 1 FROM next_up_episodes nue WHERE nue.show_id = se.show_id))
               AND NOT EXISTS (
                   SELECT 1 FROM watch_events w
                    WHERE ((a.media_kind = 'MOVIE' AND a.movie_id IS NOT NULL AND w.movie_id = a.movie_id)
                        OR (a.media_kind = 'EPISODE' AND a.episode_id IS NOT NULL AND w.episode_id = a.episode_id))
                      AND julianday(w.watched_at) > julianday(a.started_at)
               )
        ),
        all_candidates AS (
            SELECT * FROM next_up_episodes
            UNION ALL
            SELECT * FROM legacy_active
        ),
        deduped AS (
            SELECT *,
                   ROW_NUMBER() OVER (
                       PARTITION BY CASE
                           WHEN movie_id IS NOT NULL THEN 'M:' || movie_id
                           WHEN show_id IS NOT NULL THEN 'S:' || show_id
                           WHEN episode_id IS NOT NULL THEN 'E:' || episode_id
                           ELSE path END
                       ORDER BY julianday(started_at) DESC
                   ) AS item_rank
            FROM all_candidates
        )
        SELECT movie_id, show_id, episode_id, title, year, season_number, episode_number, episode_title,
               path, started_at, artwork_reference, backdrop_reference, poster_reference
        FROM deduped
        WHERE item_rank = 1 AND path IS NOT NULL
        ORDER BY julianday(started_at) DESC
        LIMIT $limit;
        """;

    // Resolve current catalog locations, so a supported rename/move cannot leave Home playing a stale path.
    private const string SingleActiveQuery = """
        SELECT a.movie_id, se.show_id, a.episode_id, COALESCE(NULLIF(m.custom_display_title, ''), m.title, NULLIF(s.custom_display_title, ''), s.title, a.title_snapshot, ''),
               COALESCE(m.year, s.year, a.year_snapshot), COALESCE(se.season_number, a.season_number_snapshot),
               COALESCE(e.episode_number, a.episode_number_snapshot), COALESCE(e.title, a.episode_title_snapshot),
               COALESCE(CASE WHEN played.status = 'PRESENT' THEN played.current_path END,
               (SELECT mf.current_path FROM media_files mf
                 WHERE (a.media_kind = 'MOVIE' AND mf.movie_id = a.movie_id)
                    OR (a.media_kind = 'EPISODE' AND EXISTS (
                        SELECT 1 FROM episode_media_files ef WHERE ef.episode_id = a.episode_id AND ef.media_file_id = mf.id))
                 ORDER BY CASE WHEN mf.status = 'PRESENT' THEN 0 ELSE 1 END,
                          mf.id LIMIT 1)),
               a.started_at, a.artwork_reference, a.backdrop_reference, a.poster_reference
          FROM active_viewings a
          LEFT JOIN movies m ON m.id = a.movie_id
          LEFT JOIN tv_episodes e ON e.id = a.episode_id
          LEFT JOIN tv_seasons se ON se.id = e.season_id
          LEFT JOIN tv_shows s ON s.id = se.show_id
          LEFT JOIN media_files played ON played.id = a.media_file_id
            AND (played.movie_id = a.movie_id OR EXISTS (
                SELECT 1 FROM episode_media_files ef WHERE ef.episode_id = a.episode_id AND ef.media_file_id = played.id))
         WHERE 1 = 1
        """;

    private const string MovieUpsert = """
        INSERT INTO active_viewings(media_kind, movie_id, media_file_id, title_snapshot, year_snapshot,
                                    path, started_at, artwork_reference, poster_reference)
        SELECT 'MOVIE', id, $media, title, year, $path, $started, COALESCE(backdrop_path, poster_path), poster_path
          FROM movies WHERE id = $id
        ON CONFLICT(movie_id) WHERE movie_id IS NOT NULL DO UPDATE SET
            media_file_id = excluded.media_file_id, path = excluded.path, started_at = excluded.started_at,
            title_snapshot = excluded.title_snapshot, year_snapshot = excluded.year_snapshot,
            artwork_reference = excluded.artwork_reference, poster_reference = excluded.poster_reference;
        """;

    private const string EpisodeUpsert = """
        INSERT INTO active_viewings(media_kind, episode_id, media_file_id, title_snapshot, year_snapshot,
                                    season_number_snapshot, episode_number_snapshot, episode_title_snapshot,
                                    path, started_at, artwork_reference, backdrop_reference, poster_reference)
        SELECT 'EPISODE', e.id, $media, s.title, s.year, se.season_number, e.episode_number,
               COALESCE(e.title, CAST(e.episode_number AS TEXT)), $path, $started, e.still_path, s.backdrop_path, s.poster_path
          FROM tv_episodes e JOIN tv_seasons se ON se.id = e.season_id JOIN tv_shows s ON s.id = se.show_id WHERE e.id = $id
        ON CONFLICT(episode_id) WHERE episode_id IS NOT NULL DO UPDATE SET
            media_file_id = excluded.media_file_id, path = excluded.path, started_at = excluded.started_at,
            title_snapshot = excluded.title_snapshot, year_snapshot = excluded.year_snapshot,
            season_number_snapshot = excluded.season_number_snapshot, episode_number_snapshot = excluded.episode_number_snapshot,
            episode_title_snapshot = excluded.episode_title_snapshot, artwork_reference = excluded.artwork_reference,
            backdrop_reference = excluded.backdrop_reference, poster_reference = excluded.poster_reference;
        """;

    private const string RecentQuery = """
        WITH resolved AS (
            SELECT w.*,
                   COALESCE(w.movie_id,
                       CASE WHEN w.media_kind = 'MOVIE' AND TRIM(COALESCE(w.title_snapshot, '')) <> '' THEN (
                           SELECT m2.id FROM movies m2
                            WHERE m2.is_cloud_only = 0
                              AND LOWER(TRIM(m2.title)) = LOWER(TRIM(w.title_snapshot))
                              AND (w.year_snapshot IS NULL OR m2.year IS NULL OR m2.year = w.year_snapshot)
                            ORDER BY m2.id DESC LIMIT 1
                       ) ELSE NULL END) AS resolved_movie_id,
                   COALESCE(w.episode_id,
                       CASE WHEN w.media_kind = 'EPISODE'
                             AND TRIM(COALESCE(w.show_title_snapshot, '')) <> ''
                             AND w.season_number_snapshot IS NOT NULL
                             AND w.episode_number_snapshot IS NOT NULL THEN (
                           SELECT e2.id FROM tv_episodes e2
                             JOIN tv_seasons se2 ON se2.id = e2.season_id
                             JOIN tv_shows s2 ON s2.id = se2.show_id
                            WHERE s2.is_cloud_only = 0
                              AND LOWER(TRIM(s2.title)) = LOWER(TRIM(w.show_title_snapshot))
                              AND se2.season_number = w.season_number_snapshot
                              AND e2.episode_number = w.episode_number_snapshot
                            ORDER BY e2.id DESC LIMIT 1
                       ) ELSE NULL END) AS resolved_episode_id
              FROM watch_events w
        ),
        ranked AS (
            SELECT w.*, ROW_NUMBER() OVER (
                PARTITION BY CASE
                    WHEN w.media_kind = 'MOVIE' AND TRIM(COALESCE(NULLIF(m.title, ''), w.title_snapshot, '')) <> ''
                        THEN 'M:' || LOWER(TRIM(COALESCE(NULLIF(m.title, ''), w.title_snapshot, '')))
                             || ':' || COALESCE(CAST(COALESCE(m.year, w.year_snapshot) AS TEXT), '')
                    WHEN w.media_kind = 'MOVIE' AND w.resolved_movie_id IS NOT NULL
                        THEN 'MID:' || w.resolved_movie_id
                    WHEN w.media_kind = 'EPISODE' AND TRIM(COALESCE(NULLIF(s.title, ''), w.show_title_snapshot, '')) <> ''
                        THEN 'S:' || LOWER(TRIM(COALESCE(NULLIF(s.title, ''), w.show_title_snapshot, '')))
                    WHEN w.media_kind = 'EPISODE' AND se.show_id IS NOT NULL
                        THEN 'SID:' || se.show_id
                    WHEN w.media_kind = 'EPISODE' AND w.resolved_episode_id IS NOT NULL
                        THEN 'EID:' || w.resolved_episode_id
                    ELSE 'X:' || w.id END
                ORDER BY julianday(w.watched_at) DESC, w.id DESC) AS viewing_rank
              FROM resolved w
              LEFT JOIN movies m ON m.id = w.resolved_movie_id
              LEFT JOIN tv_episodes e ON e.id = w.resolved_episode_id
              LEFT JOIN tv_seasons se ON se.id = e.season_id
              LEFT JOIN tv_shows s ON s.id = se.show_id)
        SELECT w.id, w.media_kind, w.resolved_movie_id, w.resolved_episode_id, se.show_id,
               COALESCE(NULLIF(m.custom_display_title, ''), m.title, w.title_snapshot), COALESCE(m.year, w.year_snapshot),
               COALESCE(NULLIF(s.custom_display_title, ''), s.title, w.show_title_snapshot), COALESCE(se.season_number, w.season_number_snapshot),
               COALESCE(e.episode_number, w.episode_number_snapshot),
               COALESCE(w.artwork_reference, e.still_path, m.backdrop_path),
               COALESCE(w.backdrop_reference, s.backdrop_path), COALESCE(w.poster_reference, m.poster_path, s.poster_path),
               w.watched_at, w.created_at,
               CASE WHEN w.media_kind = 'MOVIE' THEN
                   EXISTS(SELECT 1 FROM media_files f WHERE f.movie_id = w.resolved_movie_id AND f.status = 'PRESENT')
               ELSE EXISTS(SELECT 1 FROM episode_media_files ef JOIN media_files f ON f.id = ef.media_file_id
                            WHERE ef.episode_id = w.resolved_episode_id AND f.status = 'PRESENT') END
          FROM ranked w
          LEFT JOIN movies m ON m.id = w.resolved_movie_id
          LEFT JOIN tv_episodes e ON e.id = w.resolved_episode_id
          LEFT JOIN tv_seasons se ON se.id = e.season_id
          LEFT JOIN tv_shows s ON s.id = se.show_id
         WHERE w.viewing_rank = 1
         ORDER BY julianday(w.watched_at) DESC, w.id DESC LIMIT $limit OFFSET $offset;
        """;

    private const string WatchDiaryBaseCte = """
        WITH resolved AS (
            SELECT w.id,
                   w.media_kind,
                   COALESCE(w.movie_id,
                       CASE WHEN w.media_kind = 'MOVIE' AND TRIM(COALESCE(w.title_snapshot, '')) <> '' THEN (
                           SELECT m2.id FROM movies m2
                            WHERE m2.is_cloud_only = 0
                              AND LOWER(TRIM(m2.title)) = LOWER(TRIM(w.title_snapshot))
                              AND (w.year_snapshot IS NULL OR m2.year IS NULL OR m2.year = w.year_snapshot)
                            ORDER BY m2.id DESC LIMIT 1
                       ) ELSE NULL END) AS resolved_movie_id,
                   COALESCE(w.episode_id,
                       CASE WHEN w.media_kind = 'EPISODE'
                             AND TRIM(COALESCE(w.show_title_snapshot, '')) <> ''
                             AND w.season_number_snapshot IS NOT NULL
                             AND w.episode_number_snapshot IS NOT NULL THEN (
                           SELECT e2.id FROM tv_episodes e2
                             JOIN tv_seasons se2 ON se2.id = e2.season_id
                             JOIN tv_shows s2 ON s2.id = se2.show_id
                            WHERE s2.is_cloud_only = 0
                              AND LOWER(TRIM(s2.title)) = LOWER(TRIM(w.show_title_snapshot))
                              AND se2.season_number = w.season_number_snapshot
                              AND e2.episode_number = w.episode_number_snapshot
                            ORDER BY e2.id DESC LIMIT 1
                       ) ELSE NULL END) AS resolved_episode_id,
                   w.watched_at,
                   w.created_at,
                   w.title_snapshot,
                   w.year_snapshot,
                   w.show_title_snapshot,
                   w.season_number_snapshot,
                   w.episode_number_snapshot
              FROM watch_events w
        ),
        numbered AS (
            SELECT r.*,
                   ROW_NUMBER() OVER (
                       PARTITION BY CASE
                           WHEN r.media_kind = 'MOVIE' AND r.resolved_movie_id IS NOT NULL THEN 'M:' || r.resolved_movie_id
                           WHEN r.media_kind = 'EPISODE' AND r.resolved_episode_id IS NOT NULL THEN 'E:' || r.resolved_episode_id
                           ELSE 'X:' || r.id END
                       ORDER BY julianday(r.watched_at) ASC, r.id ASC
                   ) AS watch_ordinal
              FROM resolved r
        )
        """;

    private const string WatchDiaryListSelect = """
        SELECT n.id,
               n.media_kind,
               CASE WHEN n.media_kind = 'MOVIE' THEN n.resolved_movie_id ELSE se.show_id END AS media_id,
               n.resolved_episode_id,
               CASE WHEN n.media_kind = 'MOVIE'
                    THEN COALESCE(NULLIF(m.custom_display_title, ''), m.title, n.title_snapshot, '')
                    ELSE COALESCE(e.title, n.title_snapshot, '') END AS title,
               CASE WHEN n.media_kind = 'MOVIE'
                    THEN COALESCE(m.year, n.year_snapshot)
                    ELSE COALESCE(s.year, n.year_snapshot) END AS year,
               COALESCE(NULLIF(s.custom_display_title, ''), s.title, n.show_title_snapshot) AS show_title,
               COALESCE(se.season_number, n.season_number_snapshot) AS season_number,
               COALESCE(e.episode_number, n.episode_number_snapshot) AS episode_number,
               n.watched_at,
               n.created_at,
               CASE WHEN n.watch_ordinal > 1 THEN 1 ELSE 0 END AS is_rewatch
          FROM numbered n
          LEFT JOIN movies m ON m.id = n.resolved_movie_id
          LEFT JOIN tv_episodes e ON e.id = n.resolved_episode_id
          LEFT JOIN tv_seasons se ON se.id = e.season_id
          LEFT JOIN tv_shows s ON s.id = se.show_id
         WHERE ($kind IS NULL OR n.media_kind = $kind)
           AND {0}
         ORDER BY julianday(n.watched_at) DESC, n.id DESC
         LIMIT $limit OFFSET $offset;
        """;

    private const string WatchDiarySingleSelect = """
        SELECT n.id,
               n.media_kind,
               CASE WHEN n.media_kind = 'MOVIE' THEN n.resolved_movie_id ELSE se.show_id END AS media_id,
               n.resolved_episode_id,
               CASE WHEN n.media_kind = 'MOVIE'
                    THEN COALESCE(NULLIF(m.custom_display_title, ''), m.title, n.title_snapshot, '')
                    ELSE COALESCE(e.title, n.title_snapshot, '') END AS title,
               CASE WHEN n.media_kind = 'MOVIE'
                    THEN COALESCE(m.year, n.year_snapshot)
                    ELSE COALESCE(s.year, n.year_snapshot) END AS year,
               COALESCE(NULLIF(s.custom_display_title, ''), s.title, n.show_title_snapshot) AS show_title,
               COALESCE(se.season_number, n.season_number_snapshot) AS season_number,
               COALESCE(e.episode_number, n.episode_number_snapshot) AS episode_number,
               n.watched_at,
               n.created_at,
               CASE WHEN n.watch_ordinal > 1 THEN 1 ELSE 0 END AS is_rewatch
          FROM numbered n
          LEFT JOIN movies m ON m.id = n.resolved_movie_id
          LEFT JOIN tv_episodes e ON e.id = n.resolved_episode_id
          LEFT JOIN tv_seasons se ON se.id = e.season_id
          LEFT JOIN tv_shows s ON s.id = se.show_id
         WHERE n.id = $id;
        """;
}
