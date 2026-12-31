using System.Collections.Immutable;
using System.Text.Json;
using System.Threading;
using TBDMovies.Application.Diagnostics;
using TBDMovies.Application.Repositories;
using TBDMovies.Domain.Library.Movies;
using Microsoft.Data.Sqlite;

namespace TBDMovies.Infrastructure.Persistence.Repositories;

public sealed class CatalogUnitOfWork : ICatalogUnitOfWork
{
    private readonly Action? _committed;
    private readonly IDisposable? _writeGate;
    private readonly SqliteConnection _connection;
    private readonly SqliteTransaction? _transaction;
    private readonly bool _readOnly;
    private bool _completed;
    private bool _disposed;

    public IMovieRepository Movies { get; }
    public IMediaFileRepository MediaFiles { get; }
    public ITvShowRepository TvShows { get; }
    public ITvSeasonRepository TvSeasons { get; }
    public ITvEpisodeRepository TvEpisodes { get; }

    public CatalogUnitOfWork(string connectionString)
        : this(connectionString, null, isReadOnly: false)
    {
    }

    internal CatalogUnitOfWork(string connectionString, Action? committed, bool isReadOnly = false)
    {
        _committed = committed;
        _readOnly = isReadOnly;
        if (!isReadOnly)
        {
            // The write unit of work opens an IMMEDIATE transaction (write lock), so it
            // must queue behind other writers to this database rather than collide with them in SQLite.
            _writeGate = DatabaseWriteGate.Enter(connectionString);
            try
            {
                _connection = SqliteConnections.Open(connectionString);
                _transaction = _connection.BeginTransaction(deferred: false);
            }
            catch
            {
                _connection?.Dispose();
                _writeGate.Dispose();
                throw;
            }
        }
        else
        {
            // A read-only unit of work must be enforced by SQLite, not by convention: open the
            // file Mode=ReadOnly so an accidental write through a repository throws instead of
            // autocommitting outside DatabaseWriteGate, and hold a deferred transaction so every
            // query in the unit sees one snapshot. The snapshot is taken at the first read;
            // writers are not blocked (WAL), only WAL truncation waits for disposal, and every
            // caller disposes promptly. In-memory databases keep their mode: rewriting them to
            // ReadOnly would open a different, empty database.
            _writeGate = null;
            _connection = SqliteConnections.Open(ReadOnlyConnectionString(connectionString));
            try
            {
                _transaction = _connection.BeginTransaction(deferred: true);
            }
            catch
            {
                _connection.Dispose();
                throw;
            }
        }

        Movies = new MovieRepository(_connection, _transaction);
        MediaFiles = new MediaFileRepository(_connection, _transaction);
        TvShows = new TvShowRepository(_connection, _transaction);
        TvSeasons = new TvSeasonRepository(_connection, _transaction);
        TvEpisodes = new TvEpisodeRepository(_connection, _transaction);
    }

    internal static CatalogUnitOfWork CreateReadOnly(string connectionString) =>
        new(connectionString, committed: null, isReadOnly: true);

    private static string ReadOnlyConnectionString(string connectionString)
    {
        var builder = new SqliteConnectionStringBuilder(connectionString);
        if (builder.Mode == SqliteOpenMode.Memory
            || string.Equals(builder.DataSource, ":memory:", StringComparison.OrdinalIgnoreCase))
        {
            return connectionString;
        }

        builder.Mode = SqliteOpenMode.ReadOnly;
        return builder.ToString();
    }

