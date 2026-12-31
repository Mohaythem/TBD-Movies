using TBDMovies.Application.Repositories;
using TBDMovies.Domain.Core.Operations;
using Microsoft.Data.Sqlite;

namespace TBDMovies.Infrastructure.Persistence.Repositories;

public sealed class FileOperationStore : IFileOperationStore, IDisposable
{
    private readonly SqliteConnection? _injectedConnection;
    private readonly object? _injectedConnectionGate;
    private readonly string _connectionString;
    private readonly Func<DateTimeOffset> _clock;

    // Explicit column list (audit 2026-12-29): SELECT * made the ordinal Map
    // silently wrong if a future migration rebuilds the table in another order.
    private const string Columns =
        "id, operation_type, source_path, destination_path, state, media_file_id, " +
        "reverses_operation_id, source_size, source_mtime_ns, source_dev, source_ino, " +
        "destination_size, destination_mtime_ns, destination_dev, destination_ino, " +
        "destination_sha256, strategy, error_code, error_message, created_at, updated_at";

    private static readonly IReadOnlyDictionary<OperationState, HashSet<OperationState>> AllowedTransitions =
        new Dictionary<OperationState, HashSet<OperationState>>
        {
            [OperationState.Planned] = [OperationState.Validated, OperationState.Failed],
            [OperationState.Validated] = [OperationState.Executing, OperationState.Failed],
            [OperationState.Executing] = [OperationState.FsVerified, OperationState.Failed, OperationState.RecoveryRequired],
            [OperationState.FsVerified] = [OperationState.Committed, OperationState.RecoveryRequired],
            [OperationState.RecoveryRequired] = [OperationState.FsVerified, OperationState.Failed],
            [OperationState.Committed] = [],
            [OperationState.Failed] = []
        };

