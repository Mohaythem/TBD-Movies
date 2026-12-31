using System.Globalization;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Trakt;
using TBDMovies.Domain.Library.Personal;
using Microsoft.Data.Sqlite;

namespace TBDMovies.Infrastructure.Persistence.Repositories;

public sealed class PersonalLibraryRepository : IPersonalLibraryRepository, IWatchHistoryRepository
{
    private readonly string _connectionString;
    private readonly ILibraryRevisionTracker? _tracker;

    public PersonalLibraryRepository(string connectionString, ILibraryRevisionTracker? tracker = null)
    {
        _connectionString = connectionString;
        _tracker = tracker;
    }

    public PersonalMovieState GetState(int movieId)
    {
        ValidateId(movieId, nameof(movieId));
        using var connection = SqliteConnections.Open(_connectionString);
        RequireMovie(connection, movieId, null);
        return ReadState(connection, movieId, null);
    }

    public PersonalMovieState SetPreference(int movieId, PersonalPreference preference, DateTimeOffset now)
    {
        ValidateId(movieId, nameof(movieId));
        if (!Enum.IsDefined(preference)) throw new ArgumentOutOfRangeException(nameof(preference));
        if (preference == PersonalPreference.NoOpinion) return ClearPreference(movieId, now);
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        RequireMovie(connection, movieId, transaction);
        using var command = Command(connection, transaction, """
            INSERT INTO movie_personal_state(movie_id, preference, watchlist_added_at, created_at, updated_at)
            VALUES ($movie, $preference, NULL, $now, $now)
            ON CONFLICT(movie_id) DO UPDATE SET preference = excluded.preference, updated_at = excluded.updated_at;
            """);
        command.Parameters.AddWithValue("$movie", movieId);
        command.Parameters.AddWithValue("$preference", preference == PersonalPreference.Liked ? "LIKED" : "BLACKLISTED");
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        command.ExecuteNonQuery();
        var state = ReadState(connection, movieId, transaction);
        transaction.Commit();
        _tracker?.IncrementPersonal();
        return state;
    }

    public PersonalMovieState ClearPreference(int movieId, DateTimeOffset now)
    {
        ValidateId(movieId, nameof(movieId));
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        RequireMovie(connection, movieId, transaction);
        using var command = Command(connection, transaction, """
            DELETE FROM movie_personal_state
             WHERE movie_id = $movie AND watchlist_added_at IS NULL;
            UPDATE movie_personal_state
               SET preference = 'NO_OPINION', updated_at = $now
             WHERE movie_id = $movie;
            """);
        command.Parameters.AddWithValue("$movie", movieId);
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        command.ExecuteNonQuery();
        var state = ReadState(connection, movieId, transaction);
        transaction.Commit();
        _tracker?.IncrementPersonal();
        return state;
    }

    public PersonalMovieState AddToWatchlist(int movieId, DateTimeOffset now)
    {
        ValidateId(movieId, nameof(movieId));
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        RequireMovie(connection, movieId, transaction);
        using var command = Command(connection, transaction, """
            INSERT INTO movie_personal_state(movie_id, preference, watchlist_added_at, created_at, updated_at)
            VALUES ($movie, 'NO_OPINION', $now, $now, $now)
            ON CONFLICT(movie_id) DO UPDATE SET
                watchlist_added_at = COALESCE(movie_personal_state.watchlist_added_at, excluded.watchlist_added_at),
                updated_at = CASE WHEN movie_personal_state.watchlist_added_at IS NULL
                                  THEN excluded.updated_at ELSE movie_personal_state.updated_at END;
            """);
        command.Parameters.AddWithValue("$movie", movieId);
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        command.ExecuteNonQuery();
        var state = ReadState(connection, movieId, transaction);
        transaction.Commit();
        _tracker?.IncrementPersonal();
        return state;
    }

    public PersonalMovieState RemoveFromWatchlist(int movieId, DateTimeOffset now)
    {
        ValidateId(movieId, nameof(movieId));
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        RequireMovie(connection, movieId, transaction);
        using var command = Command(connection, transaction, """
            DELETE FROM movie_personal_state
             WHERE movie_id = $movie AND preference = 'NO_OPINION';
            UPDATE movie_personal_state
               SET watchlist_added_at = NULL, updated_at = $now
             WHERE movie_id = $movie;
            """);
        command.Parameters.AddWithValue("$movie", movieId);
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        command.ExecuteNonQuery();
        var state = ReadState(connection, movieId, transaction);
        transaction.Commit();
        _tracker?.IncrementPersonal();
        return state;
    }

    public WatchEvent AddWatchEvent(int movieId, DateTimeOffset watchedAt, DateTimeOffset createdAt)
    {
        ValidateId(movieId, nameof(movieId));
        // Mirror ViewingActivityRepository.LogRewatch's guards (A-H1): a future-dated
        // watch is never real, and a historical (e.g. Trakt-imported) watch must not
        // wipe a resume point / watchlist entry the user created afterwards.
        if (watchedAt > createdAt.AddMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(watchedAt), "Watch date cannot be in the future.");
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        RequireMovie(connection, movieId, transaction);
        var watchedIso = UtcIso(watchedAt);
        var createdIso = UtcIso(createdAt);

        // Idempotency: a double-submit of the same (movie, instant) returns the
        // existing event instead of appending a duplicate watch.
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
            var existing = ReadEvents(connection, movieId, transaction)
                .Single(item => item.Id == existingId.Value);
            transaction.Commit();
            return existing;
        }

        // Side effects (clearing Continue Watching / watchlist) only make sense when
        // this watch is the current, latest one. A backdated historical entry must
        // not wipe state created afterwards.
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

        using var command = Command(connection, transaction, """
            INSERT INTO watch_events(
                media_kind, movie_id, watched_at, created_at, title_snapshot, year_snapshot,
                artwork_reference, poster_reference)
            SELECT 'MOVIE', id, $watched, $created, title, year,
                   COALESCE(backdrop_path, poster_path), poster_path
              FROM movies WHERE id = $movie;
            SELECT last_insert_rowid();
            """);
        command.Parameters.AddWithValue("$movie", movieId);
        command.Parameters.AddWithValue("$watched", watchedIso);
        command.Parameters.AddWithValue("$created", createdIso);
        var id = checked((int)(long)(command.ExecuteScalar() ?? throw new InvalidOperationException("Watch insert returned no ID.")));
        var watchlistRemoved = 0;
        if (applySideEffects)
        {
            // Per-row guard as well: only clear state that predates this watch.
            using (var active = Command(connection, transaction, """
                DELETE FROM active_viewings
                 WHERE movie_id = $movie AND julianday(started_at) <= julianday($watched);
                """))
            {
                active.Parameters.AddWithValue("$movie", movieId);
                active.Parameters.AddWithValue("$watched", watchedIso);
                active.ExecuteNonQuery();
            }
            // Audit 2026-12-29: a current watch also clears the resume point;
            // otherwise reopening resumes mid-movie and progress badges stay.
            using (var progress = Command(connection, transaction, """
                DELETE FROM playback_progress
                 WHERE media_file_id IN (SELECT id FROM media_files WHERE movie_id = $movie)
                   AND julianday(last_watched_at) <= julianday($watched);
                """))
            {
                progress.Parameters.AddWithValue("$movie", movieId);
                progress.Parameters.AddWithValue("$watched", watchedIso);
                progress.ExecuteNonQuery();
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
        var events = ReadEvents(connection, movieId, transaction);
        transaction.Commit();
        if (watchlistRemoved > 0)
        {
            _tracker?.IncrementPersonal();
        }
        _tracker?.IncrementPlayback();
        return events.Single(item => item.Id == id);
    }

    public WatchEvent DeleteWatchEvent(int eventId)
    {
        ValidateId(eventId, nameof(eventId));
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        using var find = Command(connection, transaction, "SELECT movie_id FROM watch_events WHERE id = $id;");
        find.Parameters.AddWithValue("$id", eventId);
        var movieValue = find.ExecuteScalar();
        // No row => the event does not exist. A row whose movie_id is NULL is an episode or orphaned
        // event; DeleteWatchEvent is the movie-scoped contract (it returns a movie WatchEvent), so such
        // an event is "not a movie watch event" rather than a Convert.ToInt32(DBNull) crash.
        if (movieValue is null or DBNull)
            throw new KeyNotFoundException($"Movie watch event {eventId} was not found.");
        var movieId = Convert.ToInt32(movieValue);
        var removed = ReadEvents(connection, movieId, transaction).Single(item => item.Id == eventId);
        using var delete = Command(connection, transaction, "DELETE FROM watch_events WHERE id = $id;");
        delete.Parameters.AddWithValue("$id", eventId);
        delete.ExecuteNonQuery();
        transaction.Commit();
        _tracker?.IncrementPlayback();
        return removed;
    }

    public IReadOnlyList<WatchEvent> GetWatchEvents(int movieId)
    {
        ValidateId(movieId, nameof(movieId));
        using var connection = SqliteConnections.Open(_connectionString);
        RequireMovie(connection, movieId, null);
        return ReadEvents(connection, movieId, null);
    }

    public IReadOnlyList<PersonalMovieSummary> ListMovies(PersonalLibrarySection section, int limit = 100, int offset = 0)
    {
        if (!Enum.IsDefined(section)) throw new ArgumentOutOfRangeException(nameof(section));
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit));
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        var condition = section switch
        {
            PersonalLibrarySection.Watchlist => "ps.watchlist_added_at IS NOT NULL",
            PersonalLibrarySection.ReadyToWatch => "ps.watchlist_added_at IS NOT NULL AND EXISTS (SELECT 1 FROM media_files r WHERE r.movie_id = m.id AND r.status = 'PRESENT') AND NOT EXISTS (SELECT 1 FROM watch_events w WHERE w.movie_id = m.id)",
            PersonalLibrarySection.Liked => "ps.preference = 'LIKED'",
            PersonalLibrarySection.Blacklisted => "ps.preference = 'BLACKLISTED'",
            _ => throw new ArgumentOutOfRangeException(nameof(section))
        };
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT m.id, m.provider, m.external_id, m.title, m.original_title, m.year, m.overview,
                   m.runtime_minutes, m.rating, m.poster_path, m.date_added, m.created_at, m.updated_at,
                   m.genres, m.metadata_status, m.backdrop_path, m.tagline, m.review_match, m.last_opened_at,
                   m.custom_display_title, m.collection_id, m.collection_name,
                   COUNT(DISTINCT mf.id),
                   COUNT(DISTINCT CASE WHEN mf.status = 'MISSING' THEN mf.id END),
                   ps.preference,
                   CASE WHEN ps.watchlist_added_at IS NULL THEN 0 ELSE 1 END,
                   COUNT(DISTINCT we.id),
                   (SELECT recent.watched_at FROM watch_events recent
                     WHERE recent.movie_id = m.id
                     ORDER BY julianday(recent.watched_at) DESC, recent.id DESC LIMIT 1)
              FROM movies m
              JOIN movie_personal_state ps ON ps.movie_id = m.id
              LEFT JOIN media_files mf ON mf.movie_id = m.id
              LEFT JOIN watch_events we ON we.movie_id = m.id
             WHERE {condition}
             GROUP BY m.id, ps.preference, ps.watchlist_added_at
             ORDER BY m.date_added DESC, m.id DESC
             LIMIT $limit OFFSET $offset;
            """;
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$offset", offset);
        var result = new List<PersonalMovieSummary>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(new PersonalMovieSummary(
                MovieRepository.Map(reader),
                 reader.GetInt32(22),
                 reader.GetInt32(23),
                 ParsePreference(reader.GetString(24)),
                 reader.GetInt32(25) != 0,
                 reader.GetInt32(26),
                 reader.IsDBNull(27) ? null : MovieRepository.ParseTimestamp(reader.GetString(27))));
        }
        return result;
    }

    public IReadOnlyList<CustomListRecord> ListCustomLists()
    {
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = Command(connection, null, """
            SELECT cl.id, cl.display_name, COUNT(m.id), cl.trakt_list_id, cl.trakt_slug, cl.sync_status, cl.last_synced_at
              FROM custom_lists cl
              LEFT JOIN custom_list_members m ON m.list_id = cl.id
             WHERE cl.is_deleted = 0
             GROUP BY cl.id, cl.display_name, cl.created_at, cl.trakt_list_id, cl.trakt_slug, cl.sync_status, cl.last_synced_at
             ORDER BY cl.created_at, cl.id;
            """);
        var result = new List<CustomListRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            result.Add(new CustomListRecord(
                reader.GetInt32(0),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.IsDBNull(3) ? null : reader.GetInt64(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? "SYNCED" : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6)));
        return result;
    }

    public IReadOnlyList<CustomListRecord> ListDeletedCustomLists()
    {
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = Command(connection, null, """
            SELECT cl.id, cl.display_name, COUNT(m.id), cl.trakt_list_id, cl.trakt_slug, cl.sync_status, cl.last_synced_at
              FROM custom_lists cl
              LEFT JOIN custom_list_members m ON m.list_id = cl.id
             WHERE cl.is_deleted = 1
             GROUP BY cl.id, cl.display_name, cl.created_at, cl.trakt_list_id, cl.trakt_slug, cl.sync_status, cl.last_synced_at
             ORDER BY cl.created_at, cl.id;
            """);
        var result = new List<CustomListRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(new CustomListRecord(
                reader.GetInt32(0),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.IsDBNull(3) ? null : reader.GetInt64(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? "SYNCED" : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6)));
        }
        return result;
    }

    public int CreateCustomList(string name, DateTimeOffset now)
    {
        var trimmed = ValidateListName(name);
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        RequireUniqueName(connection, transaction, trimmed, null);
        using var command = Command(connection, transaction, """
            INSERT INTO custom_lists (display_name, created_at, sync_status) VALUES ($name, $now, 'PENDING');
            SELECT last_insert_rowid();
            """);
        command.Parameters.AddWithValue("$name", trimmed);
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        var id = checked((int)(long)(command.ExecuteScalar() ?? throw new InvalidOperationException("List insert returned no ID.")));

        // Automatically enqueue CREATE_LIST action for full two-way auto-sync
        using var actionCmd = Command(connection, transaction, """
            INSERT INTO custom_list_pending_actions (list_id, media_kind, tmdb_id, action_type, created_at)
            VALUES ($list, NULL, NULL, 'CREATE_LIST', $now);
            """);
        actionCmd.Parameters.AddWithValue("$list", id);
        actionCmd.Parameters.AddWithValue("$now", now.ToString("O"));
        actionCmd.ExecuteNonQuery();

        transaction.Commit();
        _tracker?.IncrementPersonal();
        return id;
    }

    public void RenameCustomList(int listId, string name, DateTimeOffset now)
    {
        ValidateId(listId, nameof(listId));
        var trimmed = ValidateListName(name);
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        RequireCustomList(connection, listId, transaction);
        RequireUniqueName(connection, transaction, trimmed, listId);
        using var command = Command(connection, transaction,
            "UPDATE custom_lists SET display_name = $name WHERE id = $id;");
        command.Parameters.AddWithValue("$name", trimmed);
        command.Parameters.AddWithValue("$id", listId);
        command.ExecuteNonQuery();
        transaction.Commit();
        _tracker?.IncrementPersonal();
    }

    public void DeleteCustomList(int listId)
    {
        ValidateId(listId, nameof(listId));
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        // Audit 2026-12-29 (M4): check-then-act in one immediate transaction
        // like every sibling write; separate autocommit statements let a
        // concurrent link turn a synced list into a cascading hard delete.
        using var transaction = connection.BeginTransaction(deferred: false);
        using var checkCmd = Command(connection, transaction, "SELECT trakt_list_id FROM custom_lists WHERE id = $id;");
        checkCmd.Parameters.AddWithValue("$id", listId);
        var traktIdObj = checkCmd.ExecuteScalar();
        if (traktIdObj != null && traktIdObj != DBNull.Value)
        {
            using var tombstoneCmd = Command(connection, transaction,
                "UPDATE custom_lists SET is_deleted = 1, sync_status = 'PENDING_DELETE' WHERE id = $id;");
            tombstoneCmd.Parameters.AddWithValue("$id", listId);
            tombstoneCmd.ExecuteNonQuery();
        }
        else
        {
            // Membership rows cascade with the list (custom_list_members.list_id ... ON DELETE CASCADE).
            using var command = Command(connection, transaction, "DELETE FROM custom_lists WHERE id = $id;");
            command.Parameters.AddWithValue("$id", listId);
            command.ExecuteNonQuery();
        }
        transaction.Commit();
        _tracker?.IncrementPersonal();
    }

    public void DeleteCustomListCascade(int listId)
    {
        ValidateId(listId, nameof(listId));
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = Command(connection, null, "DELETE FROM custom_lists WHERE id = $id;");
        command.Parameters.AddWithValue("$id", listId);
        command.ExecuteNonQuery();
        _tracker?.IncrementPersonal();
    }

    /// <summary>
    /// SQL fragments that distinguish the movie and show sides of the custom-list member
    /// table. Every fragment is a compile-time constant (whitelisted-fragment pattern);
    /// member and list ids always flow through parameters.
    /// </summary>
    private sealed class CustomListScope
    {
        public static readonly CustomListScope Movie = new("'MOVIE'", "movie_id", "movies", "m", isMovie: true);
        public static readonly CustomListScope Show = new("'SHOW'", "show_id", "tv_shows", "s", isMovie: false);

        private CustomListScope(string kindSql, string memberColumn, string catalogTable, string catalogAlias, bool isMovie)
        {
            KindSql = kindSql;
            MemberColumn = memberColumn;
            CatalogTable = catalogTable;
            CatalogAlias = catalogAlias;
            IsMovie = isMovie;
        }

        public string KindSql { get; }
        public string MemberColumn { get; }
        public string CatalogTable { get; }
        public string CatalogAlias { get; }
        public bool IsMovie { get; }

        public CustomListMediaKind Kind => IsMovie ? CustomListMediaKind.Movie : CustomListMediaKind.Show;
    }

    public void AddMovieToCustomList(int listId, int movieId, DateTimeOffset now)
    {
        ValidateId(listId, nameof(listId));
        ValidateId(movieId, nameof(movieId));
        AddToCustomListCore(listId, movieId, now, CustomListScope.Movie);
    }

    public void AddShowToCustomList(int listId, int showId, DateTimeOffset now)
    {
        ValidateId(listId, nameof(listId));
        ValidateId(showId, nameof(showId));
        AddToCustomListCore(listId, showId, now, CustomListScope.Show);
    }

    public void RemoveShowFromCustomList(int listId, int showId)
    {
        ValidateId(listId, nameof(listId));
        ValidateId(showId, nameof(showId));
        RemoveFromCustomListCore(listId, showId, CustomListScope.Show);
    }

    /// <summary>Shared movie/show add: cloud-row repair, membership insert, pending-sync record.</summary>
    private void AddToCustomListCore(int listId, int memberId, DateTimeOffset now, CustomListScope scope)
    {
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);

        if (scope.IsMovie) RequireMovie(connection, memberId, transaction);
        else RequireShow(connection, memberId, transaction);
        RequireCustomList(connection, listId, transaction);

        using (var existsCmd = Command(connection, transaction,
            $"SELECT id FROM custom_list_members WHERE list_id = $list AND {scope.MemberColumn} = $member;"))
        {
            existsCmd.Parameters.AddWithValue("$list", listId);
            existsCmd.Parameters.AddWithValue("$member", memberId);
            var existingRowId = existsCmd.ExecuteScalar();
            if (existingRowId != null && existingRowId != DBNull.Value)
            {
                using var resolveTmdb = Command(connection, transaction,
                    $"SELECT CASE WHEN lower(provider) = 'tmdb' AND external_id NOT GLOB '*[^0-9]*' AND CAST(external_id AS INTEGER) > 0 THEN CAST(external_id AS INTEGER) ELSE NULL END FROM {scope.CatalogTable} WHERE id = $member;");
                resolveTmdb.Parameters.AddWithValue("$member", memberId);
                var tmdbObj = resolveTmdb.ExecuteScalar();
                if (tmdbObj != null && tmdbObj != DBNull.Value)
                {
                    var tmdbVal = Convert.ToInt32(tmdbObj);
                    // Audit 2026-12-29 (H3): merge EVERY other row carrying
                    // this tmdb_id, not only cloud rows — a duplicate local
                    // edition carrying it made fixLocal violate
                    // ux_custom_list_members_tmdb and poison every sync.
                    using var purgeCloud = Command(connection, transaction,
                        $"DELETE FROM custom_list_members WHERE list_id = $list AND media_kind = {scope.KindSql} AND tmdb_id = $tmdb AND id <> $keepId;");
                    purgeCloud.Parameters.AddWithValue("$list", listId);
                    purgeCloud.Parameters.AddWithValue("$tmdb", tmdbVal);
                    purgeCloud.Parameters.AddWithValue("$keepId", existingRowId);
                    purgeCloud.ExecuteNonQuery();

                    // No IS NULL guard: a kept row carrying a stale tmdb_id
                    // must adopt the resolved one (the purge above removed
                    // every other row with it, so no unique clash).
                    using var fixLocal = Command(connection, transaction,
                        $"UPDATE custom_list_members SET tmdb_id = $tmdb WHERE list_id = $list AND {scope.MemberColumn} = $member;");
                    fixLocal.Parameters.AddWithValue("$list", listId);
                    fixLocal.Parameters.AddWithValue("$member", memberId);
                    fixLocal.Parameters.AddWithValue("$tmdb", tmdbVal);
                    fixLocal.ExecuteNonQuery();
                }

                // Audit 2026-12-29 (H4): an explicit re-add of an existing
                // member must queue the pending ADD too — otherwise reconcile
                // prunes the member the user just re-added. The helper dedupes
                // when the latest queued action is already ADD.
                RecordPendingAddIfSynced(connection, transaction, listId, scope.Kind, memberId, scope.IsMovie, now);
                transaction.Commit();
                _tracker?.IncrementPersonal();
                return;
            }
        }

        using var command = Command(connection, transaction, $"""
            INSERT INTO custom_list_members (list_id, media_kind, {scope.MemberColumn}, tmdb_id, added_at)
            SELECT $list, {scope.KindSql}, $member,
                   CASE WHEN lower({scope.CatalogAlias}.provider) = 'tmdb' AND {scope.CatalogAlias}.external_id NOT GLOB '*[^0-9]*' AND CAST({scope.CatalogAlias}.external_id AS INTEGER) > 0 THEN CAST({scope.CatalogAlias}.external_id AS INTEGER) ELSE NULL END,
                   $now
              FROM {scope.CatalogTable} {scope.CatalogAlias}
             WHERE {scope.CatalogAlias}.id = $member
            ON CONFLICT(list_id, media_kind, tmdb_id) WHERE tmdb_id IS NOT NULL DO UPDATE SET
                {scope.MemberColumn} = excluded.{scope.MemberColumn},
                cloud_title = NULL,
                cloud_year = NULL;
            """);
        command.Parameters.AddWithValue("$list", listId);
        command.Parameters.AddWithValue("$member", memberId);
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        command.ExecuteNonQuery();

        RecordPendingAddIfSynced(connection, transaction, listId, scope.Kind, memberId, scope.IsMovie, now);
        transaction.Commit();
        _tracker?.IncrementPersonal();
    }

    public void RemoveMovieFromCustomList(int listId, int movieId)
    {
        ValidateId(listId, nameof(listId));
        ValidateId(movieId, nameof(movieId));
        RemoveFromCustomListCore(listId, movieId, CustomListScope.Movie);
    }

    /// <summary>Shared movie/show remove: pending-sync record, then delete local and matching cloud rows.</summary>
    private void RemoveFromCustomListCore(int listId, int memberId, CustomListScope scope)
    {
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        RecordPendingRemoveIfSynced(connection, transaction, listId, scope.Kind, memberId, scope.IsMovie, DateTimeOffset.UtcNow);

        int? tmdbId = null;
        using (var getTmdb = Command(connection, transaction, $"SELECT external_id FROM {scope.CatalogTable} WHERE id = $id AND lower(provider) = 'tmdb';"))
        {
            getTmdb.Parameters.AddWithValue("$id", memberId);
            var ext = getTmdb.ExecuteScalar()?.ToString();
            if (int.TryParse(ext, out var val) && val > 0) tmdbId = val;
        }

        using var command = Command(connection, transaction, $"""
            DELETE FROM custom_list_members
             WHERE list_id = $list
               AND (
                 {scope.MemberColumn} = $member
                 OR ($tmdb IS NOT NULL AND media_kind = {scope.KindSql} AND tmdb_id = $tmdb)
               );
            """);
        command.Parameters.AddWithValue("$list", listId);
        command.Parameters.AddWithValue("$member", memberId);
        command.Parameters.AddWithValue("$tmdb", (object?)tmdbId ?? DBNull.Value);
        command.ExecuteNonQuery();
        transaction.Commit();
        _tracker?.IncrementPersonal();
    }

    public IReadOnlySet<int> GetCustomListIdsForMovie(int movieId)
    {
        ValidateId(movieId, nameof(movieId));
        return GetCustomListIdsCore(movieId, CustomListScope.Movie);
    }

    public IReadOnlySet<int> GetCustomListIdsForShow(int showId)
    {
        ValidateId(showId, nameof(showId));
        return GetCustomListIdsCore(showId, CustomListScope.Show);
    }

    private IReadOnlySet<int> GetCustomListIdsCore(int memberId, CustomListScope scope)
    {
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = Command(connection, null, $"""
            SELECT clm.list_id
              FROM custom_list_members clm
              JOIN custom_lists cl ON clm.list_id = cl.id
             WHERE clm.{scope.MemberColumn} = $member AND cl.is_deleted = 0;
            """);
        command.Parameters.AddWithValue("$member", memberId);
        var ids = new HashSet<int>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) ids.Add(reader.GetInt32(0));
        return ids;
    }

    public IReadOnlyList<CustomListMember> ListCustomListItems(int listId, int limit = int.MaxValue, int offset = 0)
    {
        ValidateId(listId, nameof(listId));
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit));
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT kind, id, title, year, poster, is_missing, custom_title, canonical_title, tmdb_id, is_cloud FROM (
                SELECT 'MOVIE' AS kind, m.id AS id, COALESCE(NULLIF(m.custom_display_title, ''), m.title) AS title, m.year AS year, m.poster_path AS poster,
                       CASE WHEN EXISTS (SELECT 1 FROM media_files mf WHERE mf.movie_id = m.id AND mf.status = 'PRESENT')
                            THEN 0 ELSE 1 END AS is_missing,
                       m.custom_display_title AS custom_title,
                       m.title AS canonical_title,
                       clm.tmdb_id AS tmdb_id,
                       0 AS is_cloud,
                       clm.added_at AS added_at
                  FROM custom_list_members clm
                  JOIN movies m ON m.id = clm.movie_id
                 WHERE clm.list_id = $list AND clm.media_kind = 'MOVIE'
                UNION ALL
                SELECT 'SHOW', s.id, COALESCE(NULLIF(s.custom_display_title, ''), s.title) AS title, s.year, s.poster_path,
                       CASE WHEN EXISTS (
                           SELECT 1 FROM episode_media_files emf
                             JOIN media_files mf ON mf.id = emf.media_file_id
                             JOIN tv_episodes e ON e.id = emf.episode_id
                             JOIN tv_seasons se ON se.id = e.season_id
                            WHERE se.show_id = s.id AND mf.status = 'PRESENT')
                            THEN 0 ELSE 1 END,
                       s.custom_display_title AS custom_title,
                       s.title AS canonical_title,
                       clm.tmdb_id AS tmdb_id,
                       0 AS is_cloud,
                       clm.added_at
                  FROM custom_list_members clm
                  JOIN tv_shows s ON s.id = clm.show_id
                 WHERE clm.list_id = $list AND clm.media_kind = 'SHOW'
                UNION ALL
                SELECT clm.media_kind AS kind, 0 AS id, COALESCE(clm.cloud_title, 'TMDB #' || clm.tmdb_id) AS title, clm.cloud_year AS year, NULL AS poster,
                       1 AS is_missing,
                       NULL AS custom_title,
                       COALESCE(clm.cloud_title, 'TMDB #' || clm.tmdb_id) AS canonical_title,
                       clm.tmdb_id AS tmdb_id,
                       1 AS is_cloud,
                       clm.added_at AS added_at
                  FROM custom_list_members clm
                 WHERE clm.list_id = $list AND clm.movie_id IS NULL AND clm.show_id IS NULL
            )
             ORDER BY datetime(added_at) DESC, id DESC
             LIMIT $limit OFFSET $offset;
            """;
        command.Parameters.AddWithValue("$list", listId);
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$offset", offset);
        var result = new List<CustomListMember>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(new CustomListMember(
                reader.GetString(0) == "SHOW" ? CustomListMediaKind.Show : CustomListMediaKind.Movie,
                reader.GetInt32(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetInt32(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetInt32(5) != 0,
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetInt32(8),
                reader.GetInt32(9) == 1));
        }
        return result;
    }