    public void Commit()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_readOnly) return;
        if (_completed) throw new InvalidOperationException("Unit of work is already complete.");
        _transaction?.Commit();
        // A-M8: the write is durable at this point. Mark completed before the
        // callback so a throwing revision tracker cannot make a committed
        // write look failed (or be rolled back by a later Dispose).
        _completed = true;
        try
        {
            _committed?.Invoke();
        }
        catch (Exception ex)
        {
            SecurityDiagnostics.Record(
                "CatalogUnitOfWork",
                $"Committed callback failed after a durable commit: {ex.GetType().Name}: {ex.Message}");
        }
    }

    public void Savepoint(string name)
    {
        ValidateSavepointName(name);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_completed) throw new InvalidOperationException("Unit of work is already complete.");
        if (_readOnly || _transaction == null) return;
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = _transaction;
        cmd.CommandText = $"SAVEPOINT \"{name}\";";
        cmd.ExecuteNonQuery();
    }

    public void ReleaseSavepoint(string name)
    {
        ValidateSavepointName(name);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_completed) throw new InvalidOperationException("Unit of work is already complete.");
        if (_readOnly || _transaction == null) return;
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = _transaction;
        cmd.CommandText = $"RELEASE \"{name}\";";
        cmd.ExecuteNonQuery();
    }

    public void RollbackToSavepoint(string name)
    {
        ValidateSavepointName(name);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_completed) throw new InvalidOperationException("Unit of work is already complete.");
        if (_readOnly || _transaction == null) return;
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = _transaction;
        cmd.CommandText = $"ROLLBACK TO \"{name}\";";
        cmd.ExecuteNonQuery();
        cmd.CommandText = $"RELEASE \"{name}\";";
        cmd.ExecuteNonQuery();
    }

    private static void ValidateSavepointName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        if (name.Length > 64)
        {
            throw new ArgumentException("Savepoint identifier exceeds maximum allowed length of 64 characters.", nameof(name));
        }

        if (!char.IsAsciiLetter(name[0]) && name[0] != '_')
        {
            throw new ArgumentException("Savepoint identifier must begin with an ASCII letter or underscore.", nameof(name));
        }

        for (var i = 1; i < name.Length; i++)
        {
            var c = name[i];
            if (!char.IsAsciiLetterOrDigit(c) && c != '_')
            {
                throw new ArgumentException("Savepoint identifier must strictly contain ASCII alphanumeric characters or underscores.", nameof(name));
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Audit 2026-12-27 S10: Dispose must never throw. Every caller uses
        // `using var uow`, so a rollback/dispose failure rethrown here would
        // replace the in-flight body exception, and a dispose failure after
        // a successful Commit() would report a durable write as failed
        // (inviting a duplicate retry). Log and swallow each cleanup step;
        // cleanup still completes before the write gate is released.
        try
        {
            // A-M8: nested cleanup — a throwing rollback must not skip disposing
            // the transaction/connection while the write gate is released, or the
            // leaked connection can hold the SQLite write lock against the next
            // writer the gate admits.
            try
            {
                if (!_completed && _transaction != null) _transaction.Rollback();
            }
            catch (Exception ex)
            {
                LogCleanupFailure("rollback", ex);
            }
            finally
            {
                try { _transaction?.Dispose(); }
                catch (Exception ex) { LogCleanupFailure("transaction dispose", ex); }
                finally
                {
                    try { _connection.Dispose(); }
                    catch (Exception ex) { LogCleanupFailure("connection dispose", ex); }
                }
            }
        }
        finally
        {
            try { _writeGate?.Dispose(); }
            catch (Exception ex) { LogCleanupFailure("write gate dispose", ex); }
        }
    }

    private static void LogCleanupFailure(string step, Exception ex)
    {
        try
        {
            SecurityDiagnostics.Record(
                "CatalogUnitOfWork",
                $"Cleanup step '{step}' failed during Dispose (swallowed): {ex.GetType().Name}: {ex.Message}");
        }
        catch
        {
            // Diagnostics are best-effort; Dispose still must not throw.
        }
    }
}

public sealed class CatalogUnitOfWorkFactory : ICatalogUnitOfWorkFactory
{
    private readonly string _connectionString;
    private readonly ILibraryRevisionTracker? _tracker;
    private long _revision;

    public CatalogUnitOfWorkFactory(string connectionString, ILibraryRevisionTracker? tracker = null)
    {
        _connectionString = connectionString;
        _tracker = tracker;
    }

    public long Revision => _tracker?.CatalogRevision ?? Interlocked.Read(ref _revision);

    public ICatalogUnitOfWork Begin() => new CatalogUnitOfWork(_connectionString, () =>
    {
        if (_tracker is not null)
        {
            _tracker.IncrementCatalog();
        }
        else
        {
            Interlocked.Increment(ref _revision);
        }
    });

    public ICatalogUnitOfWork BeginReadOnly() => CatalogUnitOfWork.CreateReadOnly(_connectionString);
}