    public FileOperationStore(SqliteConnection connection, Func<DateTimeOffset>? clock = null)
    {
        _injectedConnection = connection ?? throw new ArgumentNullException(nameof(connection));
        _injectedConnectionGate = new object();
        lock (_injectedConnectionGate)
        {
            if (_injectedConnection.State != System.Data.ConnectionState.Open) _injectedConnection.Open();
            _connectionString = _injectedConnection.ConnectionString;
            using var command = _injectedConnection.CreateCommand();
            command.CommandText = "PRAGMA foreign_keys = ON; PRAGMA synchronous = NORMAL; PRAGMA secure_delete = ON; PRAGMA busy_timeout = 10000;";
            command.ExecuteNonQuery();
        }
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public FileOperationStore(string connectionString, Func<DateTimeOffset>? clock = null)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("Connection string is required.", nameof(connectionString));

        _connectionString = connectionString;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public FileOperationRecord? GetById(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("Operation ID is required.", nameof(id));
        return WithReadConnection(connection => GetById(connection, id, transaction: null));
    }

    public IReadOnlyList<FileOperationRecord> ListHistory(int limit = 50, int offset = 0)
    {
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit));
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));

        return WithReadConnection(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT {Columns} FROM file_operations ORDER BY datetime(created_at) DESC, id DESC LIMIT $limit OFFSET $offset;";
            command.Parameters.AddWithValue("$limit", limit);
            command.Parameters.AddWithValue("$offset", offset);
            return ReadMany(command);
        });
    }

    public IReadOnlyList<FileOperationRecord> ListNonterminal() =>
        WithReadConnection(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT {Columns} FROM file_operations WHERE state NOT IN ('COMMITTED', 'FAILED') ORDER BY datetime(created_at), id;";
            return ReadMany(command);
        });

    public FileOperationRecord Create(FileOperationPlan plan, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(plan);
        // Serialize this journal write with every other writer to library.db (catalog, personal,
        // maintenance). The gate is the outermost scope so it is released only after the transaction
        // has committed or rolled back; the critical section is a single fast INSERT, no filesystem work.
        return WithWriteTransaction((connection, transaction) =>
        {
            if (plan.ReversesOperationId is not null)
            {
                using var check = connection.CreateCommand();
                check.Transaction = transaction;
                // A-M3: a FAILED reverse journal must not block retrying the undo
                // forever; only a live/completed reverse does.
                check.CommandText = "SELECT id FROM file_operations WHERE reverses_operation_id = $reversed AND state <> 'FAILED' LIMIT 1;";
                check.Parameters.AddWithValue("$reversed", plan.ReversesOperationId);
                if (check.ExecuteScalar() is not null)
                    throw new InvalidOperationException($"Operation {plan.ReversesOperationId} already has a reverse journal.");
            }

            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO file_operations (
                    id, operation_type, source_path, destination_path, state,
                    media_file_id, reverses_operation_id, created_at, updated_at
                ) VALUES (
                    $id, $type, $source, $destination, 'PLANNED',
                    $media, $reverses, $created, $updated
                );
                """;
            command.Parameters.AddWithValue("$id", plan.OperationId);
            command.Parameters.AddWithValue("$type", ToText(plan.OperationType));
            command.Parameters.AddWithValue("$source", plan.Source);
            command.Parameters.AddWithValue("$destination", plan.Destination);
            command.Parameters.AddWithValue("$media", (object?)plan.MediaFileId ?? DBNull.Value);
            command.Parameters.AddWithValue("$reverses", (object?)plan.ReversesOperationId ?? DBNull.Value);
            command.Parameters.AddWithValue("$created", now.ToString("O"));
            command.Parameters.AddWithValue("$updated", now.ToString("O"));
            command.ExecuteNonQuery();
            return GetById(connection, plan.OperationId, transaction)!;
        });
    }

    public FileOperationRecord Transition(string id, OperationState newState, OperationUpdate? update = null)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("Operation ID is required.", nameof(id));
        return WithWriteTransaction((connection, transaction) =>
            Transition(connection, id, newState, update ?? new OperationUpdate(), transaction));
    }

    public FileOperationRecord CommitVerified(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("Operation ID is required.", nameof(id));
        // CommitVerified also updates media_files, so it must serialize with catalog writers to that
        // same table; the gate covers the whole transaction and is released after commit/rollback.
        string? conflict = null;
        var record = WithWriteTransaction((connection, transaction) =>
        {
            var current = GetById(connection, id, transaction) ?? throw new KeyNotFoundException($"Operation {id} was not found.");
            if (current.State != OperationState.FsVerified)
                throw new InvalidOperationException($"Expected FsVerified, got {current.State}.");
            if (current.MediaFileId is not null)
            {
                string destinationKey;
                try { destinationKey = MediaFileRepository.PathKey(current.Destination); }
                catch (ArgumentException)
                {
                    // Audit 2026-12-29: a legacy/journal row with a non-absolute
                    // destination wedged in FS_VERIFIED forever (every recovery
                    // retry hit the same throw before any state transition).
                    // Surface it as RecoveryRequired like the path-conflict case.
                    conflict = $"Destination path '{current.Destination}' is not fully qualified; operation {id} needs recovery.";
                    return Transition(connection, id, OperationState.RecoveryRequired,
                        new OperationUpdate(ErrorCode: "CommitPathInvalid", ErrorMessage: conflict), transaction);
                }
                string? sourceKey = null;
                try { sourceKey = MediaFileRepository.PathKey(current.Source); }
                catch (ArgumentException) { /* legacy non-absolute source: destination guard still applies */ }

                // A-M2: if another row now owns the destination path_key, the
                // UPDATE below would throw a unique-index violation and wedge the
                // operation in FS_VERIFIED on every recovery retry.
                using (var owner = connection.CreateCommand())
                {
                    owner.Transaction = transaction;
                    owner.CommandText = "SELECT id FROM media_files WHERE path_key = $key AND id <> $id LIMIT 1;";
                    owner.Parameters.AddWithValue("$key", destinationKey);
                    owner.Parameters.AddWithValue("$id", current.MediaFileId.Value);
                    if (owner.ExecuteScalar() is not null)
                    {
                        conflict = $"Destination path is now owned by another media file row; operation {id} needs recovery.";
                        return Transition(connection, id, OperationState.RecoveryRequired,
                            new OperationUpdate(ErrorCode: "CommitPathConflict", ErrorMessage: conflict), transaction);
                    }
                }

                using var updatePath = connection.CreateCommand();
                updatePath.Transaction = transaction;
                // A-M2 source-path guard: only commit over the row if it still
                // points at this operation's source (or already at the
                // destination). A row relinked elsewhere since FS_VERIFIED is
                // newer state and must not be clobbered back to the stale path.
                updatePath.CommandText = """
                    UPDATE media_files
                       SET current_path = $path, path_key = $key, status = 'PRESENT', last_seen_at = $updated
                     WHERE id = $id
                       AND (path_key = $key OR ($sourceKey IS NOT NULL AND path_key = $sourceKey));
                    """;
                updatePath.Parameters.AddWithValue("$path", current.Destination);
                updatePath.Parameters.AddWithValue("$key", destinationKey);
                updatePath.Parameters.AddWithValue("$sourceKey", (object?)sourceKey ?? DBNull.Value);
                updatePath.Parameters.AddWithValue("$updated", _clock().ToString("O"));
                updatePath.Parameters.AddWithValue("$id", current.MediaFileId.Value);
                if (updatePath.ExecuteNonQuery() != 1)
                {
                    using var exists = connection.CreateCommand();
                    exists.Transaction = transaction;
                    exists.CommandText = "SELECT 1 FROM media_files WHERE id = $id;";
                    exists.Parameters.AddWithValue("$id", current.MediaFileId.Value);
                    if (exists.ExecuteScalar() is null)
                        throw new KeyNotFoundException($"Media file {current.MediaFileId.Value} was not found.");

                    conflict = $"Media file {current.MediaFileId.Value} was relinked after verification; operation {id} needs recovery.";
                    return Transition(connection, id, OperationState.RecoveryRequired,
                        new OperationUpdate(ErrorCode: "CommitPathConflict", ErrorMessage: conflict), transaction);
                }
            }
            return Transition(connection, id, OperationState.Committed, new OperationUpdate(), transaction);
        });

        // The RecoveryRequired transition above is committed; still surface the
        // conflict as a failure so callers do not treat the commit as success.
        if (conflict is not null)
            throw new InvalidOperationException(conflict);
        return record;
    }

    public void Dispose()
    {
        // Connection-string instances use short-lived pooled connections per call; injected connections
        // remain owned by the caller.
    }

    private T WithReadConnection<T>(Func<SqliteConnection, T> action)
    {
        if (_injectedConnection is not null)
        {
            lock (_injectedConnectionGate!)
            {
                return action(_injectedConnection);
            }
        }

        using var connection = SqliteConnections.Open(_connectionString);
        return action(connection);
    }

    private T WithWriteTransaction<T>(Func<SqliteConnection, SqliteTransaction, T> action)
    {
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        if (_injectedConnection is not null)
        {
            lock (_injectedConnectionGate!)
            {
                using var injectedTransaction = _injectedConnection.BeginTransaction(deferred: false);
                try
                {
                    var injectedResult = action(_injectedConnection, injectedTransaction);
                    injectedTransaction.Commit();
                    return injectedResult;
                }
                catch
                {
                    try { injectedTransaction.Rollback(); } catch { }
                    throw;
                }
            }
        }

        using var connection = SqliteConnections.Open(_connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        try
        {
            var result = action(connection, transaction);
            transaction.Commit();
            return result;
        }
        catch
        {
            try { transaction.Rollback(); } catch { }
            throw;
        }
    }

    private FileOperationRecord Transition(
        SqliteConnection connection,
        string id,
        OperationState newState,
        OperationUpdate update,
        SqliteTransaction transaction)
    {
        var current = GetById(connection, id, transaction) ?? throw new KeyNotFoundException($"Operation {id} was not found.");
        if (!AllowedTransitions[current.State].Contains(newState))
            throw new InvalidOperationException($"Invalid transition: {current.State} -> {newState}.");

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE file_operations
               SET state = $state,
                   source_size = $sourceSize, source_mtime_ns = $sourceMtime,
                   source_dev = $sourceDev, source_ino = $sourceIno,
                   destination_size = $destinationSize, destination_mtime_ns = $destinationMtime,
                   destination_dev = $destinationDev, destination_ino = $destinationIno,
                   destination_sha256 = $sha, strategy = $strategy,
                   error_code = $errorCode, error_message = $errorMessage, updated_at = $updated
             WHERE id = $id AND state = $oldState;
            """;
        command.Parameters.AddWithValue("$state", ToText(newState));
        command.Parameters.AddWithValue("$sourceSize", Db(update.SourceSize ?? current.SourceSize));
        command.Parameters.AddWithValue("$sourceMtime", Db(update.SourceMTimeNs ?? current.SourceMTimeNs));
        command.Parameters.AddWithValue("$sourceDev", DbText(update.SourceDev ?? current.SourceDev));
        command.Parameters.AddWithValue("$sourceIno", DbText(update.SourceIno ?? current.SourceIno));
        command.Parameters.AddWithValue("$destinationSize", Db(update.DestinationSize ?? current.DestinationSize));
        command.Parameters.AddWithValue("$destinationMtime", Db(update.DestinationMTimeNs ?? current.DestinationMTimeNs));
        command.Parameters.AddWithValue("$destinationDev", DbText(update.DestinationDev ?? current.DestinationDev));
        command.Parameters.AddWithValue("$destinationIno", DbText(update.DestinationIno ?? current.DestinationIno));
        command.Parameters.AddWithValue("$sha", Db(update.DestinationSha256 ?? current.DestinationSha256));
        command.Parameters.AddWithValue("$strategy", Db(update.Strategy ?? current.Strategy));
        // Audit 2026-12-29: a transition into Failed/RecoveryRequired that
        // omits the error must not erase the previously recorded cause.
        var keepError = newState is OperationState.Failed or OperationState.RecoveryRequired;
        command.Parameters.AddWithValue("$errorCode", Db(update.ErrorCode ?? (keepError ? current.ErrorCode : null)));
        command.Parameters.AddWithValue("$errorMessage", Db(update.ErrorMessage ?? (keepError ? current.ErrorMessage : null)));
        command.Parameters.AddWithValue("$updated", _clock().ToString("O"));
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$oldState", ToText(current.State));
        if (command.ExecuteNonQuery() != 1)
            throw new InvalidOperationException($"Concurrent state change for {id}.");
        return GetById(connection, id, transaction)!;
    }

    private static FileOperationRecord? GetById(SqliteConnection connection, string id, SqliteTransaction? transaction)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("Operation ID is required.", nameof(id));
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT {Columns} FROM file_operations WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        return reader.Read() ? Map(reader) : null;
    }

    private static IReadOnlyList<FileOperationRecord> ReadMany(SqliteCommand command)
    {
        var records = new List<FileOperationRecord>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) records.Add(Map(reader));
        return records;
    }

    // Audit 2026-12-29: one malformed journal row (non-numeric dev/ino,
    // corrupt timestamp, unknown state/type, wrong storage type) must degrade
    // that row, not kill ListNonterminal/ListHistory for every operation —
    // startup recovery depends on the list. Unknown state surfaces as
    // RecoveryRequired so recovery handles it visibly instead of looping.
    private static FileOperationRecord Map(SqliteDataReader reader) => new(
        TextOrEmpty(reader, 0),
        ParseOperationType(TextOrEmpty(reader, 1)),
        TextOrEmpty(reader, 2),
        TextOrEmpty(reader, 3),
        ParseOperationState(TextOrEmpty(reader, 4)),
        IntOrNull(reader, 5),
        TextOrNull(reader, 6),
        LongOrNull(reader, 7),
        LongOrNull(reader, 8),
        ULongOrNull(reader, 9),
        ULongOrNull(reader, 10),
        LongOrNull(reader, 11),
        LongOrNull(reader, 12),
        ULongOrNull(reader, 13),
        ULongOrNull(reader, 14),
        TextOrNull(reader, 15),
        TextOrNull(reader, 16),
        TextOrNull(reader, 17),
        TextOrNull(reader, 18),
        TimestampOrMinValue(reader, 19),
        TimestampOrMinValue(reader, 20));

    private static string? TextOrNull(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal)
            ? null
            : Convert.ToString(reader.GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture);

    private static string TextOrEmpty(SqliteDataReader reader, int ordinal) =>
        TextOrNull(reader, ordinal) ?? string.Empty;

    private static int? IntOrNull(SqliteDataReader reader, int ordinal) =>
        LongOrNull(reader, ordinal) is { } value && value is >= int.MinValue and <= int.MaxValue
            ? (int)value
            : null;

    private static long? LongOrNull(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal)) return null;
        var raw = reader.GetValue(ordinal);
        return raw switch
        {
            long l => l,
            int i => i,
            string text when long.TryParse(text, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null
        };
    }

    private static ulong? ULongOrNull(SqliteDataReader reader, int ordinal)
    {
        var text = TextOrNull(reader, ordinal);
        return text is not null &&
               ulong.TryParse(text, System.Globalization.NumberStyles.Integer,
                   System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static DateTimeOffset TimestampOrMinValue(SqliteDataReader reader, int ordinal)
    {
        var text = TextOrNull(reader, ordinal);
        return text is not null &&
               DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
                   System.Globalization.DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : DateTimeOffset.MinValue;
    }

    private static object Db(object? value) => value ?? DBNull.Value;
    private static object DbText(ulong? value) =>
        (object?)value?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? DBNull.Value;

    private static string ToText(OperationType type) => type switch
    {
        OperationType.Move => "MOVE",
        OperationType.Rename => "RENAME",
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    private static OperationType ParseOperationType(string value) => value switch
    {
        "RENAME" => OperationType.Rename,
        // Unknown/legacy type degrades to Move (see Map); recovery revalidates
        // source/destination identity before acting either way.
        _ => OperationType.Move
    };

    private static string ToText(OperationState state) => state switch
    {
        OperationState.Planned => "PLANNED",
        OperationState.Validated => "VALIDATED",
        OperationState.Executing => "EXECUTING",
        OperationState.FsVerified => "FS_VERIFIED",
        OperationState.Committed => "COMMITTED",
        OperationState.Failed => "FAILED",
        OperationState.RecoveryRequired => "RECOVERY_REQUIRED",
        _ => throw new ArgumentOutOfRangeException(nameof(state))
    };

    private static OperationState ParseOperationState(string value) => value switch
    {
        "PLANNED" => OperationState.Planned,
        "VALIDATED" => OperationState.Validated,
        "EXECUTING" => OperationState.Executing,
        "FS_VERIFIED" => OperationState.FsVerified,
        "COMMITTED" => OperationState.Committed,
        "FAILED" => OperationState.Failed,
        "RECOVERY_REQUIRED" => OperationState.RecoveryRequired,
        // Unknown/legacy state surfaces for recovery instead of killing the
        // whole journal read (see Map).
        _ => OperationState.RecoveryRequired
    };
}