    public int UpsertTraktCustomList(string name, long traktListId, string? traktSlug, DateTimeOffset now, string syncStatus = "SYNCED")
    {
        if (traktListId <= 0) throw new ArgumentOutOfRangeException(nameof(traktListId));
        var trimmed = ValidateListName(name);
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);

        using var findCmd = Command(connection, transaction,
            "SELECT id, display_name FROM custom_lists WHERE trakt_list_id = $traktId;");
        findCmd.Parameters.AddWithValue("$traktId", traktListId);
        using (var reader = findCmd.ExecuteReader())
        {
            if (reader.Read())
            {
                var existingId = reader.GetInt32(0);
                using var updateCmd = Command(connection, transaction, """
                    UPDATE custom_lists
                       -- Review S1: a blank/missing slug in one malformed
                       -- payload must not wipe a correct stored slug.
                       SET trakt_slug = COALESCE(NULLIF(TRIM($slug), ''), trakt_slug),
                           sync_status = CASE WHEN sync_status = 'PENDING_DELETE' THEN sync_status ELSE $status END,
                           is_deleted = CASE WHEN sync_status = 'PENDING_DELETE' THEN 1 ELSE 0 END
                     WHERE id = $id;
                    """);
                updateCmd.Parameters.AddWithValue("$slug", (object?)traktSlug ?? DBNull.Value);
                updateCmd.Parameters.AddWithValue("$status", syncStatus);
                updateCmd.Parameters.AddWithValue("$id", existingId);
                updateCmd.ExecuteNonQuery();
                transaction.Commit();
                _tracker?.IncrementPersonal();
                return existingId;
            }
        }

        using var conflictCmd = Command(connection, transaction,
            "SELECT id, display_name FROM custom_lists WHERE trakt_list_id IS NULL AND is_deleted = 0;");
        var conflictingIds = new List<(int Id, string Name)>();
        using (var conflictReader = conflictCmd.ExecuteReader())
        {
            while (conflictReader.Read())
            {
                var id = conflictReader.GetInt32(0);
                var existingName = conflictReader.GetString(1);
                if (string.Equals(existingName.Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    conflictingIds.Add((id, existingName));
                }
            }
        }

        foreach (var (conflictId, conflictName) in conflictingIds)
        {
            // Audit 2026-12-29 (M5): the prefixed name itself may already
            // exist; keep suffixing until unique among non-deleted lists.
            var prefixed = $"[TBD] {conflictName}";
            var suffix = 2;
            while (true)
            {
                using var taken = Command(connection, transaction,
                    "SELECT 1 FROM custom_lists WHERE is_deleted = 0 AND id <> $id AND lower(trim(display_name)) = lower(trim($name)) LIMIT 1;");
                taken.Parameters.AddWithValue("$id", conflictId);
                taken.Parameters.AddWithValue("$name", prefixed);
                if (taken.ExecuteScalar() is null) break;
                prefixed = $"[TBD] {conflictName} ({suffix++})";
            }
            using var renameCmd = Command(connection, transaction,
                "UPDATE custom_lists SET display_name = $prefixed WHERE id = $id;");
            renameCmd.Parameters.AddWithValue("$prefixed", prefixed);
            renameCmd.Parameters.AddWithValue("$id", conflictId);
            renameCmd.ExecuteNonQuery();
        }

        using var insertCmd = Command(connection, transaction, """
            INSERT INTO custom_lists (display_name, created_at, trakt_list_id, trakt_slug, sync_status, is_deleted, last_synced_at)
            VALUES ($name, $now, $traktId, NULLIF(TRIM($slug), ''), $status, 0, $now);
            SELECT last_insert_rowid();
            """);
        insertCmd.Parameters.AddWithValue("$name", trimmed);
        insertCmd.Parameters.AddWithValue("$now", now.ToString("O"));
        insertCmd.Parameters.AddWithValue("$traktId", traktListId);
        insertCmd.Parameters.AddWithValue("$slug", (object?)traktSlug ?? DBNull.Value);
        insertCmd.Parameters.AddWithValue("$status", syncStatus);

        var newId = checked((int)(long)(insertCmd.ExecuteScalar() ?? throw new InvalidOperationException("Insert returned no ID.")));
        transaction.Commit();
        _tracker?.IncrementPersonal();
        return newId;
    }

    public void AddCloudMediaToCustomList(int listId, CustomListMediaKind kind, int tmdbId, DateTimeOffset now)
    {
        AddCloudMediaToCustomList(listId, kind, tmdbId, now, null, null);
    }