/// <summary>
/// Audit 2026-12-27 C-M1: personal_ratings (v30) and localized_metadata
/// (v32) key rows polymorphically by catalog id with no foreign key, and
/// catalog ids are plain INTEGER PRIMARY KEYs — SQLite reuses a deleted
/// max-row id for the next insert. Orphaned rating/localized rows therefore
/// reattached to a different title (and a rating could sync to Trakt under
/// the new title's TMDB id). Every entity delete removes its polymorphic
/// rows in the same transaction first. Table-existence is checked so a
/// pre-v30/v32 database (or a minimal test schema) still deletes cleanly.
/// </summary>
internal static class PolymorphicEntityCleanup
{
    public static void DeleteForMovie(SqliteConnection connection, SqliteTransaction? transaction, int movieId) =>
        Delete(connection, transaction,
            ratingSql: "DELETE FROM personal_ratings WHERE media_kind = 'MOVIE' AND media_id = $id;",
            localizedSql: "DELETE FROM localized_metadata WHERE entity_type = 'movie' AND entity_id = $id;",
            id: movieId);

    public static void DeleteForShow(SqliteConnection connection, SqliteTransaction? transaction, int showId) =>
        Delete(connection, transaction,
            ratingSql: """
                DELETE FROM personal_ratings
                 WHERE (media_kind = 'SHOW' AND media_id = $id)
                    OR (media_kind = 'EPISODE' AND media_id IN (
                            SELECT e.id FROM tv_episodes e
                              JOIN tv_seasons s ON s.id = e.season_id
                             WHERE s.show_id = $id));
                """,
            localizedSql: """
                DELETE FROM localized_metadata
                 WHERE (entity_type = 'show' AND entity_id = $id)
                    OR (entity_type = 'season' AND entity_id IN (
                            SELECT id FROM tv_seasons WHERE show_id = $id))
                    OR (entity_type = 'episode' AND entity_id IN (
                            SELECT e.id FROM tv_episodes e
                              JOIN tv_seasons s ON s.id = e.season_id
                             WHERE s.show_id = $id));
                """,
            id: showId);

    public static void DeleteForSeason(SqliteConnection connection, SqliteTransaction? transaction, int seasonId) =>
        Delete(connection, transaction,
            ratingSql: """
                DELETE FROM personal_ratings
                 WHERE media_kind = 'EPISODE'
                   AND media_id IN (SELECT id FROM tv_episodes WHERE season_id = $id);
                """,
            localizedSql: """
                DELETE FROM localized_metadata
                 WHERE (entity_type = 'season' AND entity_id = $id)
                    OR (entity_type = 'episode' AND entity_id IN (
                            SELECT id FROM tv_episodes WHERE season_id = $id));
                """,
            id: seasonId);

    public static void DeleteForEpisode(SqliteConnection connection, SqliteTransaction? transaction, int episodeId) =>
        Delete(connection, transaction,
            ratingSql: "DELETE FROM personal_ratings WHERE media_kind = 'EPISODE' AND media_id = $id;",
            localizedSql: "DELETE FROM localized_metadata WHERE entity_type = 'episode' AND entity_id = $id;",
            id: episodeId);

    private static void Delete(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string ratingSql,
        string localizedSql,
        int id)
    {
        if (TableExists(connection, transaction, "personal_ratings"))
        {
            Execute(connection, transaction, ratingSql, id);
        }

        if (TableExists(connection, transaction, "localized_metadata"))
        {
            Execute(connection, transaction, localizedSql, id);
        }
    }

    private static bool TableExists(SqliteConnection connection, SqliteTransaction? transaction, string table)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name;";
        command.Parameters.AddWithValue("$name", table);
        return Convert.ToInt64(command.ExecuteScalar()) > 0;
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql, int id)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }
}

public sealed class MovieRepository : IMovieRepository
{
    private const string Columns = "id, provider, external_id, title, original_title, year, overview, runtime_minutes, rating, poster_path, date_added, created_at, updated_at, genres, metadata_status, backdrop_path, tagline, review_match, last_opened_at, custom_display_title, collection_id, collection_name";
    private readonly SqliteConnection _connection;
    private readonly SqliteTransaction? _transaction;

    public MovieRepository(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        _connection = connection;
        _transaction = transaction;
    }

    public Movie Create(MovieCatalogData data, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(data);
        using var command = Command("""
            INSERT INTO movies (
                provider, external_id, title, original_title, year, overview,
                runtime_minutes, rating, poster_path, date_added, created_at, updated_at,
                genres, metadata_status, backdrop_path, tagline, collection_id, collection_name
            ) VALUES (
                $provider, $external, $title, $original, $year, $overview,
                $runtime, $rating, $poster, $dateAdded, $created, $updated,
                $genres, $status, $backdrop, $tagline, $collectionId, $collectionName
            );
            SELECT last_insert_rowid();
            """);
        AddMovieParameters(command, data, now);
        var id = checked((int)(long)(command.ExecuteScalar() ?? throw new InvalidOperationException("Movie insert returned no ID.")));
        return GetById(id) ?? throw new InvalidOperationException("Inserted movie could not be read back.");
    }

    public Movie UpdateMetadata(int id, MovieCatalogData data, DateTimeOffset now)
    {
        if (id <= 0) throw new ArgumentOutOfRangeException(nameof(id));
        using var command = Command("""
            UPDATE movies
               SET provider = $provider, external_id = $external, title = $title,
                   original_title = $original, year = $year, overview = $overview,
                   runtime_minutes = $runtime, rating = $rating, poster_path = $poster,
                   genres = $genres, metadata_status = $status, updated_at = $updated,
                   backdrop_path = $backdrop, tagline = $tagline,
                   collection_id = $collectionId, collection_name = $collectionName
             WHERE id = $id;
            """);
        AddMovieParameters(command, data, now);
        command.Parameters.AddWithValue("$id", id);
        if (command.ExecuteNonQuery() != 1) throw new KeyNotFoundException($"Movie {id} was not found.");
        return GetById(id)!;
    }

    public Movie? GetById(int id)
    {
        if (id <= 0) throw new ArgumentOutOfRangeException(nameof(id));
        using var command = Command($"SELECT {Columns} FROM movies WHERE id = $id;");
        command.Parameters.AddWithValue("$id", id);
        return ReadOne(command);
    }

    public Movie? GetByExternalId(string provider, string externalId)
    {
        if (string.IsNullOrWhiteSpace(provider)) throw new ArgumentException("Provider is required.", nameof(provider));
        if (string.IsNullOrWhiteSpace(externalId)) throw new ArgumentException("External ID is required.", nameof(externalId));
        using var command = Command($"SELECT {Columns} FROM movies WHERE provider = $provider COLLATE NOCASE AND external_id = $external;");
        command.Parameters.AddWithValue("$provider", provider.Trim());
        command.Parameters.AddWithValue("$external", externalId.Trim());
        return ReadOne(command);
    }

    public IReadOnlyList<Movie> ListAll()
    {
        using var command = Command($"SELECT {Columns} FROM movies WHERE is_cloud_only = 0 ORDER BY date_added DESC, id DESC;");
        return ReadMany(command);
    }

    public IReadOnlyList<Movie> ListAllIncludingCloud()
    {
        using var command = Command($"SELECT {Columns} FROM movies ORDER BY date_added DESC, id DESC;");
        return ReadMany(command);
    }