    public void AddCloudMediaToCustomList(int listId, CustomListMediaKind kind, int tmdbId, DateTimeOffset now, string? title, int? year, bool recordPending = true)
    {
        ValidateId(listId, nameof(listId));
        if (tmdbId <= 0) throw new ArgumentOutOfRangeException(nameof(tmdbId));

        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        RequireCustomList(connection, listId, transaction);

        int? localMovieId = null;
        int? localShowId = null;

        if (kind == CustomListMediaKind.Movie)
        {
            using var findMovie = Command(connection, transaction,
                "SELECT id FROM movies WHERE lower(provider) = 'tmdb' AND external_id = $tmdb LIMIT 1;");
            findMovie.Parameters.AddWithValue("$tmdb", tmdbId.ToString(CultureInfo.InvariantCulture));
            var obj = findMovie.ExecuteScalar();
            if (obj != null && obj != DBNull.Value) localMovieId = Convert.ToInt32(obj);
        }
        else
        {
            using var findShow = Command(connection, transaction,
                "SELECT id FROM tv_shows WHERE lower(provider) = 'tmdb' AND external_id = $tmdb LIMIT 1;");
            findShow.Parameters.AddWithValue("$tmdb", tmdbId.ToString(CultureInfo.InvariantCulture));
            var obj = findShow.ExecuteScalar();
            if (obj != null && obj != DBNull.Value) localShowId = Convert.ToInt32(obj);
        }

        var kindStr = kind == CustomListMediaKind.Show ? "SHOW" : "MOVIE";
        var localMemberId = kind == CustomListMediaKind.Movie ? localMovieId : localShowId;
        if (localMemberId.HasValue)
        {
            var memberCol = kind == CustomListMediaKind.Movie ? "movie_id" : "show_id";
            using var findLocalRow = Command(connection, transaction,
                $"SELECT id FROM custom_list_members WHERE list_id = $list AND {memberCol} = $localId;");
            findLocalRow.Parameters.AddWithValue("$list", listId);
            findLocalRow.Parameters.AddWithValue("$localId", localMemberId.Value);
            var existingLocalRowId = findLocalRow.ExecuteScalar();
            if (existingLocalRowId != null && existingLocalRowId != DBNull.Value)
            {
                // Merge EVERY other row carrying this tmdb_id, not only cloud rows
                // (member column IS NULL): a duplicate local row for the same TMDB
                // title would otherwise make the UPDATE below violate
                // ux_custom_list_members_tmdb and roll back the whole add.
                using var purgeCloud = Command(connection, transaction,
                    "DELETE FROM custom_list_members WHERE list_id = $list AND media_kind = $kind AND tmdb_id = $tmdb AND id <> $keepId;");
                purgeCloud.Parameters.AddWithValue("$list", listId);
                purgeCloud.Parameters.AddWithValue("$kind", kindStr);
                purgeCloud.Parameters.AddWithValue("$tmdb", tmdbId);
                purgeCloud.Parameters.AddWithValue("$keepId", existingLocalRowId);
                purgeCloud.ExecuteNonQuery();

                using var updateLocal = Command(connection, transaction, """
                    UPDATE custom_list_members
                       SET tmdb_id = $tmdb,
                           cloud_title = COALESCE($title, cloud_title),
                           cloud_year = COALESCE($year, cloud_year)
                     WHERE id = $id;
                    """);
                updateLocal.Parameters.AddWithValue("$tmdb", tmdbId);
                updateLocal.Parameters.AddWithValue("$title", (object?)title ?? DBNull.Value);
                updateLocal.Parameters.AddWithValue("$year", (object?)year ?? DBNull.Value);
                updateLocal.Parameters.AddWithValue("$id", existingLocalRowId);
                updateLocal.ExecuteNonQuery();

                if (recordPending)
                {
                    RecordPendingCloudAddIfSynced(connection, transaction, listId, kindStr, tmdbId, now);
                }

                transaction.Commit();
                _tracker?.IncrementPersonal();
                return;
            }
        }

        using var insertCmd = Command(connection, transaction, """
            INSERT INTO custom_list_members (list_id, media_kind, tmdb_id, movie_id, show_id, cloud_title, cloud_year, added_at)
            VALUES ($list, $kind, $tmdb, $movie, $show, $title, $year, $now)
            ON CONFLICT(list_id, media_kind, tmdb_id) WHERE tmdb_id IS NOT NULL DO UPDATE SET
                movie_id = COALESCE(excluded.movie_id, custom_list_members.movie_id),
                show_id = COALESCE(excluded.show_id, custom_list_members.show_id),
                cloud_title = COALESCE(excluded.cloud_title, custom_list_members.cloud_title),
                cloud_year = COALESCE(excluded.cloud_year, custom_list_members.cloud_year);
            """);
        insertCmd.Parameters.AddWithValue("$list", listId);
        insertCmd.Parameters.AddWithValue("$kind", kindStr);
        insertCmd.Parameters.AddWithValue("$tmdb", tmdbId);
        insertCmd.Parameters.AddWithValue("$movie", (object?)localMovieId ?? DBNull.Value);
        insertCmd.Parameters.AddWithValue("$show", (object?)localShowId ?? DBNull.Value);
        insertCmd.Parameters.AddWithValue("$title", (object?)title ?? DBNull.Value);
        insertCmd.Parameters.AddWithValue("$year", (object?)year ?? DBNull.Value);
        insertCmd.Parameters.AddWithValue("$now", now.ToString("O"));
        insertCmd.ExecuteNonQuery();

        if (recordPending)
        {
            RecordPendingCloudAddIfSynced(connection, transaction, listId, kindStr, tmdbId, now);
        }

        transaction.Commit();
        _tracker?.IncrementPersonal();
    }

    /// <summary>
    /// Latest queued ADD/REMOVE for one list item, by insertion order. The
    /// caller holds the write gate and an immediate transaction, so the
    /// read-then-insert in the RecordPending* helpers cannot race.
    /// </summary>
    private static (string? ActionType, DateTimeOffset? CreatedAt) LatestPendingListAction(
        SqliteConnection connection, SqliteTransaction transaction,
        int listId, string kindStr, int tmdbId)
    {
        using var command = Command(connection, transaction, """
            SELECT action_type, created_at FROM custom_list_pending_actions
             WHERE list_id = $list AND media_kind = $kind AND tmdb_id = $tmdb
               AND action_type IN ('ADD', 'REMOVE')
             ORDER BY id DESC LIMIT 1;
            """);
        command.Parameters.AddWithValue("$list", listId);
        command.Parameters.AddWithValue("$kind", kindStr);
        command.Parameters.AddWithValue("$tmdb", tmdbId);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            return (null, null);
        }