    public IReadOnlyList<Movie> ListPage(int afterId, int limit)
    {
        if (afterId < 0) throw new ArgumentOutOfRangeException(nameof(afterId));
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit));
        using var command = Command($"SELECT {Columns} FROM movies WHERE is_cloud_only = 0 AND id > $after ORDER BY id LIMIT $limit;");
        command.Parameters.AddWithValue("$after", afterId);
        command.Parameters.AddWithValue("$limit", limit);
        return ReadMany(command);
    }

    public int CountAll()
    {
        using var command = Command("SELECT COUNT(*) FROM movies WHERE is_cloud_only = 0;");
        return Convert.ToInt32(command.ExecuteScalar());
    }

    public void Delete(int id)
    {
        // C-M1: polymorphic rating/localized rows go with the entity.
        PolymorphicEntityCleanup.DeleteForMovie(_connection, _transaction, id);
        using var command = Command("DELETE FROM movies WHERE id = $id;");
        command.Parameters.AddWithValue("$id", id);
        if (command.ExecuteNonQuery() != 1) throw new KeyNotFoundException($"Movie {id} was not found.");
    }

    public void SetReviewMatch(int id, bool value)
    {
        // Only the flag changes; updated_at is left alone so this never disturbs a match's optimistic
        // concurrency snapshot.
        using var command = Command("UPDATE movies SET review_match = $v WHERE id = $id;");
        command.Parameters.AddWithValue("$v", value ? 1 : 0);
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    public void SetCloudOnly(int id, bool isCloudOnly)
    {
        if (id <= 0) throw new ArgumentOutOfRangeException(nameof(id));
        using var command = Command("UPDATE movies SET is_cloud_only = $v WHERE id = $id;");
        command.Parameters.AddWithValue("$v", isCloudOnly ? 1 : 0);
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    public void SetCustomDisplayTitle(int id, string? customDisplayTitle)
    {
        if (id <= 0) throw new ArgumentOutOfRangeException(nameof(id));
        var trimmed = string.IsNullOrWhiteSpace(customDisplayTitle) ? null : customDisplayTitle.Trim();
        using var command = Command("UPDATE movies SET custom_display_title = $title WHERE id = $id;");
        command.Parameters.AddWithValue("$title", (object?)trimmed ?? DBNull.Value);
        command.Parameters.AddWithValue("$id", id);
        if (command.ExecuteNonQuery() != 1) throw new KeyNotFoundException($"Movie {id} was not found.");
    }

    public void RecordOpened(int id, DateTimeOffset openedAt)
    {
        if (id <= 0) throw new ArgumentOutOfRangeException(nameof(id));
        using var command = Command("UPDATE movies SET last_opened_at = $openedAt WHERE id = $id;");
        command.Parameters.AddWithValue("$openedAt", openedAt.ToUniversalTime().ToString("O"));
        command.Parameters.AddWithValue("$id", id);
        if (command.ExecuteNonQuery() != 1) throw new KeyNotFoundException($"Movie {id} was not found.");
    }

    private SqliteCommand Command(string sql)
    {
        var command = _connection.CreateCommand();
        command.Transaction = _transaction;
        command.CommandText = sql;
        return command;
    }

    private static void AddMovieParameters(SqliteCommand command, MovieCatalogData data, DateTimeOffset now)
    {
        command.Parameters.AddWithValue("$provider", (object?)data.Provider ?? DBNull.Value);
        command.Parameters.AddWithValue("$external", (object?)data.ExternalId ?? DBNull.Value);
        command.Parameters.AddWithValue("$title", data.Title);
        command.Parameters.AddWithValue("$original", (object?)data.OriginalTitle ?? DBNull.Value);
        command.Parameters.AddWithValue("$year", (object?)data.Year ?? DBNull.Value);
        command.Parameters.AddWithValue("$overview", (object?)data.Overview ?? DBNull.Value);
        command.Parameters.AddWithValue("$runtime", (object?)data.RuntimeMinutes ?? DBNull.Value);
        command.Parameters.AddWithValue("$rating", (object?)data.Rating ?? DBNull.Value);
        command.Parameters.AddWithValue("$poster", (object?)data.PosterReference ?? DBNull.Value);
        command.Parameters.AddWithValue("$dateAdded", now.ToString("O"));
        command.Parameters.AddWithValue("$created", now.ToString("O"));
        command.Parameters.AddWithValue("$updated", now.ToString("O"));
        command.Parameters.AddWithValue("$genres", JsonSerializer.Serialize(data.Genres));
        command.Parameters.AddWithValue("$status", EnumText.MetadataStatus(data.MetadataStatus));
        command.Parameters.AddWithValue("$backdrop", (object?)data.BackdropReference ?? DBNull.Value);
        command.Parameters.AddWithValue("$tagline", (object?)data.Tagline ?? DBNull.Value);
        command.Parameters.AddWithValue("$collectionId", (object?)data.CollectionId ?? DBNull.Value);
        command.Parameters.AddWithValue("$collectionName", (object?)data.CollectionName ?? DBNull.Value);
    }

    private static Movie? ReadOne(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        return reader.Read() ? Map(reader) : null;
    }

    private static IReadOnlyList<Movie> ReadMany(SqliteCommand command)
    {
        var result = new List<Movie>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) result.Add(Map(reader));
        return result;
    }

    internal static Movie Map(SqliteDataReader reader)
    {
        var genres = ParseGenres(reader.IsDBNull(13) ? null : reader.GetString(13));
        var data = new MovieCatalogData(
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetInt32(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            genres.ToImmutableArray(),
            reader.IsDBNull(7) ? null : reader.GetInt32(7),
            reader.IsDBNull(8) ? null : reader.GetDouble(8),
            reader.IsDBNull(9) ? null : reader.GetString(9),
            EnumText.ParseMetadataStatusOrPending(reader.IsDBNull(14) ? null : reader.GetString(14)),
            reader.IsDBNull(15) ? null : reader.GetString(15),
            reader.IsDBNull(16) ? null : reader.GetString(16),
            reader.FieldCount > 20 && !reader.IsDBNull(20) ? reader.GetInt32(20) : null,
            reader.FieldCount > 21 && !reader.IsDBNull(21) ? reader.GetString(21) : null);
        return new Movie(
            reader.GetInt32(0),
            data,
            ParseTimestampOrMinValue(reader, 10),
            ParseTimestampOrMinValue(reader, 11),
            ParseTimestampOrMinValue(reader, 12),
            reviewMatch: !reader.IsDBNull(17) && reader.GetInt32(17) != 0,
            lastOpenedAt: ParseTimestampOrNull(reader, 18),
            customDisplayTitle: reader.FieldCount > 19 && !reader.IsDBNull(19) ? reader.GetString(19) : null);
    }

    // Audit 2026-12-29: tolerant + invariant. One corrupt/legacy timestamp
    // degrades that row to MinValue instead of killing whole list reads
    // (diary, pending queues, history), matching ParseTimestampOrNull.
    internal static DateTimeOffset ParseTimestamp(string value) =>
        DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : DateTimeOffset.MinValue;

    // A-M9: one corrupt row (partial metadata write, manual edit, old-shape
    // drift) must degrade that row, not kill whole catalog reads.
    internal static string[] ParseGenres(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [];
        try
        {
            var parsed = JsonSerializer.Deserialize<string[]>(raw);
            return parsed is null
                ? []
                : parsed.Where(genre => !string.IsNullOrWhiteSpace(genre)).ToArray();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    internal static DateTimeOffset ParseTimestampOrMinValue(SqliteDataReader reader, int ordinal) =>
        ParseTimestampOrNull(reader, ordinal) ?? DateTimeOffset.MinValue;

    internal static DateTimeOffset? ParseTimestampOrNull(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
            return null;
        return DateTimeOffset.TryParse(
            reader.GetString(ordinal), null,
            System.Globalization.DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;
    }
}

public sealed class MediaFileRepository : IMediaFileRepository
{
    private const string Columns = "id, movie_id, current_path, file_size, extension, resolution, codec, source, status, discovered_at, last_seen_at";
    private readonly SqliteConnection _connection;
    private readonly SqliteTransaction? _transaction;

    public MediaFileRepository(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        _connection = connection;
        _transaction = transaction;
    }

    public MediaFile Add(VerifiedMediaFileFacts facts, int? movieId = null)
    {
        using var command = Command("""
            INSERT INTO media_files (
                movie_id, current_path, path_key, file_size, extension,
                resolution, codec, source, status, discovered_at, last_seen_at
            ) VALUES (
                $movie, $path, $key, $size, $extension,
                $resolution, $codec, $source, 'PRESENT', $observed, $observed
            );
            SELECT last_insert_rowid();
            """);
        command.Parameters.AddWithValue("$movie", (object?)movieId ?? DBNull.Value);
        AddFacts(command, facts);
        var id = checked((int)(long)(command.ExecuteScalar() ?? throw new InvalidOperationException("Media insert returned no ID.")));
        return GetById(id)!;
    }

    public MediaFile? GetById(int id)
    {
        if (id <= 0) throw new ArgumentOutOfRangeException(nameof(id));
        using var command = Command($"SELECT {Columns} FROM media_files WHERE id = $id;");
        command.Parameters.AddWithValue("$id", id);
        return ReadOne(command);
    }

    public MediaFile? GetByPath(string path)
    {
        using var command = Command($"SELECT {Columns} FROM media_files WHERE path_key = $key;");
        command.Parameters.AddWithValue("$key", PathKey(path));
        return ReadOne(command);
    }

    public IReadOnlyList<MediaFile> GetByMovieId(int movieId)
    {
        using var command = Command($"SELECT {Columns} FROM media_files WHERE movie_id = $movie ORDER BY id;");
        command.Parameters.AddWithValue("$movie", movieId);
        return ReadMany(command);
    }

    public IReadOnlyList<MediaFile> ListAll()
    {
        using var command = Command($"SELECT {Columns} FROM media_files ORDER BY id;");
        return ReadMany(command);
    }

    public IReadOnlyList<MediaFile> ListMissing()
    {
        using var command = Command($"SELECT {Columns} FROM media_files WHERE status = 'MISSING' ORDER BY id;");
        return ReadMany(command);
    }

    // One query for the whole grid instead of a per-movie GetByMovieId. Library only needs to know which
    // movies have at least one PRESENT file; this replaces the ListMovies N+1 (10K write-gated immediate
    // transactions) with a single read.
    public IReadOnlySet<int> ListMovieIdsWithPresentFile()
    {
        using var command = Command("SELECT DISTINCT movie_id FROM media_files WHERE status = 'PRESENT' AND movie_id IS NOT NULL;");
        using var reader = command.ExecuteReader();
        var ids = new HashSet<int>();
        while (reader.Read()) ids.Add(reader.GetInt32(0));
        return ids;
    }

    public IReadOnlyDictionary<int, int> CountFilesByMovie()
    {
        using var command = Command("SELECT movie_id, COUNT(*) FROM media_files WHERE movie_id IS NOT NULL GROUP BY movie_id;");
        using var reader = command.ExecuteReader();
        var counts = new Dictionary<int, int>();
        while (reader.Read()) counts[reader.GetInt32(0)] = reader.GetInt32(1);
        return counts;
    }

    public MediaFile LinkToMovie(int id, int movieId)
    {
        using var command = Command("UPDATE media_files SET movie_id = $movie WHERE id = $id AND (movie_id IS NULL OR movie_id = $movie);");
        command.Parameters.AddWithValue("$movie", movieId);
        command.Parameters.AddWithValue("$id", id);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("Media file is missing or linked to another movie.");
        return GetById(id)!;
    }

    public MediaFile RefreshVerifiedFacts(int id, VerifiedMediaFileFacts facts)
    {
        var current = GetById(id) ?? throw new KeyNotFoundException($"Media file {id} was not found.");
        if (!StringComparer.OrdinalIgnoreCase.Equals(PathKey(current.CurrentPath), PathKey(facts.CurrentPath)))
            throw new InvalidOperationException("Verified facts identify a different path.");
        using var command = Command("""
            UPDATE media_files
               SET file_size = $size, extension = $extension, resolution = $resolution,
                   codec = $codec, source = $source, status = 'PRESENT', last_seen_at = $observed
             WHERE id = $id AND path_key = $key;
            """);
        AddFacts(command, facts);
        command.Parameters.AddWithValue("$id", id);
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("Media file path changed during refresh.");
        return GetById(id)!;
    }

    public MediaFile MarkMissing(int id, DateTimeOffset observedAt)
    {
        using var command = Command("UPDATE media_files SET status = 'MISSING' WHERE id = $id;");
        command.Parameters.AddWithValue("$id", id);
        if (command.ExecuteNonQuery() != 1) throw new KeyNotFoundException($"Media file {id} was not found.");
        return GetById(id)!;
    }

    public bool MarkMissingIfPathUnchanged(int id, string expectedPath, DateTimeOffset observedAt)
    {
        string expectedKey;
        try
        {
            expectedKey = PathKey(expectedPath);
        }
        catch (ArgumentException)
        {
            return false;
        }

        using var command = Command(
            "UPDATE media_files SET status = 'MISSING' WHERE id = $id AND path_key = $key;");
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$key", expectedKey);
        return command.ExecuteNonQuery() == 1;
    }

    public MediaFile Relink(int id, string expectedPath, VerifiedMediaFileFacts facts)
    {
        using var command = Command("""
            UPDATE media_files
               SET current_path = $path, path_key = $key, file_size = $size,
                   extension = $extension, resolution = $resolution, codec = $codec,
                   source = $source, status = 'PRESENT', last_seen_at = $observed
             WHERE id = $id AND path_key = $expected AND status = 'MISSING';
            """);
        AddFacts(command, facts);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$expected", PathKey(expectedPath));
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("Media path or status changed before relink.");
        return GetById(id)!;
    }

    public void Delete(int id)
    {
        using var command = Command("DELETE FROM media_files WHERE id = $id;");
        command.Parameters.AddWithValue("$id", id);
        if (command.ExecuteNonQuery() != 1) throw new KeyNotFoundException($"Media file {id} was not found.");
    }

    internal static string PathKey(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new ArgumentException("Path must be absolute.", nameof(path));
        return Path.GetFullPath(path).ToUpperInvariant();
    }

    private SqliteCommand Command(string sql)
    {
        var command = _connection.CreateCommand();
        command.Transaction = _transaction;
        command.CommandText = sql;
        return command;
    }

    private static void AddFacts(SqliteCommand command, VerifiedMediaFileFacts facts)
    {
        command.Parameters.AddWithValue("$path", facts.CurrentPath);
        command.Parameters.AddWithValue("$key", PathKey(facts.CurrentPath));
        command.Parameters.AddWithValue("$size", facts.FileSize);
        command.Parameters.AddWithValue("$extension", facts.Extension);
        command.Parameters.AddWithValue("$resolution", (object?)facts.Resolution ?? DBNull.Value);
        command.Parameters.AddWithValue("$codec", (object?)facts.Codec ?? DBNull.Value);
        command.Parameters.AddWithValue("$source", (object?)facts.Source ?? DBNull.Value);
        command.Parameters.AddWithValue("$observed", facts.ObservedAt.ToString("O"));
    }

    private static MediaFile? ReadOne(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        return reader.Read() ? Map(reader) : null;
    }

    private static IReadOnlyList<MediaFile> ReadMany(SqliteCommand command)
    {
        var result = new List<MediaFile>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) result.Add(Map(reader));
        return result;
    }

    internal static MediaFile Map(SqliteDataReader reader) => MapOffset(reader, 0);

    /// <summary>
    /// Maps a media file whose columns start at <paramref name="offset" />, so a join that selects
    /// something of its own first - the episode id, for instance - can reuse this one mapper.
    /// </summary>
    internal static MediaFile MapOffset(SqliteDataReader reader, int offset) => new(
        reader.GetInt32(offset),
        reader.IsDBNull(offset + 1) ? null : reader.GetInt32(offset + 1),
        reader.GetString(offset + 2),
        reader.GetInt64(offset + 3),
        reader.IsDBNull(offset + 4) ? null : reader.GetString(offset + 4),
        reader.IsDBNull(offset + 5) ? null : reader.GetString(offset + 5),
        reader.IsDBNull(offset + 6) ? null : reader.GetString(offset + 6),
        reader.IsDBNull(offset + 7) ? null : reader.GetString(offset + 7),
        reader.GetString(offset + 8) == "PRESENT" ? MediaFileStatus.Present : MediaFileStatus.Missing,
        MovieRepository.ParseTimestampOrMinValue(reader, offset + 9),
        MovieRepository.ParseTimestampOrMinValue(reader, offset + 10));
}

internal static class EnumText
{
    internal static string MetadataStatus(MetadataStatus value) => value switch
    {
        TBDMovies.Domain.Library.Movies.MetadataStatus.Pending => "PENDING",
        TBDMovies.Domain.Library.Movies.MetadataStatus.Ready => "READY",
        TBDMovies.Domain.Library.Movies.MetadataStatus.Failed => "FAILED",
        TBDMovies.Domain.Library.Movies.MetadataStatus.NeedsMatch => "NEEDS_MATCH",
        _ => throw new ArgumentOutOfRangeException(nameof(value))
    };

    internal static MetadataStatus ParseMetadataStatus(string value) => value switch
    {
        "PENDING" => TBDMovies.Domain.Library.Movies.MetadataStatus.Pending,
        "READY" => TBDMovies.Domain.Library.Movies.MetadataStatus.Ready,
        "FAILED" => TBDMovies.Domain.Library.Movies.MetadataStatus.Failed,
        "NEEDS_MATCH" => TBDMovies.Domain.Library.Movies.MetadataStatus.NeedsMatch,
        _ => throw new InvalidDataException($"Unknown metadata status '{value}'.")
    };

    // A-M9: catalog Map paths degrade an unknown status to Pending (the row
    // will be re-matched) instead of failing the whole read.
    internal static MetadataStatus ParseMetadataStatusOrPending(string? value) => value switch
    {
        "READY" => TBDMovies.Domain.Library.Movies.MetadataStatus.Ready,
        "FAILED" => TBDMovies.Domain.Library.Movies.MetadataStatus.Failed,
        "NEEDS_MATCH" => TBDMovies.Domain.Library.Movies.MetadataStatus.NeedsMatch,
        _ => TBDMovies.Domain.Library.Movies.MetadataStatus.Pending
    };
}