        // Tolerant: one corrupt created_at must not block recording for the
        // item forever; MinValue simply loses the ordering comparison.
        var createdAt = MovieRepository.ParseTimestamp(reader.GetString(1));
        return (reader.GetString(0),
            createdAt == DateTimeOffset.MinValue ? null : createdAt);
    }

    /// <summary>
    /// Queue compaction replays the last action per item ordered by
    /// (created_at, id), but callers pass their own "now" (and the cloud
    /// REMOVE stamps UtcNow), so a re-ADD could carry an earlier timestamp
    /// than the REMOVE it follows and compaction would replay the REMOVE.
    /// Stamp each new pending action strictly after the item's latest queued
    /// action so timestamp order always matches insertion order.
    /// </summary>
    private static DateTimeOffset NextPendingListActionCreatedAt(
        SqliteConnection connection, SqliteTransaction transaction,
        int listId, string kindStr, int tmdbId, DateTimeOffset now)
    {
        var (_, latestCreatedAt) = LatestPendingListAction(
            connection, transaction, listId, kindStr, tmdbId);
        return latestCreatedAt is { } latest && latest >= now
            ? latest.AddTicks(1)
            : now;
    }

    /// <summary>
    /// D-B6: mirror of the cloud REMOVE pending insert — a cloud ADD to a
    /// Trakt-synced list queues a pending ADD in the caller's transaction, so the
    /// add survives offline/exit-before-push instead of relying solely on the
    /// immediate PushCustomListItemAsync (a later sync pull would prune it).
    /// Deduped only when the latest queued action for the item is already an
    /// ADD (review 2026-12-28 R1): ADD -> REMOVE -> re-ADD must queue a fresh
    /// ADD, or compaction replays only the REMOVE and reconcile prunes the
    /// re-added member.
    /// </summary>
    private static void RecordPendingCloudAddIfSynced(
        SqliteConnection connection, SqliteTransaction transaction,
        int listId, string kindStr, int tmdbId, DateTimeOffset now)
    {
        using (var synced = Command(connection, transaction,
            "SELECT 1 FROM custom_lists WHERE id = $list AND trakt_list_id IS NOT NULL AND is_deleted = 0;"))
        {
            synced.Parameters.AddWithValue("$list", listId);
            if (synced.ExecuteScalar() is null)
            {
                return;
            }
        }

        var (latestAction, latestCreatedAt) = LatestPendingListAction(
            connection, transaction, listId, kindStr, tmdbId);
        if (string.Equals(latestAction, "ADD", StringComparison.Ordinal))
        {
            return;
        }

        var createdAt = latestCreatedAt is { } latest && latest >= now
            ? latest.AddTicks(1)
            : now;
        using var command = Command(connection, transaction, """
            INSERT INTO custom_list_pending_actions (list_id, media_kind, tmdb_id, action_type, created_at)
            VALUES ($list, $kind, $tmdb, 'ADD', $now);
            """);
        command.Parameters.AddWithValue("$list", listId);
        command.Parameters.AddWithValue("$kind", kindStr);
        command.Parameters.AddWithValue("$tmdb", tmdbId);
        command.Parameters.AddWithValue("$now", createdAt.ToString("O", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
    }

    public void RemoveCloudMediaFromCustomList(int listId, CustomListMediaKind kind, int tmdbId)
    {
        ValidateId(listId, nameof(listId));
        if (tmdbId <= 0) throw new ArgumentOutOfRangeException(nameof(tmdbId));

        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        RequireCustomList(connection, listId, transaction);

        using var chk = Command(connection, transaction, "SELECT trakt_list_id FROM custom_lists WHERE id = $id AND is_deleted = 0;");
        chk.Parameters.AddWithValue("$id", listId);
        var traktIdObj = chk.ExecuteScalar();
        // Audit 2026-12-29 (M8): only queue the REMOVE when a membership row
        // actually exists; a stale REMOVE would delete a later re-add.
        var memberExists = false;
        if (traktIdObj != null && traktIdObj != DBNull.Value)
        {
            using var memberChk = Command(connection, transaction, """
                SELECT 1 FROM custom_list_members
                 WHERE list_id = $list AND media_kind = $kind
                   AND (tmdb_id = $tmdb OR movie_id IN (SELECT id FROM movies WHERE lower(provider) = 'tmdb' AND external_id = $tmdbStr) OR show_id IN (SELECT id FROM tv_shows WHERE lower(provider) = 'tmdb' AND external_id = $tmdbStr))
                 LIMIT 1;
                """);
            memberChk.Parameters.AddWithValue("$list", listId);
            memberChk.Parameters.AddWithValue("$kind", kind == CustomListMediaKind.Show ? "SHOW" : "MOVIE");
            memberChk.Parameters.AddWithValue("$tmdb", tmdbId);
            memberChk.Parameters.AddWithValue("$tmdbStr", tmdbId.ToString(CultureInfo.InvariantCulture));
            memberExists = memberChk.ExecuteScalar() is not null;
        }
        if (memberExists)
        {
            using var insPending = Command(connection, transaction,
                "INSERT INTO custom_list_pending_actions(list_id, media_kind, tmdb_id, action_type, created_at) VALUES ($lid, $kind, $tmdb, 'REMOVE', $created);");
            insPending.Parameters.AddWithValue("$lid", listId);
            insPending.Parameters.AddWithValue("$kind", kind == CustomListMediaKind.Show ? "SHOW" : "MOVIE");
            insPending.Parameters.AddWithValue("$tmdb", tmdbId);
            insPending.Parameters.AddWithValue("$created", NextPendingListActionCreatedAt(
                connection, transaction, listId,
                kind == CustomListMediaKind.Show ? "SHOW" : "MOVIE", tmdbId,
                DateTimeOffset.UtcNow).ToString("O", CultureInfo.InvariantCulture));
            insPending.ExecuteNonQuery();
        }

        using var deleteCmd = Command(connection, transaction, """
            DELETE FROM custom_list_members
             WHERE list_id = $list
               AND media_kind = $kind
               AND (tmdb_id = $tmdb OR movie_id IN (SELECT id FROM movies WHERE lower(provider) = 'tmdb' AND external_id = $tmdbStr) OR show_id IN (SELECT id FROM tv_shows WHERE lower(provider) = 'tmdb' AND external_id = $tmdbStr));
            """);
        deleteCmd.Parameters.AddWithValue("$list", listId);
        deleteCmd.Parameters.AddWithValue("$kind", kind == CustomListMediaKind.Show ? "SHOW" : "MOVIE");
        deleteCmd.Parameters.AddWithValue("$tmdb", tmdbId);
        deleteCmd.Parameters.AddWithValue("$tmdbStr", tmdbId.ToString(CultureInfo.InvariantCulture));
        deleteCmd.ExecuteNonQuery();

        transaction.Commit();
        _tracker?.IncrementPersonal();
    }

    public void UpsertLocalMediaInCustomList(int listId, CustomListMediaKind kind, int localId, int tmdbId, DateTimeOffset now)
    {
        ValidateId(listId, nameof(listId));
        ValidateId(localId, nameof(localId));
        if (tmdbId <= 0) throw new ArgumentOutOfRangeException(nameof(tmdbId));

        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        RequireCustomList(connection, listId, transaction);

        if (kind == CustomListMediaKind.Movie)
        {
            RequireMovie(connection, localId, transaction);

            using var findLocal = Command(connection, transaction,
                "SELECT id FROM custom_list_members WHERE list_id = $list AND movie_id = $movie;");
            findLocal.Parameters.AddWithValue("$list", listId);
            findLocal.Parameters.AddWithValue("$movie", localId);
            var localRowId = findLocal.ExecuteScalar();

            if (localRowId != null && localRowId != DBNull.Value)
            {
                // Audit 2026-12-29 (H3): merge every other row with this
                // tmdb_id (duplicate local edition included), not only cloud.
                using var deleteCloud = Command(connection, transaction,
                    "DELETE FROM custom_list_members WHERE list_id = $list AND media_kind = 'MOVIE' AND tmdb_id = $tmdb AND id <> $keepId;");
                deleteCloud.Parameters.AddWithValue("$list", listId);
                deleteCloud.Parameters.AddWithValue("$tmdb", tmdbId);
                deleteCloud.Parameters.AddWithValue("$keepId", localRowId);
                deleteCloud.ExecuteNonQuery();

                using var updateLocal = Command(connection, transaction,
                    "UPDATE custom_list_members SET tmdb_id = $tmdb WHERE id = $id;");
                updateLocal.Parameters.AddWithValue("$tmdb", tmdbId);
                updateLocal.Parameters.AddWithValue("$id", localRowId);
                updateLocal.ExecuteNonQuery();
            }
            else
            {
                using var findCloud = Command(connection, transaction,
                    "SELECT id FROM custom_list_members WHERE list_id = $list AND media_kind = 'MOVIE' AND tmdb_id = $tmdb AND movie_id IS NULL;");
                findCloud.Parameters.AddWithValue("$list", listId);
                findCloud.Parameters.AddWithValue("$tmdb", tmdbId);
                var cloudRowId = findCloud.ExecuteScalar();

                if (cloudRowId != null && cloudRowId != DBNull.Value)
                {
                    using var upgradeCloud = Command(connection, transaction,
                        "UPDATE custom_list_members SET movie_id = $movie, cloud_title = NULL, cloud_year = NULL WHERE id = $id;");
                    upgradeCloud.Parameters.AddWithValue("$movie", localId);
                    upgradeCloud.Parameters.AddWithValue("$id", cloudRowId);
                    upgradeCloud.ExecuteNonQuery();
                }
                else
                {
                    using var insertCmd = Command(connection, transaction, """
                        INSERT INTO custom_list_members (list_id, media_kind, movie_id, tmdb_id, added_at)
                        VALUES ($list, 'MOVIE', $movie, $tmdb, $now)
                        ON CONFLICT(list_id, media_kind, tmdb_id) WHERE tmdb_id IS NOT NULL DO UPDATE SET
                            movie_id = excluded.movie_id,
                            cloud_title = NULL,
                            cloud_year = NULL;
                        """);
                    insertCmd.Parameters.AddWithValue("$list", listId);
                    insertCmd.Parameters.AddWithValue("$movie", localId);
                    insertCmd.Parameters.AddWithValue("$tmdb", tmdbId);
                    insertCmd.Parameters.AddWithValue("$now", now.ToString("O"));
                    insertCmd.ExecuteNonQuery();
                }
            }
        }
        else
        {
            RequireShow(connection, localId, transaction);

            using var findLocal = Command(connection, transaction,
                "SELECT id FROM custom_list_members WHERE list_id = $list AND show_id = $show;");
            findLocal.Parameters.AddWithValue("$list", listId);
            findLocal.Parameters.AddWithValue("$show", localId);
            var localRowId = findLocal.ExecuteScalar();

            if (localRowId != null && localRowId != DBNull.Value)
            {
                using var deleteCloud = Command(connection, transaction,
                    "DELETE FROM custom_list_members WHERE list_id = $list AND media_kind = 'SHOW' AND tmdb_id = $tmdb AND id <> $keepId;");
                deleteCloud.Parameters.AddWithValue("$list", listId);
                deleteCloud.Parameters.AddWithValue("$tmdb", tmdbId);
                deleteCloud.Parameters.AddWithValue("$keepId", localRowId);
                deleteCloud.ExecuteNonQuery();

                using var updateLocal = Command(connection, transaction,
                    "UPDATE custom_list_members SET tmdb_id = $tmdb WHERE id = $id;");
                updateLocal.Parameters.AddWithValue("$tmdb", tmdbId);
                updateLocal.Parameters.AddWithValue("$id", localRowId);
                updateLocal.ExecuteNonQuery();
            }
            else
            {
                using var findCloud = Command(connection, transaction,
                    "SELECT id FROM custom_list_members WHERE list_id = $list AND media_kind = 'SHOW' AND tmdb_id = $tmdb AND show_id IS NULL;");
                findCloud.Parameters.AddWithValue("$list", listId);
                findCloud.Parameters.AddWithValue("$tmdb", tmdbId);
                var cloudRowId = findCloud.ExecuteScalar();

                if (cloudRowId != null && cloudRowId != DBNull.Value)
                {
                    using var upgradeCloud = Command(connection, transaction,
                        "UPDATE custom_list_members SET show_id = $show, cloud_title = NULL, cloud_year = NULL WHERE id = $id;");
                    upgradeCloud.Parameters.AddWithValue("$show", localId);
                    upgradeCloud.Parameters.AddWithValue("$id", cloudRowId);
                    upgradeCloud.ExecuteNonQuery();
                }
                else
                {
                    using var insertCmd = Command(connection, transaction, """
                        INSERT INTO custom_list_members (list_id, media_kind, show_id, tmdb_id, added_at)
                        VALUES ($list, 'SHOW', $show, $tmdb, $now)
                        ON CONFLICT(list_id, media_kind, tmdb_id) WHERE tmdb_id IS NOT NULL DO UPDATE SET
                            show_id = excluded.show_id,
                            cloud_title = NULL,
                            cloud_year = NULL;
                        """);
                    insertCmd.Parameters.AddWithValue("$list", listId);
                    insertCmd.Parameters.AddWithValue("$show", localId);
                    insertCmd.Parameters.AddWithValue("$tmdb", tmdbId);
                    insertCmd.Parameters.AddWithValue("$now", now.ToString("O"));
                    insertCmd.ExecuteNonQuery();
                }
            }
        }

        transaction.Commit();
        _tracker?.IncrementPersonal();
    }

    public void DeduplicateCustomListMembers()
    {
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);

        using var purgeMovieClouds = Command(connection, transaction, """
            DELETE FROM custom_list_members
             WHERE movie_id IS NULL AND show_id IS NULL AND tmdb_id IS NOT NULL AND media_kind = 'MOVIE'
               AND EXISTS (
                   SELECT 1 FROM custom_list_members clm2
                    WHERE clm2.list_id = custom_list_members.list_id
                      AND clm2.media_kind = 'MOVIE'
                      AND clm2.movie_id IS NOT NULL
                      AND (
                          clm2.tmdb_id = custom_list_members.tmdb_id
                          OR EXISTS (SELECT 1 FROM movies m WHERE m.id = clm2.movie_id AND lower(m.provider) = 'tmdb' AND m.external_id = CAST(custom_list_members.tmdb_id AS TEXT))
                      )
               );
            """);
        purgeMovieClouds.ExecuteNonQuery();

        using var purgeShowClouds = Command(connection, transaction, """
            DELETE FROM custom_list_members
             WHERE movie_id IS NULL AND show_id IS NULL AND tmdb_id IS NOT NULL AND media_kind = 'SHOW'
               AND EXISTS (
                   SELECT 1 FROM custom_list_members clm2
                    WHERE clm2.list_id = custom_list_members.list_id
                      AND clm2.media_kind = 'SHOW'
                      AND clm2.show_id IS NOT NULL
                      AND (
                          clm2.tmdb_id = custom_list_members.tmdb_id
                          OR EXISTS (SELECT 1 FROM tv_shows s WHERE s.id = clm2.show_id AND lower(s.provider) = 'tmdb' AND s.external_id = CAST(custom_list_members.tmdb_id AS TEXT))
                      )
               );
            """);
        purgeShowClouds.ExecuteNonQuery();

        // Audit 2026-12-29 (H3): link only when no sibling already carries
        // the tmdb_id and this is the lowest-id duplicate — otherwise the
        // bulk UPDATE violates ux_custom_list_members_tmdb and fails the
        // whole reconcile.
        using var linkLocalMovieTmdb = Command(connection, transaction, """
            UPDATE custom_list_members
               SET tmdb_id = (SELECT CAST(m.external_id AS INTEGER) FROM movies m WHERE m.id = custom_list_members.movie_id AND lower(m.provider) = 'tmdb' AND m.external_id NOT GLOB '*[^0-9]*' AND CAST(m.external_id AS INTEGER) > 0 LIMIT 1)
             WHERE media_kind = 'MOVIE' AND movie_id IS NOT NULL AND tmdb_id IS NULL
               AND EXISTS (SELECT 1 FROM movies m WHERE m.id = custom_list_members.movie_id AND lower(m.provider) = 'tmdb' AND m.external_id NOT GLOB '*[^0-9]*' AND CAST(m.external_id AS INTEGER) > 0)
               AND NOT EXISTS (
                   SELECT 1 FROM custom_list_members other
                    WHERE other.list_id = custom_list_members.list_id
                      AND other.media_kind = 'MOVIE'
                      AND other.id <> custom_list_members.id
                      AND other.tmdb_id = (SELECT CAST(m.external_id AS INTEGER) FROM movies m WHERE m.id = custom_list_members.movie_id LIMIT 1))
               AND NOT EXISTS (
                   SELECT 1 FROM custom_list_members other
                     JOIN movies om ON om.id = other.movie_id
                    WHERE other.list_id = custom_list_members.list_id
                      AND other.media_kind = 'MOVIE'
                      AND other.id < custom_list_members.id
                      AND other.tmdb_id IS NULL
                      AND lower(om.provider) = 'tmdb'
                      AND om.external_id NOT GLOB '*[^0-9]*'
                      AND CAST(om.external_id AS INTEGER) =
                          (SELECT CAST(m.external_id AS INTEGER) FROM movies m WHERE m.id = custom_list_members.movie_id LIMIT 1));
            """);
        linkLocalMovieTmdb.ExecuteNonQuery();

        using var linkLocalShowTmdb = Command(connection, transaction, """
            UPDATE custom_list_members
               SET tmdb_id = (SELECT CAST(s.external_id AS INTEGER) FROM tv_shows s WHERE s.id = custom_list_members.show_id AND lower(s.provider) = 'tmdb' AND s.external_id NOT GLOB '*[^0-9]*' AND CAST(s.external_id AS INTEGER) > 0 LIMIT 1)
             WHERE media_kind = 'SHOW' AND show_id IS NOT NULL AND tmdb_id IS NULL
               AND EXISTS (SELECT 1 FROM tv_shows s WHERE s.id = custom_list_members.show_id AND lower(s.provider) = 'tmdb' AND s.external_id NOT GLOB '*[^0-9]*' AND CAST(s.external_id AS INTEGER) > 0)
               AND NOT EXISTS (
                   SELECT 1 FROM custom_list_members other
                    WHERE other.list_id = custom_list_members.list_id
                      AND other.media_kind = 'SHOW'
                      AND other.id <> custom_list_members.id
                      AND other.tmdb_id = (SELECT CAST(s.external_id AS INTEGER) FROM tv_shows s WHERE s.id = custom_list_members.show_id LIMIT 1))
               AND NOT EXISTS (
                   SELECT 1 FROM custom_list_members other
                     JOIN tv_shows os ON os.id = other.show_id
                    WHERE other.list_id = custom_list_members.list_id
                      AND other.media_kind = 'SHOW'
                      AND other.id < custom_list_members.id
                      AND other.tmdb_id IS NULL
                      AND lower(os.provider) = 'tmdb'
                      AND os.external_id NOT GLOB '*[^0-9]*'
                      AND CAST(os.external_id AS INTEGER) =
                          (SELECT CAST(s.external_id AS INTEGER) FROM tv_shows s WHERE s.id = custom_list_members.show_id LIMIT 1));
            """);
        linkLocalShowTmdb.ExecuteNonQuery();

        using var promoteMovieClouds = Command(connection, transaction, """
            UPDATE custom_list_members
               SET movie_id = (SELECT m.id FROM movies m WHERE lower(m.provider) = 'tmdb' AND m.external_id = CAST(custom_list_members.tmdb_id AS TEXT) LIMIT 1),
                   cloud_title = NULL,
                   cloud_year = NULL
             WHERE movie_id IS NULL AND show_id IS NULL AND tmdb_id IS NOT NULL AND media_kind = 'MOVIE'
               AND EXISTS (SELECT 1 FROM movies m WHERE lower(m.provider) = 'tmdb' AND m.external_id = CAST(custom_list_members.tmdb_id AS TEXT));
            """);
        promoteMovieClouds.ExecuteNonQuery();

        using var promoteShowClouds = Command(connection, transaction, """
            UPDATE custom_list_members
               SET show_id = (SELECT s.id FROM tv_shows s WHERE lower(s.provider) = 'tmdb' AND s.external_id = CAST(custom_list_members.tmdb_id AS TEXT) LIMIT 1),
                   cloud_title = NULL,
                   cloud_year = NULL
             WHERE movie_id IS NULL AND show_id IS NULL AND tmdb_id IS NOT NULL AND media_kind = 'SHOW'
               AND EXISTS (SELECT 1 FROM tv_shows s WHERE lower(s.provider) = 'tmdb' AND s.external_id = CAST(custom_list_members.tmdb_id AS TEXT));
            """);
        promoteShowClouds.ExecuteNonQuery();

        transaction.Commit();
        _tracker?.IncrementPersonal();
    }

    public void EnqueuePendingAction(int listId, CustomListMediaKind? kind, int? tmdbId, string actionType, DateTimeOffset now)
    {
        ValidateId(listId, nameof(listId));
        // Audit 2026-12-29 (M2): validate instead of CHECK-constraint crash /
        // silently-discarded poison rows, and stamp ADD/REMOVE strictly after
        // the item's latest queued action (same guard the internal helpers
        // use) so compaction order matches insertion order.
        if (actionType is not ("ADD" or "REMOVE" or "CREATE_LIST"))
            throw new ArgumentOutOfRangeException(nameof(actionType), $"Unknown pending action '{actionType}'.");
        if (actionType != "CREATE_LIST" && (!kind.HasValue || !tmdbId.HasValue || tmdbId.Value <= 0)) return;
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        var createdAt = now;
        if (actionType != "CREATE_LIST")
        {
            createdAt = NextPendingListActionCreatedAt(
                connection, transaction, listId,
                kind!.Value == CustomListMediaKind.Show ? "SHOW" : "MOVIE",
                tmdbId!.Value, now);
        }
        using var command = Command(connection, transaction, """
            INSERT INTO custom_list_pending_actions (list_id, media_kind, tmdb_id, action_type, created_at)
            VALUES ($list, $kind, $tmdb, $type, $now);
            """);
        command.Parameters.AddWithValue("$list", listId);
        command.Parameters.AddWithValue("$kind", kind.HasValue ? (kind.Value == CustomListMediaKind.Show ? "SHOW" : "MOVIE") : DBNull.Value);
        command.Parameters.AddWithValue("$tmdb", tmdbId.HasValue ? tmdbId.Value : DBNull.Value);
        command.Parameters.AddWithValue("$type", actionType);
        command.Parameters.AddWithValue("$now", UtcIso(createdAt));
        command.ExecuteNonQuery();
        transaction.Commit();
        _tracker?.IncrementPersonal();
    }

    public IReadOnlyList<CustomListPendingAction> ListPendingActions(int? listId = null)
    {
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = connection.CreateCommand();
        if (listId.HasValue)
        {
            command.CommandText = "SELECT id, list_id, media_kind, tmdb_id, action_type, created_at FROM custom_list_pending_actions WHERE list_id = $list ORDER BY julianday(created_at) ASC, id ASC;";
            command.Parameters.AddWithValue("$list", listId.Value);
        }
        else
        {
            command.CommandText = "SELECT id, list_id, media_kind, tmdb_id, action_type, created_at FROM custom_list_pending_actions ORDER BY julianday(created_at) ASC, id ASC;";
        }
        var list = new List<CustomListPendingAction>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            CustomListMediaKind? kind = reader.IsDBNull(2) ? null : (reader.GetString(2) == "SHOW" ? CustomListMediaKind.Show : CustomListMediaKind.Movie);
            int? tmdb = reader.IsDBNull(3) ? null : reader.GetInt32(3);
            list.Add(new CustomListPendingAction(
                reader.GetInt32(0),
                reader.GetInt32(1),
                kind,
                tmdb,
                reader.GetString(4),
                MovieRepository.ParseTimestamp(reader.GetString(5))));
        }
        return list;
    }

    public IReadOnlyList<CustomListRecord> ListUnlinkedCustomLists()
    {
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT cl.id, cl.display_name, COUNT(clm.id) AS member_count, cl.trakt_list_id, cl.trakt_slug, cl.sync_status, cl.last_synced_at
            FROM custom_lists cl
            LEFT JOIN custom_list_members clm ON clm.list_id = cl.id
            WHERE cl.trakt_list_id IS NULL AND cl.is_deleted = 0
            GROUP BY cl.id, cl.display_name, cl.created_at, cl.trakt_list_id, cl.trakt_slug, cl.sync_status, cl.last_synced_at
            ORDER BY cl.created_at ASC, cl.id ASC;
            """;
        var result = new List<CustomListRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(new CustomListRecord(
                reader.GetInt32(0),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.IsDBNull(3) ? null : reader.GetInt64(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? "SYNCED" : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6)));
        }
        return result;
    }

    public void LinkTraktCustomList(int listId, long traktListId, string traktSlug, DateTimeOffset now)
    {
        ValidateId(listId, nameof(listId));
        if (traktListId <= 0) throw new ArgumentOutOfRangeException(nameof(traktListId));
        ArgumentException.ThrowIfNullOrWhiteSpace(traktSlug);
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        // Audit 2026-12-29 (M5): two local lists linked to one remote list
        // prune/re-add each other's members on alternate reconciles.
        using (var duplicate = Command(connection, transaction,
            "SELECT id FROM custom_lists WHERE trakt_list_id = $traktId AND id <> $id AND is_deleted = 0 LIMIT 1;"))
        {
            duplicate.Parameters.AddWithValue("$traktId", traktListId);
            duplicate.Parameters.AddWithValue("$id", listId);
            if (duplicate.ExecuteScalar() is not null)
                throw new InvalidOperationException(
                    $"Trakt list {traktListId} is already linked to another local list.");
        }
        using var command = Command(connection, transaction, """
            UPDATE custom_lists
            SET trakt_list_id = $traktId,
                trakt_slug = $slug,
                sync_status = 'SYNCED',
                last_synced_at = $now
            WHERE id = $id AND is_deleted = 0 AND sync_status <> 'PENDING_DELETE';
            """);
        command.Parameters.AddWithValue("$id", listId);
        command.Parameters.AddWithValue("$traktId", traktListId);
        command.Parameters.AddWithValue("$slug", traktSlug);
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        if (command.ExecuteNonQuery() != 1)
            throw new KeyNotFoundException($"Custom list {listId} was not found or is pending delete.");
        transaction.Commit();
        _tracker?.IncrementPersonal();
    }

    public IReadOnlyList<(int MovieOrShowId, CustomListMediaKind Kind, int TmdbId)> ListLocalMembersWithTmdb(int listId)
    {
        ValidateId(listId, nameof(listId));
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COALESCE(movie_id, show_id, 0) AS item_id, media_kind, tmdb_id
            FROM custom_list_members
            WHERE list_id = $listId AND tmdb_id IS NOT NULL AND tmdb_id > 0;
            """;
        command.Parameters.AddWithValue("$listId", listId);
        var result = new List<(int, CustomListMediaKind, int)>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var itemId = reader.IsDBNull(0) ? 0 : reader.GetInt32(0);
            var kind = reader.GetString(1) == "SHOW" ? CustomListMediaKind.Show : CustomListMediaKind.Movie;
            var tmdbId = reader.GetInt32(2);
            result.Add((itemId, kind, tmdbId));
        }
        return result;
    }

    public void DeletePendingAction(int actionId)
    {
        ValidateId(actionId, nameof(actionId));
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = Command(connection, null, "DELETE FROM custom_list_pending_actions WHERE id = $id;");
        command.Parameters.AddWithValue("$id", actionId);
        command.ExecuteNonQuery();
        _tracker?.IncrementPersonal();
    }

    public void RemoveMemberByTmdbDirect(int listId, CustomListMediaKind kind, int tmdbId)
    {
        ValidateId(listId, nameof(listId));
        if (tmdbId <= 0) return;
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var deleteCmd = Command(connection, null, """
            DELETE FROM custom_list_members
             WHERE list_id = $list
               AND media_kind = $kind
               AND (tmdb_id = $tmdb OR movie_id IN (SELECT id FROM movies WHERE lower(provider) = 'tmdb' AND external_id = $tmdbStr) OR show_id IN (SELECT id FROM tv_shows WHERE lower(provider) = 'tmdb' AND external_id = $tmdbStr));
            """);
        deleteCmd.Parameters.AddWithValue("$list", listId);
        deleteCmd.Parameters.AddWithValue("$kind", kind == CustomListMediaKind.Show ? "SHOW" : "MOVIE");
        deleteCmd.Parameters.AddWithValue("$tmdb", tmdbId);
        deleteCmd.Parameters.AddWithValue("$tmdbStr", tmdbId.ToString(CultureInfo.InvariantCulture));
        deleteCmd.ExecuteNonQuery();
        _tracker?.IncrementPersonal();
    }

    public void EnqueueTraktPendingWatched(string mediaKind, int tmdbId, int? seasonNumber, int? episodeNumber, DateTimeOffset watchedAt, bool isWatched, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaKind);
        if (tmdbId <= 0) return;
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = Command(connection, null, """
            INSERT INTO trakt_pending_watched_actions (media_kind, tmdb_id, season_number, episode_number, watched_at, is_watched, created_at)
            VALUES ($kind, $tmdb, $season, $ep, $watched, $isWatched, $now);
            """);
        command.Parameters.AddWithValue("$kind", mediaKind.Trim().ToUpperInvariant());
        command.Parameters.AddWithValue("$tmdb", tmdbId);
        command.Parameters.AddWithValue("$season", seasonNumber.HasValue ? seasonNumber.Value : DBNull.Value);
        command.Parameters.AddWithValue("$ep", episodeNumber.HasValue ? episodeNumber.Value : DBNull.Value);
        command.Parameters.AddWithValue("$watched", UtcIso(watchedAt));
        command.Parameters.AddWithValue("$isWatched", isWatched ? 1 : 0);
        command.Parameters.AddWithValue("$now", UtcIso(now));
        command.ExecuteNonQuery();
        _tracker?.IncrementPersonal();
    }

    public IReadOnlyList<TraktPendingWatchedAction> ListTraktPendingWatched()
    {
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, media_kind, tmdb_id, season_number, episode_number, watched_at, is_watched, created_at FROM trakt_pending_watched_actions ORDER BY julianday(created_at) ASC, id ASC;";
        var list = new List<TraktPendingWatchedAction>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new TraktPendingWatchedAction(
                reader.GetInt32(0),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.IsDBNull(3) ? null : reader.GetInt32(3),
                reader.IsDBNull(4) ? null : reader.GetInt32(4),
                MovieRepository.ParseTimestamp(reader.GetString(5)),
                reader.GetInt32(6) == 1,
                MovieRepository.ParseTimestamp(reader.GetString(7))));
        }
        return list;
    }

    public void DeleteTraktPendingWatched(int actionId)
    {
        ValidateId(actionId, nameof(actionId));
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = Command(connection, null, "DELETE FROM trakt_pending_watched_actions WHERE id = $id;");
        command.Parameters.AddWithValue("$id", actionId);
        command.ExecuteNonQuery();
        _tracker?.IncrementPersonal();
    }

    public void EnqueueTraktPendingWatchlist(string mediaKind, int tmdbId, string action, DateTimeOffset now)
    {
        if (tmdbId <= 0) return;
        EnqueueTraktPendingWatchlistBatch(new[] { (mediaKind, tmdbId, action) }, now);
    }

    public void EnqueueTraktPendingWatchlistBatch(IReadOnlyList<(string MediaKind, int TmdbId, string Action)> actions, DateTimeOffset now)
    {
        if (actions == null || actions.Count == 0) return;
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);

        using var deleteCmd = Command(connection, transaction, "DELETE FROM trakt_pending_watchlist_actions WHERE media_kind = $kind AND tmdb_id = $tmdb;");
        var delKind = deleteCmd.Parameters.Add("$kind", SqliteType.Text);
        var delTmdb = deleteCmd.Parameters.Add("$tmdb", SqliteType.Integer);

        using var insertCmd = Command(connection, transaction, """
            INSERT INTO trakt_pending_watchlist_actions (media_kind, tmdb_id, action, created_at)
            VALUES ($kind, $tmdb, $action, $now);
            """);
        var inKind = insertCmd.Parameters.Add("$kind", SqliteType.Text);
        var inTmdb = insertCmd.Parameters.Add("$tmdb", SqliteType.Integer);
        var inAct = insertCmd.Parameters.Add("$action", SqliteType.Text);
        var inNow = insertCmd.Parameters.Add("$now", SqliteType.Text);
        var nowStr = now.ToString("O");

        foreach (var (mediaKind, tmdbId, action) in actions)
        {
            if (tmdbId <= 0) continue;
            var normKind = mediaKind.Trim().ToUpperInvariant();
            var normAction = action.Trim().ToUpperInvariant();

            delKind.Value = normKind;
            delTmdb.Value = tmdbId;
            deleteCmd.ExecuteNonQuery();

            inKind.Value = normKind;
            inTmdb.Value = tmdbId;
            inAct.Value = normAction;
            inNow.Value = nowStr;
            insertCmd.ExecuteNonQuery();
        }

        transaction.Commit();
        _tracker?.IncrementPersonal();
    }

    public void DeleteTraktPendingWatchlistByTmdb(IReadOnlyList<(string MediaKind, int TmdbId)> items)
    {
        if (items == null || items.Count == 0) return;
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        using var deleteCmd = Command(connection, transaction, "DELETE FROM trakt_pending_watchlist_actions WHERE media_kind = $kind AND tmdb_id = $tmdb;");
        var delKind = deleteCmd.Parameters.Add("$kind", SqliteType.Text);
        var delTmdb = deleteCmd.Parameters.Add("$tmdb", SqliteType.Integer);

        foreach (var (mediaKind, tmdbId) in items)
        {
            if (tmdbId <= 0) continue;
            delKind.Value = mediaKind.Trim().ToUpperInvariant();
            delTmdb.Value = tmdbId;
            deleteCmd.ExecuteNonQuery();
        }

        transaction.Commit();
        _tracker?.IncrementPersonal();
    }

    public IReadOnlyList<TraktPendingWatchlistAction> ListTraktPendingWatchlist()
    {
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, media_kind, tmdb_id, action, created_at FROM trakt_pending_watchlist_actions ORDER BY julianday(created_at) ASC, id ASC;";
        var list = new List<TraktPendingWatchlistAction>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new TraktPendingWatchlistAction(
                reader.GetInt32(0),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.GetString(3),
                MovieRepository.ParseTimestamp(reader.GetString(4))));
        }
        return list;
    }

    public void DeleteTraktPendingWatchlist(int actionId)
    {
        ValidateId(actionId, nameof(actionId));
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = Command(connection, null, "DELETE FROM trakt_pending_watchlist_actions WHERE id = $id;");
        command.Parameters.AddWithValue("$id", actionId);
        command.ExecuteNonQuery();
        _tracker?.IncrementPersonal();
    }

    public void ClearTraktPendingActions()
    {
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        // A-L4: all four queues clear atomically; a crash mid-way must not leave
        // a partially cleared queue that later syncs half an account switch.
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = Command(connection, transaction, "DELETE FROM trakt_pending_watched_actions; DELETE FROM trakt_pending_watchlist_actions; DELETE FROM trakt_pending_rating_actions; DELETE FROM custom_list_pending_actions;");
        command.ExecuteNonQuery();
        transaction.Commit();
        _tracker?.IncrementPersonal();
    }

    public void SetListLastSynced(int listId, DateTimeOffset syncedAt)
    {
        ValidateId(listId, nameof(listId));
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        // A-L3: never overwrite a PENDING_DELETE tombstone set during the sync;
        // the delete drain keys on that status.
        using var command = Command(connection, null, "UPDATE custom_lists SET last_synced_at = $synced, sync_status = 'SYNCED' WHERE id = $id AND is_deleted = 0 AND sync_status <> 'PENDING_DELETE';");
        command.Parameters.AddWithValue("$synced", syncedAt.ToString("O"));
        command.Parameters.AddWithValue("$id", listId);
        command.ExecuteNonQuery();
        _tracker?.IncrementPersonal();
    }

    private static void RecordPendingAddIfSynced(SqliteConnection connection, SqliteTransaction transaction, int listId, CustomListMediaKind kind, int mediaId, bool isMovie, DateTimeOffset now)
    {
        using var checkCmd = Command(connection, transaction, "SELECT trakt_list_id FROM custom_lists WHERE id = $id AND is_deleted = 0;");
        checkCmd.Parameters.AddWithValue("$id", listId);
        var traktId = checkCmd.ExecuteScalar();
        if (traktId == null || traktId == DBNull.Value) return;

        int? tmdbId = null;
        if (isMovie)
        {
            using var getTmdb = Command(connection, transaction, "SELECT external_id FROM movies WHERE id = $id AND lower(provider) = 'tmdb';");
            getTmdb.Parameters.AddWithValue("$id", mediaId);
            var ext = getTmdb.ExecuteScalar()?.ToString();
            if (int.TryParse(ext, out var val) && val > 0) tmdbId = val;
        }
        else
        {
            using var getTmdb = Command(connection, transaction, "SELECT external_id FROM tv_shows WHERE id = $id AND lower(provider) = 'tmdb';");
            getTmdb.Parameters.AddWithValue("$id", mediaId);
            var ext = getTmdb.ExecuteScalar()?.ToString();
            if (int.TryParse(ext, out var val) && val > 0) tmdbId = val;
        }

        if (tmdbId is int validTmdb && validTmdb > 0)
        {
            var (latestAction, _) = LatestPendingListAction(
                connection, transaction, listId,
                kind == CustomListMediaKind.Show ? "SHOW" : "MOVIE", validTmdb);
            if (string.Equals(latestAction, "ADD", StringComparison.Ordinal))
            {
                return;
            }

            using var queueCmd = Command(connection, transaction, """
                INSERT INTO custom_list_pending_actions (list_id, media_kind, tmdb_id, action_type, created_at)
                VALUES ($list, $kind, $tmdb, 'ADD', $now);
                """);
            queueCmd.Parameters.AddWithValue("$list", listId);
            queueCmd.Parameters.AddWithValue("$kind", kind == CustomListMediaKind.Show ? "SHOW" : "MOVIE");
            queueCmd.Parameters.AddWithValue("$tmdb", validTmdb);
            queueCmd.Parameters.AddWithValue("$now", NextPendingListActionCreatedAt(
                connection, transaction, listId,
                kind == CustomListMediaKind.Show ? "SHOW" : "MOVIE", validTmdb,
                now).ToString("O", CultureInfo.InvariantCulture));
            queueCmd.ExecuteNonQuery();
        }
    }

    private static void RecordPendingRemoveIfSynced(SqliteConnection connection, SqliteTransaction transaction, int listId, CustomListMediaKind kind, int mediaId, bool isMovie, DateTimeOffset now)
    {
        using var checkCmd = Command(connection, transaction, "SELECT trakt_list_id FROM custom_lists WHERE id = $id AND is_deleted = 0;");
        checkCmd.Parameters.AddWithValue("$id", listId);
        var traktId = checkCmd.ExecuteScalar();
        if (traktId == null || traktId == DBNull.Value) return;

        using var getMemberTmdb = Command(connection, transaction, """
            SELECT tmdb_id FROM custom_list_members
             WHERE list_id = $list AND media_kind = $kind AND (
                 ($isMovie = 1 AND movie_id = $mediaId) OR ($isMovie = 0 AND show_id = $mediaId)
             );
            """);
        getMemberTmdb.Parameters.AddWithValue("$list", listId);
        getMemberTmdb.Parameters.AddWithValue("$kind", kind == CustomListMediaKind.Show ? "SHOW" : "MOVIE");
        getMemberTmdb.Parameters.AddWithValue("$isMovie", isMovie ? 1 : 0);
        getMemberTmdb.Parameters.AddWithValue("$mediaId", mediaId);
        var tmdbObj = getMemberTmdb.ExecuteScalar();

        // Audit 2026-12-29 (M8): queueing a REMOVE for an item that is not a
        // member leaves a stale REMOVE that deletes a later re-add remotely.
        // No member row (by local id) and no tmdb identity => nothing to remove.
        var isMember = tmdbObj != null && tmdbObj != DBNull.Value;
        if (!isMember)
        {
            using var memberRow = Command(connection, transaction, """
                SELECT 1 FROM custom_list_members
                 WHERE list_id = $list AND media_kind = $kind AND (
                     ($isMovie = 1 AND movie_id = $mediaId) OR ($isMovie = 0 AND show_id = $mediaId)
                 );
                """);
            memberRow.Parameters.AddWithValue("$list", listId);
            memberRow.Parameters.AddWithValue("$kind", kind == CustomListMediaKind.Show ? "SHOW" : "MOVIE");
            memberRow.Parameters.AddWithValue("$isMovie", isMovie ? 1 : 0);
            memberRow.Parameters.AddWithValue("$mediaId", mediaId);
            isMember = memberRow.ExecuteScalar() is not null;
        }
        if (!isMember)
        {
            return;
        }

        if (tmdbObj == null || tmdbObj == DBNull.Value || Convert.ToInt32(tmdbObj) <= 0)
        {
            if (isMovie)
            {
                using var getTmdb = Command(connection, transaction, "SELECT external_id FROM movies WHERE id = $id AND lower(provider) = 'tmdb';");
                getTmdb.Parameters.AddWithValue("$id", mediaId);
                var ext = getTmdb.ExecuteScalar()?.ToString();
                if (int.TryParse(ext, out var val) && val > 0) tmdbObj = val;
            }
            else
            {
                using var getTmdb = Command(connection, transaction, "SELECT external_id FROM tv_shows WHERE id = $id AND lower(provider) = 'tmdb';");
                getTmdb.Parameters.AddWithValue("$id", mediaId);
                var ext = getTmdb.ExecuteScalar()?.ToString();
                if (int.TryParse(ext, out var val) && val > 0) tmdbObj = val;
            }
        }

        if (tmdbObj != null && tmdbObj != DBNull.Value && Convert.ToInt32(tmdbObj) is int tmdb && tmdb > 0)
        {
            using var queueCmd = Command(connection, transaction, """
                INSERT INTO custom_list_pending_actions (list_id, media_kind, tmdb_id, action_type, created_at)
                VALUES ($list, $kind, $tmdb, 'REMOVE', $now);
                """);
            queueCmd.Parameters.AddWithValue("$list", listId);
            queueCmd.Parameters.AddWithValue("$kind", kind == CustomListMediaKind.Show ? "SHOW" : "MOVIE");
            queueCmd.Parameters.AddWithValue("$tmdb", tmdb);
            queueCmd.Parameters.AddWithValue("$now", NextPendingListActionCreatedAt(
                connection, transaction, listId,
                kind == CustomListMediaKind.Show ? "SHOW" : "MOVIE", tmdb,
                now).ToString("O", CultureInfo.InvariantCulture));
            queueCmd.ExecuteNonQuery();
        }
    }

    private static string ValidateListName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("A custom list name is required.", nameof(name));
        return name.Trim();
    }

    /// <summary>
    /// Rejects a display name that another custom list already uses. Identity stays the stable id; this
    /// only keeps display names unambiguous. <paramref name="exceptListId" /> is the list being renamed
    /// (excluded) or null when creating.
    /// <para>
    /// The comparison is done in .NET with <see cref="StringComparison.OrdinalIgnoreCase" /> after trimming,
    /// not in SQL: SQLite's built-in lower()/upper() fold ASCII only, so two accented Latin names differing
    /// only in case (for example "Épica" and "épica") would slip past a SQL comparison. OrdinalIgnoreCase is
    /// culture-independent (no Turkish-I surprises) and folds the Unicode BMP case pairs this needs.
    /// </para>
    /// </summary>
    private static void RequireUniqueName(SqliteConnection connection, SqliteTransaction? transaction, string trimmedName, int? exceptListId)
    {
        using var command = Command(connection, transaction, "SELECT id, display_name FROM custom_lists WHERE is_deleted = 0;");
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (exceptListId is int except && reader.GetInt32(0) == except) continue;
            if (string.Equals(reader.GetString(1).Trim(), trimmedName, StringComparison.OrdinalIgnoreCase))
                throw new TBDMovies.Application.DuplicateCustomListNameException(trimmedName);
        }
    }

    private static void RequireShow(SqliteConnection connection, int showId, SqliteTransaction? transaction)
    {
        using var command = Command(connection, transaction, "SELECT 1 FROM tv_shows WHERE id = $show;");
        command.Parameters.AddWithValue("$show", showId);
        if (command.ExecuteScalar() is null) throw new KeyNotFoundException($"TV show {showId} was not found.");
    }

    private static void RequireCustomList(SqliteConnection connection, int listId, SqliteTransaction? transaction, bool allowDeleted = false)
    {
        var sql = allowDeleted
            ? "SELECT 1 FROM custom_lists WHERE id = $id;"
            : "SELECT 1 FROM custom_lists WHERE id = $id AND is_deleted = 0;";
        using var command = Command(connection, transaction, sql);
        command.Parameters.AddWithValue("$id", listId);
        if (command.ExecuteScalar() is null) throw new KeyNotFoundException($"Custom list {listId} was not found.");
    }

    /// <summary>
    /// The watch_events row snapshots every display fact of the episode at watch time. The
    /// WHERE hole selects one episode ("e.id = $episode") or every episode of a show
    /// ("s.id = $showId"); ids and timestamps are always parameters.
    /// </summary>
    private const string EpisodeWatchEventInsertSql = """
        INSERT INTO watch_events(
            media_kind, episode_id, watched_at, created_at, title_snapshot, show_title_snapshot,
            season_number_snapshot, episode_number_snapshot, year_snapshot,
            artwork_reference, backdrop_reference, poster_reference)
        SELECT 'EPISODE', e.id, $watched, $created, COALESCE(NULLIF(TRIM(e.title), ''), CAST(e.episode_number AS TEXT)),
               s.title, se.season_number, e.episode_number, s.year,
               e.still_path, s.backdrop_path, s.poster_path
          FROM tv_episodes e
          JOIN tv_seasons se ON se.id = e.season_id
          JOIN tv_shows s ON s.id = se.show_id
         WHERE {0};
        """;

    public WatchHistoryEntry AddEpisodeWatchEvent(int episodeId, DateTimeOffset watchedAt, DateTimeOffset createdAt)
    {
        ValidateId(episodeId, nameof(episodeId));
        // Audit 2026-12-29 (H1): mirror AddWatchEvent's guards. This path had
        // none: a historical Trakt-imported watch wiped the current Continue
        // Watching entry, future dates were stored, and double-fires appended
        // duplicate episode events.
        if (watchedAt > createdAt.AddMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(watchedAt), "Watch date cannot be in the future.");
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        var watchedIso = UtcIso(watchedAt);

        long? existingId;
        using (var duplicate = Command(connection, transaction, """
            SELECT id FROM watch_events
             WHERE media_kind = 'EPISODE' AND episode_id = $episode
               AND julianday(watched_at) = julianday($watched)
             ORDER BY id LIMIT 1;
            """))
        {
            duplicate.Parameters.AddWithValue("$episode", episodeId);
            duplicate.Parameters.AddWithValue("$watched", watchedIso);
            existingId = duplicate.ExecuteScalar() is long value ? value : null;
        }
        if (existingId.HasValue)
        {
            var existing = ReadHistory(connection, transaction, checked((int)existingId.Value)).Single();
            transaction.Commit();
            return existing;
        }

        bool isLatest;
        using (var later = Command(connection, transaction, """
            SELECT 1 FROM watch_events
             WHERE media_kind = 'EPISODE' AND episode_id = $episode
               AND julianday(watched_at) > julianday($watched)
             LIMIT 1;
            """))
        {
            later.Parameters.AddWithValue("$episode", episodeId);
            later.Parameters.AddWithValue("$watched", watchedIso);
            isLatest = later.ExecuteScalar() is null;
        }
        var applySideEffects = isLatest && watchedAt >= createdAt.AddDays(-1);

        using var command = Command(connection, transaction, string.Format(
            CultureInfo.InvariantCulture,
            EpisodeWatchEventInsertSql,
            "e.id = $episode"));
        command.Parameters.AddWithValue("$episode", episodeId);
        command.Parameters.AddWithValue("$watched", watchedIso);
        command.Parameters.AddWithValue("$created", UtcIso(createdAt));
        if (command.ExecuteNonQuery() != 1)
            throw new KeyNotFoundException($"Episode {episodeId} was not found.");
        using var idCommand = Command(connection, transaction, "SELECT last_insert_rowid();");
        var id = checked(Convert.ToInt32((long)(idCommand.ExecuteScalar() ?? throw new InvalidOperationException("Watch insert returned no ID."))));
        var entry = ReadHistory(connection, transaction, id).Single();
        if (applySideEffects)
        {
            using (var active = Command(connection, transaction, """
                DELETE FROM active_viewings
                 WHERE episode_id = $episode AND julianday(started_at) <= julianday($watched);
                """))
            {
                active.Parameters.AddWithValue("$episode", episodeId);
                active.Parameters.AddWithValue("$watched", watchedIso);
                active.ExecuteNonQuery();
            }
            ClearEpisodePlaybackProgress(connection, transaction, [episodeId], watchedIso);
        }
        transaction.Commit();
        _tracker?.IncrementPlayback();
        return entry;
    }

    // Clears resume points for the given episodes' files, only where the
    // progress predates the watch (audit 2026-12-29 M1).
    private static void ClearEpisodePlaybackProgress(
        SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlyList<int> episodeIds, string watchedIso)
    {
        const int chunkSize = 400;
        for (var offset = 0; offset < episodeIds.Count; offset += chunkSize)
        {
            var chunk = episodeIds.Skip(offset).Take(chunkSize).ToArray();
            var idList = string.Join(", ", chunk.Select((_, i) => $"$ep{i}"));
            using var progress = Command(connection, transaction, $"""
                DELETE FROM playback_progress
                 WHERE media_file_id IN (
                     SELECT media_file_id FROM episode_media_files WHERE episode_id IN ({idList}))
                   AND julianday(last_watched_at) <= julianday($watched);
                """);
            for (var i = 0; i < chunk.Length; i++)
                progress.Parameters.AddWithValue($"$ep{i}", chunk[i]);
            progress.Parameters.AddWithValue("$watched", watchedIso);
            progress.ExecuteNonQuery();
        }
    }

    // Deletes active viewings only for episodes actually inserted by a
    // mark-watched batch (audit 2026-12-29 H2), chunked for parameter limits.
    // Audit 2026-12-30 (A-S3): mirror the single-episode guard — a backdated
    // batch mark must not wipe a Continue Watching entry started after the
    // watch date.
    private static void DeleteActiveViewingsForEpisodes(
        SqliteConnection connection, SqliteTransaction transaction, IReadOnlyList<int> episodeIds,
        string watchedIso)
    {
        const int chunkSize = 400;
        for (var offset = 0; offset < episodeIds.Count; offset += chunkSize)
        {
            var chunk = episodeIds.Skip(offset).Take(chunkSize).ToArray();
            var idList = string.Join(", ", chunk.Select((_, i) => $"$ep{i}"));
            using var active = Command(connection, transaction,
                $"DELETE FROM active_viewings WHERE episode_id IN ({idList})" +
                " AND julianday(started_at) <= julianday($watched);");
            for (var i = 0; i < chunk.Length; i++)
                active.Parameters.AddWithValue($"$ep{i}", chunk[i]);
            active.Parameters.AddWithValue("$watched", watchedIso);
            active.ExecuteNonQuery();
        }
    }

    // Audit 2026-12-29 (H2): mark-watched must only touch aired episodes
    // (unknown air date counts as aired, mirroring EpisodeAirDate.IsUnaired),
    // and show-level marking skips Specials the user does not own — the same
    // eligibility the TV details page applies. Context-menu / Library bulk
    // mark-watched reach these methods directly, so the guard lives here.
    private const string AiredEpisodePredicate =
        "(e.air_date IS NULL OR date(e.air_date) IS NULL OR date(e.air_date) <= date($todayLocal))";

    public int AddShowWatchEvents(int showId, DateTimeOffset watchedAt, DateTimeOffset createdAt)
    {
        ValidateId(showId, nameof(showId));
        if (watchedAt > createdAt.AddMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(watchedAt), "Watch date cannot be in the future.");
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        RequireShow(connection, showId, transaction);
        var inserted = InsertEpisodeWatchEvents(connection, transaction,
            "s.id = $showId AND " + AiredEpisodePredicate +
            " AND (se.season_number <> 0 OR EXISTS (SELECT 1 FROM episode_media_files emf WHERE emf.episode_id = e.id))" +
            " AND NOT EXISTS (SELECT 1 FROM watch_events w WHERE w.media_kind = 'EPISODE' AND w.episode_id = e.id)",
            watchedAt, createdAt,
            ("$showId", showId));
        var watchedIso = UtcIso(watchedAt);
        var todayLocal = (watchedAt < createdAt ? watchedAt : createdAt)
            .ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        using (var active = Command(connection, transaction,
            "DELETE FROM active_viewings WHERE episode_id IN (" +
            " SELECT e.id FROM tv_episodes e" +
            " JOIN tv_seasons se ON se.id = e.season_id" +
            " JOIN tv_shows s ON s.id = se.show_id" +
            " WHERE s.id = $showId AND " + AiredEpisodePredicate +
            " AND (se.season_number <> 0 OR EXISTS (SELECT 1 FROM episode_media_files emf WHERE emf.episode_id = e.id))" +
            ") AND julianday(started_at) <= julianday($watched);"))
        {
            active.Parameters.AddWithValue("$showId", showId);
            active.Parameters.AddWithValue("$todayLocal", todayLocal);
            active.Parameters.AddWithValue("$watched", watchedIso);
            active.ExecuteNonQuery();
        }
        ClearEpisodePlaybackProgress(connection, transaction, inserted, watchedIso);
        transaction.Commit();
        if (inserted.Count > 0)
        {
            _tracker?.IncrementPlayback();
        }
        return inserted.Count;
    }

    public int AddSeasonWatchEvents(int showId, int seasonNumber, DateTimeOffset watchedAt, DateTimeOffset createdAt)
    {
        ValidateId(showId, nameof(showId));
        if (seasonNumber < 0) throw new ArgumentOutOfRangeException(nameof(seasonNumber));
        if (watchedAt > createdAt.AddMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(watchedAt), "Watch date cannot be in the future.");
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        RequireShow(connection, showId, transaction);
        var inserted = InsertEpisodeWatchEvents(connection, transaction,
            "s.id = $showId AND se.season_number = $seasonNumber AND " + AiredEpisodePredicate +
            " AND NOT EXISTS (SELECT 1 FROM watch_events w WHERE w.media_kind = 'EPISODE' AND w.episode_id = e.id)",
            watchedAt, createdAt,
            ("$showId", showId), ("$seasonNumber", seasonNumber));
        DeleteActiveViewingsForEpisodes(connection, transaction, inserted, UtcIso(watchedAt));
        ClearEpisodePlaybackProgress(connection, transaction, inserted, UtcIso(watchedAt));
        transaction.Commit();
        if (inserted.Count > 0)
        {
            _tracker?.IncrementPlayback();
        }
        return inserted.Count;
    }

    private static List<int> InsertEpisodeWatchEvents(
        SqliteConnection connection, SqliteTransaction transaction, string whereClause,
        DateTimeOffset watchedAt, DateTimeOffset createdAt,
        params (string Name, object Value)[] parameters)
    {
        using var command = Command(connection, transaction, string.Format(
            CultureInfo.InvariantCulture,
            EpisodeWatchEventInsertSql.TrimEnd().TrimEnd(';') + " RETURNING episode_id;",
            whereClause));
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        command.Parameters.AddWithValue("$watched", UtcIso(watchedAt));
        command.Parameters.AddWithValue("$created", UtcIso(createdAt));
        // A-S3: the aired cutoff follows the watch date, not the insert
        // date — a backdated mark must not insert episodes that aired after
        // the claimed watch. min() keeps the future-watch tolerance
        // (watchedAt up to 5 min past createdAt) from moving the cutoff.
        command.Parameters.AddWithValue("$todayLocal",
            (watchedAt < createdAt ? watchedAt : createdAt)
                .ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        var inserted = new List<int>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            inserted.Add(reader.GetInt32(0));
        return inserted;
    }

    public IReadOnlyList<int> AddEpisodeWatchEventsIfUnwatched(
        IReadOnlyCollection<int> episodeIds, DateTimeOffset watchedAt, DateTimeOffset createdAt)
    {
        ArgumentNullException.ThrowIfNull(episodeIds);
        if (watchedAt > createdAt.AddMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(watchedAt), "Watch date cannot be in the future.");
        var distinctIds = episodeIds.Distinct().ToArray();
        foreach (var episodeId in distinctIds)
            ValidateId(episodeId, nameof(episodeIds));
        if (distinctIds.Length == 0)
            return Array.Empty<int>();

        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);

        // Audit 2026-12-29 (M9): chunk the id lists — one $idN parameter per
        // episode with no bound throws past SQLite's variable limit on
        // long-running shows. All chunks share the transaction, preserving
        // the all-or-nothing contract.
        const int chunkSize = 400;

        // Atomicity: a stale target (episode deleted since the snapshot) fails the whole
        // batch with nothing inserted, instead of silently marking a partial catch-up.
        var found = 0;
        for (var offset = 0; offset < distinctIds.Length; offset += chunkSize)
        {
            var chunk = distinctIds.Skip(offset).Take(chunkSize).ToArray();
            var idList = string.Join(", ", chunk.Select((_, i) => $"$id{i}"));
            using var exists = Command(connection, transaction,
                $"SELECT COUNT(*) FROM tv_episodes WHERE id IN ({idList});");
            for (var i = 0; i < chunk.Length; i++)
                exists.Parameters.AddWithValue($"$id{i}", chunk[i]);
            found += Convert.ToInt32(exists.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
        if (found != distinctIds.Length)
            throw new KeyNotFoundException(
                $"Catch-up batch references {distinctIds.Length - found} unknown episode(s); nothing was marked.");

        // Idempotent: episodes that already have any watch event are skipped (NOT EXISTS,
        // same guard as AddShowWatchEvents), so a double-click or stale snapshot cannot
        // duplicate events. RETURNING reports exactly what was inserted.
        var inserted = new List<int>();
        for (var offset = 0; offset < distinctIds.Length; offset += chunkSize)
        {
            var chunk = distinctIds.Skip(offset).Take(chunkSize).ToArray();
            var idList = string.Join(", ", chunk.Select((_, i) => $"$id{i}"));
            // Review S2: same aired cutoff as the show/season batch paths
            // (keyed on min(watchedAt, createdAt), A-S3) — an explicit-id
            // catch-up from a stale snapshot must not insert pre-air watch
            // events. Unaired ids are skipped, not inserted/returned.
            using var insert = Command(connection, transaction, string.Format(
                CultureInfo.InvariantCulture,
                EpisodeWatchEventInsertSql.TrimEnd().TrimEnd(';')
                    + " AND NOT EXISTS (SELECT 1 FROM watch_events w WHERE w.media_kind = 'EPISODE' AND w.episode_id = e.id)"
                    + " RETURNING episode_id;",
                $"e.id IN ({idList}) AND " + AiredEpisodePredicate));
            for (var i = 0; i < chunk.Length; i++)
                insert.Parameters.AddWithValue($"$id{i}", chunk[i]);
            insert.Parameters.AddWithValue("$watched", UtcIso(watchedAt));
            insert.Parameters.AddWithValue("$created", UtcIso(createdAt));
            insert.Parameters.AddWithValue("$todayLocal",
                (watchedAt < createdAt ? watchedAt : createdAt)
                    .ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            using var reader = insert.ExecuteReader();
            while (reader.Read())
                inserted.Add(reader.GetInt32(0));
        }

        DeleteActiveViewingsForEpisodes(connection, transaction, inserted, UtcIso(watchedAt));
        ClearEpisodePlaybackProgress(connection, transaction, inserted, UtcIso(watchedAt));

        transaction.Commit();
        if (inserted.Count > 0)
            _tracker?.IncrementPlayback();
        return inserted;
    }

    public IReadOnlyDictionary<int, int> GetEpisodeRuntimeMinutes()
    {
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, runtime_minutes FROM tv_episodes
             WHERE runtime_minutes IS NOT NULL AND runtime_minutes > 0;
            """;
        var runtimes = new Dictionary<int, int>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            runtimes[reader.GetInt32(0)] = reader.GetInt32(1);
        return runtimes;
    }

    public int DeleteSeasonWatchEvents(int showId, int seasonNumber)
    {
        ValidateId(showId, nameof(showId));
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = Command(connection, transaction, """
            DELETE FROM watch_events
             WHERE media_kind = 'EPISODE'
               AND episode_id IN (
                   SELECT e.id FROM tv_episodes e
                     JOIN tv_seasons se ON se.id = e.season_id
                    WHERE se.show_id = $showId AND se.season_number = $seasonNumber
               );
            """);
        command.Parameters.AddWithValue("$showId", showId);
        command.Parameters.AddWithValue("$seasonNumber", seasonNumber);
        var removed = command.ExecuteNonQuery();

        using (var active = Command(connection, transaction, """
            DELETE FROM active_viewings
             WHERE episode_id IN (
                 SELECT e.id FROM tv_episodes e
                   JOIN tv_seasons se ON se.id = e.season_id
                  WHERE se.show_id = $showId AND se.season_number = $seasonNumber
             );
            """))
        {
            active.Parameters.AddWithValue("$showId", showId);
            active.Parameters.AddWithValue("$seasonNumber", seasonNumber);
            active.ExecuteNonQuery();
        }

        transaction.Commit();
        if (removed > 0)
        {
            _tracker?.IncrementPlayback();
        }
        return removed;
    }

    public int DeleteEpisodeWatchEvents(int episodeId)
    {
        ValidateId(episodeId, nameof(episodeId));
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = Command(connection, transaction, """
            DELETE FROM watch_events
             WHERE media_kind = 'EPISODE' AND episode_id = $episode;
            """);
        command.Parameters.AddWithValue("$episode", episodeId);
        var removed = command.ExecuteNonQuery();
        using (var active = Command(connection, transaction, "DELETE FROM active_viewings WHERE episode_id = $episode;"))
        {
            active.Parameters.AddWithValue("$episode", episodeId);
            active.ExecuteNonQuery();
        }
        transaction.Commit();
        _tracker?.IncrementPlayback();
        return removed;
    }

    public int ClearWatchHistory()
    {
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        using var active = Command(connection, transaction, "DELETE FROM active_viewings;");
        active.ExecuteNonQuery();
        using var command = Command(connection, transaction, "DELETE FROM watch_events;");
        var removed = command.ExecuteNonQuery();
        transaction.Commit();
        _tracker?.IncrementPlayback();
        return removed;
    }

    public IReadOnlyList<WatchHistoryEntry> ListRecent(int limit = 50, int offset = 0)
    {
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit));
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = Command(connection, null, """
            SELECT id FROM watch_events
             ORDER BY julianday(watched_at) DESC, id DESC
             LIMIT $limit OFFSET $offset;
            """);
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$offset", offset);
        var ids = new List<int>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) ids.Add(reader.GetInt32(0));
        return ReadHistoryBatch(connection, null, ids);
    }

    public IReadOnlyList<WatchHistoryEntry> ListRecentlyWatchedMedia(int limit = 50, int offset = 0)
    {
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit));
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        using var connection = SqliteConnections.Open(_connectionString);
        // Collapse the raw event stream to one row per logical medium for the Home "Recently watched"
        // read: a movie by movie_id, a TV *show* by its parent show_id (an episode's identity resolves
        // up through its season to the series - watching any episode of a show shares one card), keeping
        // the newest event of each group and ordering by that event. Episodes orphaned by a deleted show
        // (episode_id / show_id nulled) have no shared identity, so each falls into its own group keyed by
        // event id and stays distinct. Grouping happens before the limit, so N asks for N distinct media.
        using var command = Command(connection, null, """
            SELECT id FROM (
                SELECT w.id, w.watched_at,
                       ROW_NUMBER() OVER (
                           PARTITION BY
                               CASE
                                   WHEN w.media_kind = 'MOVIE' AND w.movie_id IS NOT NULL THEN 'M:' || w.movie_id
                                   WHEN w.media_kind = 'EPISODE' AND se.show_id IS NOT NULL THEN 'S:' || se.show_id
                                   ELSE 'X:' || w.id
                               END
                           ORDER BY julianday(w.watched_at) DESC, w.id DESC
                       ) AS group_rank
                  FROM watch_events w
                  LEFT JOIN tv_episodes e ON e.id = w.episode_id
                  LEFT JOIN tv_seasons se ON se.id = e.season_id
            ) ranked
             WHERE group_rank = 1
             ORDER BY julianday(watched_at) DESC, id DESC
             LIMIT $limit OFFSET $offset;
            """);
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$offset", offset);
        var ids = new List<int>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) ids.Add(reader.GetInt32(0));
        return ReadHistoryBatch(connection, null, ids);
    }

    public IReadOnlySet<int> GetWatchedEpisodeIds(int showId)
    {
        ValidateId(showId, nameof(showId));
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = Command(connection, null, """
            SELECT DISTINCT w.episode_id
              FROM watch_events w
              JOIN tv_episodes e ON e.id = w.episode_id
              JOIN tv_seasons se ON se.id = e.season_id
             WHERE w.media_kind = 'EPISODE' AND se.show_id = $show AND w.episode_id IS NOT NULL;
            """);
        command.Parameters.AddWithValue("$show", showId);
        var ids = new HashSet<int>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) ids.Add(reader.GetInt32(0));
        return ids;
    }

    public IReadOnlySet<int> ListWatchedMovieIds()
    {
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = Command(connection, null, "SELECT DISTINCT movie_id FROM watch_events WHERE media_kind = 'MOVIE' AND movie_id IS NOT NULL;");
        var ids = new HashSet<int>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) ids.Add(reader.GetInt32(0));
        return ids;
    }

    public bool IsMovieWatched(int movieId)
    {
        if (movieId <= 0) return false;
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = Command(connection, null,
            "SELECT EXISTS(SELECT 1 FROM watch_events WHERE movie_id = $movieId LIMIT 1);");
        command.Parameters.AddWithValue("$movieId", movieId);
        return Convert.ToInt64(command.ExecuteScalar()) != 0;
    }

    public IReadOnlySet<int> GetWatchedShowIds()
    {
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = Command(connection, null, """
            SELECT DISTINCT se.show_id
              FROM watch_events w
              JOIN tv_episodes e ON e.id = w.episode_id
              JOIN tv_seasons se ON se.id = e.season_id
             WHERE w.media_kind = 'EPISODE' AND se.show_id IS NOT NULL;
            """);
        var ids = new HashSet<int>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) ids.Add(reader.GetInt32(0));
        return ids;
    }

    public IReadOnlyDictionary<int, int> GetWatchedEpisodeCountsByShow()
    {
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = Command(connection, null, """
            SELECT se.show_id, COUNT(DISTINCT e.id)
              FROM watch_events w
              JOIN tv_episodes e ON e.id = w.episode_id
              JOIN tv_seasons se ON se.id = e.season_id
             WHERE w.media_kind = 'EPISODE' AND se.show_id IS NOT NULL
             GROUP BY se.show_id;
            """);
        var counts = new Dictionary<int, int>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) counts[reader.GetInt32(0)] = reader.GetInt32(1);
        return counts;
    }

    private static IReadOnlyList<WatchHistoryEntry> ReadHistoryBatch(SqliteConnection connection, SqliteTransaction? transaction, IReadOnlyList<int> eventIds)
    {
        if (eventIds.Count == 0) return Array.Empty<WatchHistoryEntry>();
        if (eventIds.Count == 1) return ReadHistory(connection, transaction, eventIds[0]);

        var result = new List<WatchHistoryEntry>(eventIds.Count);
        const int ChunkSize = 400;
        for (var offset = 0; offset < eventIds.Count; offset += ChunkSize)
        {
            var count = Math.Min(ChunkSize, eventIds.Count - offset);
            var paramNames = new string[count];
            for (var i = 0; i < count; i++) paramNames[i] = $"$eid{i}";
            var inClause = string.Join(", ", paramNames);

            using var command = Command(connection, transaction, $"""
                SELECT w.id, w.media_kind, w.movie_id, w.episode_id, w.title_snapshot, w.year_snapshot,
                       w.show_title_snapshot, w.season_number_snapshot, w.episode_number_snapshot,
                       w.artwork_reference, w.backdrop_reference, w.poster_reference,
                       w.watched_at, w.created_at,
                       CASE WHEN w.media_kind = 'MOVIE' THEN
                            CASE WHEN m.id IS NOT NULL AND EXISTS (SELECT 1 FROM media_files mf WHERE mf.movie_id = m.id AND mf.status = 'PRESENT') THEN 1 ELSE 0 END
                            ELSE CASE WHEN e.id IS NOT NULL AND EXISTS (
                                SELECT 1 FROM episode_media_files emf JOIN media_files mf ON mf.id = emf.media_file_id
                                 WHERE emf.episode_id = e.id AND mf.status = 'PRESENT') THEN 1 ELSE 0 END END AS available,
                       COALESCE(NULLIF(m.custom_display_title, ''), m.title, w.title_snapshot), COALESCE(m.year, w.year_snapshot),
                       se.show_id,
                       COALESCE(NULLIF(s.custom_display_title, ''), s.title, w.show_title_snapshot), COALESCE(e.episode_number, w.episode_number_snapshot),
                       COALESCE(w.artwork_reference, e.still_path, m.backdrop_path),
                       COALESCE(w.backdrop_reference, s.backdrop_path),
                       COALESCE(w.poster_reference, m.poster_path, s.poster_path)
                  FROM watch_events w
                  LEFT JOIN movies m ON m.id = w.movie_id
                  LEFT JOIN tv_episodes e ON e.id = w.episode_id
                  LEFT JOIN tv_seasons se ON se.id = e.season_id
                  LEFT JOIN tv_shows s ON s.id = se.show_id
                 WHERE w.id IN ({inClause})
                 ORDER BY julianday(w.watched_at) DESC, w.id DESC;
                """);
            for (var i = 0; i < count; i++) command.Parameters.AddWithValue(paramNames[i], eventIds[offset + i]);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                result.Add(MapWatchHistoryEntry(reader));
            }
        }
        return result;
    }

    private static IReadOnlyList<WatchHistoryEntry> ReadHistory(SqliteConnection connection, SqliteTransaction? transaction, int? eventId = null)
    {
        using var command = Command(connection, transaction, """
            SELECT w.id, w.media_kind, w.movie_id, w.episode_id, w.title_snapshot, w.year_snapshot,
                   w.show_title_snapshot, w.season_number_snapshot, w.episode_number_snapshot,
                   w.artwork_reference, w.backdrop_reference, w.poster_reference,
                   w.watched_at, w.created_at,
                   CASE WHEN w.media_kind = 'MOVIE' THEN
                        CASE WHEN m.id IS NOT NULL AND EXISTS (SELECT 1 FROM media_files mf WHERE mf.movie_id = m.id AND mf.status = 'PRESENT') THEN 1 ELSE 0 END
                        ELSE CASE WHEN e.id IS NOT NULL AND EXISTS (
                            SELECT 1 FROM episode_media_files emf JOIN media_files mf ON mf.id = emf.media_file_id
                             WHERE emf.episode_id = e.id AND mf.status = 'PRESENT') THEN 1 ELSE 0 END END AS available,
                   COALESCE(NULLIF(m.custom_display_title, ''), m.title, w.title_snapshot), COALESCE(m.year, w.year_snapshot),
                   se.show_id,
                   COALESCE(NULLIF(s.custom_display_title, ''), s.title, w.show_title_snapshot), COALESCE(e.episode_number, w.episode_number_snapshot),
                   COALESCE(w.artwork_reference, e.still_path, m.backdrop_path),
                   COALESCE(w.backdrop_reference, s.backdrop_path),
                   COALESCE(w.poster_reference, m.poster_path, s.poster_path)
              FROM watch_events w
              LEFT JOIN movies m ON m.id = w.movie_id
              LEFT JOIN tv_episodes e ON e.id = w.episode_id
              LEFT JOIN tv_seasons se ON se.id = e.season_id
              LEFT JOIN tv_shows s ON s.id = se.show_id
             WHERE ($event IS NULL OR w.id = $event)
             ORDER BY julianday(w.watched_at) DESC, w.id DESC;
            """);
        command.Parameters.AddWithValue("$event", eventId is null ? DBNull.Value : eventId.Value);
        var result = new List<WatchHistoryEntry>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(MapWatchHistoryEntry(reader));
        }
        return result;
    }

    private static WatchHistoryEntry MapWatchHistoryEntry(SqliteDataReader reader) =>
        new(
            reader.GetInt32(0),
            reader.GetString(1) == "MOVIE" ? WatchEventMediaKind.Movie : WatchEventMediaKind.Episode,
            reader.IsDBNull(2) ? null : reader.GetInt32(2),
            reader.IsDBNull(3) ? null : reader.GetInt32(3),
            reader.IsDBNull(17) ? null : reader.GetInt32(17),
            reader.GetString(15),
            reader.IsDBNull(16) ? null : reader.GetInt32(16),
            reader.IsDBNull(18) ? null : reader.GetString(18),
            reader.IsDBNull(7) ? null : reader.GetInt32(7),
            reader.IsDBNull(19) ? null : reader.GetInt32(19),
            reader.IsDBNull(20) ? null : reader.GetString(20),
            reader.IsDBNull(21) ? null : reader.GetString(21),
            reader.IsDBNull(22) ? null : reader.GetString(22),
            MovieRepository.ParseTimestamp(reader.GetString(12)),
            MovieRepository.ParseTimestamp(reader.GetString(13)),
            reader.GetInt32(14) != 0);

    private static PersonalMovieState ReadState(SqliteConnection connection, int movieId, SqliteTransaction? transaction)
    {
        using var command = Command(connection, transaction, """
            SELECT ps.preference, ps.watchlist_added_at, ps.created_at, ps.updated_at,
                   COUNT(we.id),
                   (SELECT recent.watched_at FROM watch_events recent
                     WHERE recent.movie_id = m.id
                     ORDER BY julianday(recent.watched_at) DESC, recent.id DESC LIMIT 1)
              FROM movies m
              LEFT JOIN movie_personal_state ps ON ps.movie_id = m.id
              LEFT JOIN watch_events we ON we.movie_id = m.id
             WHERE m.id = $movie
             GROUP BY m.id, ps.preference, ps.watchlist_added_at, ps.created_at, ps.updated_at;
            """);
        command.Parameters.AddWithValue("$movie", movieId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new KeyNotFoundException($"Movie {movieId} was not found.");
        return new PersonalMovieState(
            movieId,
            reader.IsDBNull(0) ? PersonalPreference.NoOpinion : ParsePreference(reader.GetString(0)),
            reader.IsDBNull(1) ? null : MovieRepository.ParseTimestamp(reader.GetString(1)),
            reader.GetInt32(4),
            reader.IsDBNull(5) ? null : MovieRepository.ParseTimestamp(reader.GetString(5)),
            reader.IsDBNull(2) ? null : MovieRepository.ParseTimestamp(reader.GetString(2)),
            reader.IsDBNull(3) ? null : MovieRepository.ParseTimestamp(reader.GetString(3)));
    }

    private static IReadOnlyList<WatchEvent> ReadEvents(SqliteConnection connection, int movieId, SqliteTransaction? transaction)
    {
        using var command = Command(connection, transaction,
            "SELECT id, movie_id, watched_at, created_at FROM watch_events WHERE movie_id = $movie ORDER BY julianday(watched_at), id;");
        command.Parameters.AddWithValue("$movie", movieId);
        var result = new List<WatchEvent>();
        using var reader = command.ExecuteReader();
        var first = true;
        while (reader.Read())
        {
            result.Add(new WatchEvent(
                reader.GetInt32(0), reader.GetInt32(1), MovieRepository.ParseTimestamp(reader.GetString(2)),
                !first, MovieRepository.ParseTimestamp(reader.GetString(3))));
            first = false;
        }
        return result;
    }

    private static void RequireMovie(SqliteConnection connection, int movieId, SqliteTransaction? transaction)
    {
        using var command = Command(connection, transaction, "SELECT 1 FROM movies WHERE id = $movie;");
        command.Parameters.AddWithValue("$movie", movieId);
        if (command.ExecuteScalar() is null) throw new KeyNotFoundException($"Movie {movieId} was not found.");
    }

    private static PersonalPreference ParsePreference(string value) => value switch
    {
        "NO_OPINION" => PersonalPreference.NoOpinion,
        "LIKED" => PersonalPreference.Liked,
        "BLACKLISTED" => PersonalPreference.Blacklisted,
        _ => throw new InvalidDataException($"Unknown personal preference '{value}'.")
    };

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    public int? GetPersonalRating(string mediaKind, int mediaId)
    {
        if (mediaId <= 0 || string.IsNullOrWhiteSpace(mediaKind)) return null;
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = Command(connection, null,
            "SELECT rating FROM personal_ratings WHERE media_kind = $kind AND media_id = $id;");
        command.Parameters.AddWithValue("$kind", mediaKind.Trim().ToUpperInvariant());
        command.Parameters.AddWithValue("$id", mediaId);
        var scalar = command.ExecuteScalar();
        return scalar is null || scalar is DBNull ? null : Convert.ToInt32(scalar, CultureInfo.InvariantCulture);
    }

    public IReadOnlyDictionary<int, int> GetPersonalRatingsByKind(string mediaKind)
    {
        var result = new Dictionary<int, int>();
        if (string.IsNullOrWhiteSpace(mediaKind)) return result;
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = Command(connection, null,
            "SELECT media_id, rating FROM personal_ratings WHERE media_kind = $kind;");
        command.Parameters.AddWithValue("$kind", mediaKind.Trim().ToUpperInvariant());
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result[reader.GetInt32(0)] = reader.GetInt32(1);
        }
        return result;
    }

    public IReadOnlyDictionary<int, (int Rating, DateTimeOffset RatedAt)> GetPersonalRatingEntriesByKind(string mediaKind)
    {
        var result = new Dictionary<int, (int Rating, DateTimeOffset RatedAt)>();
        if (string.IsNullOrWhiteSpace(mediaKind)) return result;
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = Command(connection, null,
            "SELECT media_id, rating, rated_at FROM personal_ratings WHERE media_kind = $kind;");
        command.Parameters.AddWithValue("$kind", mediaKind.Trim().ToUpperInvariant());
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var ratedAt = DateTimeOffset.TryParse(reader.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : DateTimeOffset.MinValue;
            result[reader.GetInt32(0)] = (reader.GetInt32(1), ratedAt);
        }
        return result;
    }

    public void SetPersonalRating(string mediaKind, int mediaId, int rating, DateTimeOffset now)
    {
        ValidateId(mediaId, nameof(mediaId));
        if (rating is < 1 or > 10) throw new ArgumentOutOfRangeException(nameof(rating));
        var normKind = mediaKind.Trim().ToUpperInvariant();
        var nowStr = now.ToString("O");

        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = Command(connection, null, """
            INSERT INTO personal_ratings (media_kind, media_id, rating, rated_at, updated_at)
            VALUES ($kind, $id, $rating, $now, $now)
            ON CONFLICT(media_kind, media_id) DO UPDATE SET
                rating = excluded.rating,
                rated_at = excluded.rated_at,
                updated_at = excluded.updated_at;
            """);
        command.Parameters.AddWithValue("$kind", normKind);
        command.Parameters.AddWithValue("$id", mediaId);
        command.Parameters.AddWithValue("$rating", rating);
        command.Parameters.AddWithValue("$now", nowStr);
        command.ExecuteNonQuery();
        _tracker?.IncrementPersonal();
    }

    public void ClearPersonalRating(string mediaKind, int mediaId)
    {
        ValidateId(mediaId, nameof(mediaId));
        var normKind = mediaKind.Trim().ToUpperInvariant();
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = Command(connection, null,
            "DELETE FROM personal_ratings WHERE media_kind = $kind AND media_id = $id;");
        command.Parameters.AddWithValue("$kind", normKind);
        command.Parameters.AddWithValue("$id", mediaId);
        command.ExecuteNonQuery();
        _tracker?.IncrementPersonal();
    }

    public void EnqueueTraktPendingRating(
        string mediaKind,
        int tmdbId,
        int? seasonNumber,
        int? episodeNumber,
        int? rating,
        DateTimeOffset ratedAt,
        DateTimeOffset now)
    {
        if (tmdbId <= 0) return;
        if (rating.HasValue && rating.Value is < 1 or > 10)
            throw new ArgumentOutOfRangeException(nameof(rating));
        var normKind = mediaKind.Trim().ToUpperInvariant();

        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);

        using (var del = Command(connection, transaction, """
            DELETE FROM trakt_pending_rating_actions
             WHERE media_kind = $kind
               AND tmdb_id = $tmdb
               AND COALESCE(season_number, -1) = COALESCE($season, -1)
               AND COALESCE(episode_number, -1) = COALESCE($episode, -1);
            """))
        {
            del.Parameters.AddWithValue("$kind", normKind);
            del.Parameters.AddWithValue("$tmdb", tmdbId);
            del.Parameters.AddWithValue("$season", (object?)seasonNumber ?? DBNull.Value);
            del.Parameters.AddWithValue("$episode", (object?)episodeNumber ?? DBNull.Value);
            del.ExecuteNonQuery();
        }

        using (var ins = Command(connection, transaction, """
            INSERT INTO trakt_pending_rating_actions
                (media_kind, tmdb_id, season_number, episode_number, rating, rated_at, created_at)
            VALUES ($kind, $tmdb, $season, $episode, $rating, $ratedAt, $now);
            """))
        {
            ins.Parameters.AddWithValue("$kind", normKind);
            ins.Parameters.AddWithValue("$tmdb", tmdbId);
            ins.Parameters.AddWithValue("$season", (object?)seasonNumber ?? DBNull.Value);
            ins.Parameters.AddWithValue("$episode", (object?)episodeNumber ?? DBNull.Value);
            ins.Parameters.AddWithValue("$rating", (object?)rating ?? DBNull.Value);
            ins.Parameters.AddWithValue("$ratedAt", ratedAt.ToString("O"));
            ins.Parameters.AddWithValue("$now", now.ToString("O"));
            ins.ExecuteNonQuery();
        }

        transaction.Commit();
        _tracker?.IncrementPersonal();
    }

    public IReadOnlyList<TraktPendingRatingAction> ListTraktPendingRatings()
    {
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = Command(connection, null, """
            SELECT id, media_kind, tmdb_id, season_number, episode_number, rating, rated_at, created_at
              FROM trakt_pending_rating_actions
             ORDER BY created_at ASC, id ASC;
            """);
        var list = new List<TraktPendingRatingAction>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new TraktPendingRatingAction(
                reader.GetInt32(0),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.IsDBNull(3) ? null : reader.GetInt32(3),
                reader.IsDBNull(4) ? null : reader.GetInt32(4),
                reader.IsDBNull(5) ? null : reader.GetInt32(5),
                MovieRepository.ParseTimestamp(reader.GetString(6)),
                MovieRepository.ParseTimestamp(reader.GetString(7))));
        }
        return list;
    }

    public void DeleteTraktPendingRating(int actionId)
    {
        ValidateId(actionId, nameof(actionId));
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = Command(connection, null, "DELETE FROM trakt_pending_rating_actions WHERE id = $id;");
        command.Parameters.AddWithValue("$id", actionId);
        command.ExecuteNonQuery();
        _tracker?.IncrementPersonal();
    }

    public LibraryStatistics GetLibraryStatistics(TimeZoneInfo? timeZone = null, DateTimeOffset? now = null)
    {
        // Monthly activity and streaks are local-calendar concepts (matching
        // the diary and scoped stats); stored watched_at values are UTC
        // instants, so bucket after converting into the zone. Injectable
        // zone/now for boundary tests; defaults are the local zone / UTC now.
        var zone = timeZone ?? TimeZoneInfo.Local;
        var localNow = TimeZoneInfo.ConvertTime(now ?? DateTimeOffset.UtcNow, zone);

        using var connection = SqliteConnections.Open(_connectionString);

        int totalMovies = 0, localMovies = 0;
        using (var cmd = Command(connection, null, "SELECT COUNT(*), COALESCE(SUM(CASE WHEN is_cloud_only = 0 THEN 1 ELSE 0 END), 0) FROM movies;"))
        using (var r = cmd.ExecuteReader())
        {
            if (r.Read())
            {
                totalMovies = r.GetInt32(0);
                localMovies = r.GetInt32(1);
            }
        }

        int totalShows = 0, localShows = 0;
        using (var cmd = Command(connection, null, "SELECT COUNT(*), COALESCE(SUM(CASE WHEN is_cloud_only = 0 THEN 1 ELSE 0 END), 0) FROM tv_shows;"))
        using (var r = cmd.ExecuteReader())
        {
            if (r.Read())
            {
                totalShows = r.GetInt32(0);
                localShows = r.GetInt32(1);
            }
        }

        int totalEpisodes = 0;
        using (var cmd = Command(connection, null, "SELECT COUNT(*) FROM tv_episodes e JOIN tv_seasons se ON se.id = e.season_id WHERE se.season_number > 0;"))
        {
            totalEpisodes = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        int watchedMovies = 0, watchedEpisodes = 0;
        using (var cmd = Command(connection, null, """
            SELECT COUNT(DISTINCT CASE WHEN media_kind = 'MOVIE' THEN movie_id END),
                   COUNT(DISTINCT CASE WHEN media_kind = 'EPISODE' THEN episode_id END)
              FROM watch_events;
            """))
        using (var r = cmd.ExecuteReader())
        {
            if (r.Read())
            {
                watchedMovies = r.GetInt32(0);
                watchedEpisodes = r.GetInt32(1);
            }
        }

        long totalWatchMinutes = 0;
        using (var cmd = Command(connection, null, """
            SELECT COALESCE(SUM(
                CASE WHEN w.media_kind = 'MOVIE' THEN COALESCE(m.runtime_minutes, 0)
                     WHEN w.media_kind = 'EPISODE' THEN COALESCE(e.runtime_minutes, 0)
                     ELSE 0 END), 0)
              FROM watch_events w
              LEFT JOIN movies m ON m.id = w.movie_id
              LEFT JOIN tv_episodes e ON e.id = w.episode_id;
            """))
        {
            totalWatchMinutes = Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        int totalFavorites = 0, totalWatchlist = 0;
        using (var cmd = Command(connection, null, """
            SELECT
                (SELECT COUNT(*) FROM movie_personal_state WHERE preference = 'LIKED') +
                (SELECT COUNT(*) FROM tv_show_personal_state WHERE is_favorite = 1),
                (SELECT COUNT(*) FROM movie_personal_state WHERE watchlist_added_at IS NOT NULL) +
                (SELECT COUNT(*) FROM tv_show_personal_state WHERE watch_later_added_at IS NOT NULL);
            """))
        using (var r = cmd.ExecuteReader())
        {
            if (r.Read())
            {
                totalFavorites = r.GetInt32(0);
                totalWatchlist = r.GetInt32(1);
            }
        }

        int totalRatings = 0;
        double averageRating = 0;
        using (var cmd = Command(connection, null, "SELECT COUNT(*), COALESCE(AVG(CAST(rating AS REAL)), 0) FROM personal_ratings;"))
        using (var r = cmd.ExecuteReader())
        {
            if (r.Read())
            {
                totalRatings = r.GetInt32(0);
                averageRating = totalRatings > 0 ? Math.Round(r.GetDouble(1), 1) : 0;
            }
        }

        var genreCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = Command(connection, null, """
            SELECT genres FROM movies WHERE genres IS NOT NULL AND TRIM(genres) != ''
            UNION ALL
            SELECT genres FROM tv_shows WHERE genres IS NOT NULL AND TRIM(genres) != '';
            """))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                AccumulateGenres(r.GetString(0), genreCounts);
            }
        }

        var topGenrePairs = genreCounts
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Take(6)
            .ToList();
        var maxGenreCount = topGenrePairs.Count > 0 ? topGenrePairs[0].Value : 1;
        var topGenres = topGenrePairs
            .Select(kv => new GenreStatItem(kv.Key, kv.Value, Math.Round(kv.Value * 100.0 / maxGenreCount, 1)))
            .ToArray();

        // One watched_at scan feeds both the monthly buckets and the streak
        // days. Unparseable rows are skipped (they used to bucket by their
        // raw substr prefix / date prefix regardless of validity).
        var monthCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var streakDays = new SortedSet<DateOnly>();
        using (var cmd = Command(connection, null, """
            SELECT watched_at
              FROM watch_events
             WHERE watched_at IS NOT NULL AND TRIM(watched_at) != '';
            """))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                if (!DateTimeOffset.TryParse(
                        r.GetString(0), CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind, out var watchedAt))
                {
                    continue;
                }

                var local = TimeZoneInfo.ConvertTime(watchedAt, zone);
                var ym = $"{local.Year:D4}-{local.Month:D2}";
                monthCounts[ym] = monthCounts.GetValueOrDefault(ym) + 1;
                streakDays.Add(DateOnly.FromDateTime(local.DateTime));
            }
        }

        var currentMonthStart = new DateTime(localNow.Year, localNow.Month, 1, 0, 0, 0, DateTimeKind.Unspecified);
        var rawMonths = new List<(int Year, int Month, int Count)>(6);
        for (var i = 5; i >= 0; i--)
        {
            var dt = currentMonthStart.AddMonths(-i);
            var key = $"{dt.Year:D4}-{dt.Month:D2}";
            monthCounts.TryGetValue(key, out var c);
            rawMonths.Add((dt.Year, dt.Month, c));
        }

        var maxMonthCount = Math.Max(1, rawMonths.Max(m => m.Count));
        var monthlyActivity = rawMonths
            .Select(m => new MonthlyWatchStatItem(m.Year, m.Month, m.Count, Math.Round(m.Count * 100.0 / maxMonthCount, 1)))
            .ToArray();

        var (currentWatchStreakDays, longestWatchStreakDays) =
            ComputeWatchStreaks(streakDays, DateOnly.FromDateTime(localNow.DateTime));
        var decadeBreakdown = ComputeDecadeBreakdown(connection);
        var ratingDistribution = ComputeRatingDistribution(connection);

        return new LibraryStatistics(
            TotalMovies: totalMovies,
            LocalMovies: localMovies,
            TotalShows: totalShows,
            LocalShows: localShows,
            TotalEpisodes: totalEpisodes,
            WatchedMovies: watchedMovies,
            WatchedEpisodes: watchedEpisodes,
            TotalWatchMinutes: totalWatchMinutes,
            TotalFavorites: totalFavorites,
            TotalWatchlist: totalWatchlist,
            TotalRatings: totalRatings,
            AverageRating: averageRating,
            TopGenres: topGenres,
            MonthlyActivity: monthlyActivity,
            CurrentWatchStreakDays: currentWatchStreakDays,
            LongestWatchStreakDays: longestWatchStreakDays,
            DecadeBreakdown: decadeBreakdown,
            RatingDistribution: ratingDistribution);
    }

    private static (int CurrentStreakDays, int LongestStreakDays) ComputeWatchStreaks(
        SortedSet<DateOnly> days, DateOnly localToday)
    {
        if (days.Count == 0) return (0, 0);

        int longest = 0;
        int run = 0;
        DateOnly? prev = null;
        foreach (var day in days)
        {
            run = (prev.HasValue && day == prev.Value.AddDays(1)) ? run + 1 : 1;
            if (run > longest) longest = run;
            prev = day;
        }

        var anchor = days.Contains(localToday)
            ? localToday
            : (days.Contains(localToday.AddDays(-1)) ? localToday.AddDays(-1) : (DateOnly?)null);

        int current = 0;
        if (anchor is DateOnly cursor)
        {
            while (days.Contains(cursor))
            {
                current++;
                cursor = cursor.AddDays(-1);
            }
        }

        return (current, longest);
    }

    private static IReadOnlyList<DecadeStatItem> ComputeDecadeBreakdown(SqliteConnection connection)
    {
        var raw = new List<(int Decade, int Count)>();
        using (var cmd = Command(connection, null, """
            SELECT (m.year / 10) * 10 AS decade, COUNT(DISTINCT w.movie_id) AS cnt
              FROM watch_events w
              JOIN movies m ON m.id = w.movie_id
             WHERE w.media_kind = 'MOVIE' AND w.movie_id IS NOT NULL
               AND m.year IS NOT NULL AND m.year > 0
             GROUP BY decade
             ORDER BY decade DESC;
            """))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                raw.Add((r.GetInt32(0), r.GetInt32(1)));
            }
        }

        if (raw.Count == 0) return Array.Empty<DecadeStatItem>();
        var maxCount = Math.Max(1, raw.Max(x => x.Count));
        return raw
            .Select(x => new DecadeStatItem(x.Decade, x.Count, Math.Round(x.Count * 100.0 / maxCount, 1)))
            .ToArray();
    }

    private static IReadOnlyList<RatingDistributionItem> ComputeRatingDistribution(SqliteConnection connection)
    {
        var counts = new int[11];
        using (var cmd = Command(connection, null, """
            SELECT rating, COUNT(*)
              FROM personal_ratings
             WHERE rating BETWEEN 1 AND 10
             GROUP BY rating;
            """))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                var rating = r.GetInt32(0);
                if (rating is >= 1 and <= 10)
                {
                    counts[rating] = r.GetInt32(1);
                }
            }
        }

        int maxCount = 0;
        for (int i = 1; i <= 10; i++)
        {
            if (counts[i] > maxCount) maxCount = counts[i];
        }

        var items = new RatingDistributionItem[10];
        for (int i = 1; i <= 10; i++)
        {
            var pct = maxCount > 0 ? Math.Round(counts[i] * 100.0 / maxCount, 1) : 0.0;
            items[i - 1] = new RatingDistributionItem(i, counts[i], pct);
        }
        return items;
    }

    public IReadOnlyDictionary<int, (int PositionSeconds, int DurationSeconds)> ListActiveMoviePlaybackProgress()
    {
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = Command(connection, null, """
            SELECT mf.movie_id,
                   pp.position_seconds,
                   COALESCE(pp.total_duration_seconds, CAST(m.runtime_minutes AS REAL) * 60.0, 0.0)
              FROM playback_progress pp
              JOIN media_files mf ON mf.id = pp.media_file_id
              LEFT JOIN movies m ON m.id = mf.movie_id
             WHERE mf.movie_id IS NOT NULL
               AND pp.position_seconds > 0
             ORDER BY julianday(pp.last_watched_at) DESC, pp.media_file_id DESC;
            """);
        var result = new Dictionary<int, (int PositionSeconds, int DurationSeconds)>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var movieId = reader.GetInt32(0);
            if (result.ContainsKey(movieId)) continue;
            var pos = (int)Math.Max(0, Math.Round(reader.GetDouble(1)));
            var dur = (int)Math.Max(0, Math.Round(reader.GetDouble(2)));
            result[movieId] = (pos, dur);
        }
        return result;
    }

    public IReadOnlyDictionary<int, double> ListEpisodePlaybackProgressByShow(int showId)
    {
        var result = new Dictionary<int, double>();
        if (showId <= 0) return result;
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = Command(connection, null, """
            SELECT e.id, MAX(pp.position_seconds)
              FROM playback_progress pp
              JOIN episode_media_files emf ON emf.media_file_id = pp.media_file_id
              JOIN tv_episodes e ON e.id = emf.episode_id
              JOIN tv_seasons se ON se.id = e.season_id
             WHERE se.show_id = $showId
               AND pp.position_seconds >= 10.0
               AND NOT (pp.total_duration_seconds IS NOT NULL
                        AND pp.total_duration_seconds > 0
                        AND (CAST(pp.position_seconds AS REAL) / pp.total_duration_seconds) >= 0.80)
             GROUP BY e.id;
            """);
        command.Parameters.AddWithValue("$showId", showId);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (!reader.IsDBNull(1))
            {
                result[reader.GetInt32(0)] = reader.GetDouble(1);
            }
        }
        return result;
    }

    public PlaybackProgressRecord? GetPlaybackProgress(int mediaFileId)
    {
        if (mediaFileId <= 0) return null;
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = Command(connection, null, """
            SELECT media_file_id, position_seconds, total_duration_seconds, last_watched_at
              FROM playback_progress
             WHERE media_file_id = $id;
            """);
        command.Parameters.AddWithValue("$id", mediaFileId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        return new PlaybackProgressRecord(
            reader.GetInt32(0),
            reader.GetDouble(1),
            reader.IsDBNull(2) ? null : reader.GetDouble(2),
            MovieRepository.ParseTimestamp(reader.GetString(3)));
    }

    public void SavePlaybackProgress(int mediaFileId, double positionSeconds, double? totalDurationSeconds, DateTimeOffset now)
    {
        ValidateId(mediaFileId, nameof(mediaFileId));
        if (!double.IsFinite(positionSeconds))
            return;
        var safePos = Math.Max(0.0, positionSeconds);
        // Non-finite/non-positive durations must not overwrite a good stored
        // duration via COALESCE (Infinity persists, NaN binds as NULL).
        var safeDuration = totalDurationSeconds is > 0 && double.IsFinite(totalDurationSeconds.Value)
            ? totalDurationSeconds
            : null;
        if (safeDuration.HasValue)
            safePos = Math.Min(safePos, safeDuration.Value);
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = Command(connection, null, """
            INSERT INTO playback_progress (media_file_id, position_seconds, total_duration_seconds, last_watched_at)
            SELECT $id, $pos, $dur, $now
             WHERE EXISTS (SELECT 1 FROM media_files WHERE id = $id)
            ON CONFLICT(media_file_id) DO UPDATE SET
                position_seconds = excluded.position_seconds,
                total_duration_seconds = COALESCE(excluded.total_duration_seconds, playback_progress.total_duration_seconds),
                last_watched_at = excluded.last_watched_at
            -- A-M5 monotonicity: a delayed save from an older player session must
            -- not overwrite newer progress. julianday compares instants, so mixed
            -- UTC offsets in legacy rows still order correctly. Audit 2026-12-29:
            -- a malformed stored timestamp (julianday NULL) is overwritable
            -- instead of freezing progress forever, and a stale media_file_id
            -- is a clean no-op instead of an FK crash.
            WHERE julianday(playback_progress.last_watched_at) IS NULL
               OR julianday(excluded.last_watched_at) >= julianday(playback_progress.last_watched_at);
            """);
        command.Parameters.AddWithValue("$id", mediaFileId);
        command.Parameters.AddWithValue("$pos", safePos);
        command.Parameters.AddWithValue("$dur", (object?)safeDuration ?? DBNull.Value);
        command.Parameters.AddWithValue("$now", UtcIso(now));
        command.ExecuteNonQuery();
    }

    public void ClearPlaybackProgress(int mediaFileId)
    {
        if (mediaFileId <= 0) return;
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = Command(connection, null, "DELETE FROM playback_progress WHERE media_file_id = $id;");
        command.Parameters.AddWithValue("$id", mediaFileId);
        command.ExecuteNonQuery();
    }

    private static void AccumulateGenres(string raw, Dictionary<string, int> counts)
    {
        var trimmed = raw.Trim();
        if (trimmed.StartsWith('['))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    foreach (var elem in doc.RootElement.EnumerateArray())
                    {
                        if (elem.ValueKind != System.Text.Json.JsonValueKind.String) continue;
                        var g = elem.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(g))
                            counts[g] = counts.GetValueOrDefault(g) + 1;
                    }
                    return;
                }
            }
            catch { }
        }

        foreach (var part in trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!string.IsNullOrWhiteSpace(part))
                counts[part] = counts.GetValueOrDefault(part) + 1;
        }
    }

    // Watch events are stored as UTC instants (diary/stats bucket by converting to local
    // time); normalizing here keeps bucketing independent of the caller's offset.
    private static string UtcIso(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static void ValidateId(int value, string name)
    {
        if (value <= 0) throw new ArgumentOutOfRangeException(name);
    }
}
