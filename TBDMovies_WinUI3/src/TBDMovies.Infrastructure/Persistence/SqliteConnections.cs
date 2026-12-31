using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Diagnostics;

namespace TBDMovies.Infrastructure.Persistence;

internal static class SqliteConnections
{
    private static readonly ConcurrentDictionary<string, byte> WalInitializedPaths = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    // Paths whose WAL failure was already recorded, so a database that can never
    // enter WAL does not spam the diagnostics log on every connection.
    private static readonly ConcurrentDictionary<string, byte> WalFailureRecordedPaths = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private const string ReadOnlyPragmas = """
        PRAGMA foreign_keys = ON;
        PRAGMA secure_delete = ON;
        PRAGMA busy_timeout = 10000;
        PRAGMA cache_size = -64000;
        PRAGMA mmap_size = 268435456;
        PRAGMA temp_store = MEMORY;
        """;

    private const string ReadWritePragmas = """
        PRAGMA foreign_keys = ON;
        PRAGMA synchronous = NORMAL;
        PRAGMA secure_delete = ON;
        PRAGMA busy_timeout = 10000;
        PRAGMA cache_size = -64000;
        PRAGMA mmap_size = 268435456;
        PRAGMA temp_store = MEMORY;
        """;

    internal static void ClearWalCache()
    {
        WalInitializedPaths.Clear();
        WalFailureRecordedPaths.Clear();
    }

    internal static bool IsWalMode(string? journalMode) =>
        string.Equals(journalMode, "wal", StringComparison.OrdinalIgnoreCase);

    internal static bool IsWalInitializedForPath(string path) =>
        WalInitializedPaths.ContainsKey(Path.GetFullPath(path));

    internal static SqliteConnection Open(string connectionString)
    {
        var isReadOnly = false;
        string? cacheKey = null;
        try
        {
            var builder = new SqliteConnectionStringBuilder(connectionString);
            isReadOnly = builder.Mode == SqliteOpenMode.ReadOnly;
            if (!isReadOnly && builder.Mode != SqliteOpenMode.Memory)
            {
                var dataSource = builder.DataSource;
                if (!string.IsNullOrWhiteSpace(dataSource)
                    && !string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase)
                    && !dataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                {
                    cacheKey = Path.GetFullPath(dataSource);
                }
            }
        }
        catch
        {
            // Fallback to standard pragma block if connection string is non-standard.
        }

        var skipWalPragma = false;
        if (!isReadOnly && cacheKey is not null)
        {
            if (File.Exists(cacheKey))
            {
                skipWalPragma = WalInitializedPaths.ContainsKey(cacheKey);
            }
            else
            {
                WalInitializedPaths.TryRemove(cacheKey, out _);
                WalFailureRecordedPaths.TryRemove(cacheKey, out _);
            }
        }

        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            using (var command = connection.CreateCommand())
            {
                command.CommandText = isReadOnly ? ReadOnlyPragmas : ReadWritePragmas;
                command.ExecuteNonQuery();
            }

            if (!isReadOnly && !skipWalPragma)
            {
                // A-M1: PRAGMA journal_mode = WAL reports the mode actually in
                // effect; it can silently stay DELETE (locked by another process,
                // read-only/network filesystem). Only cache the path as
                // WAL-initialized when SQLite confirms "wal", otherwise every
                // later connection would skip the pragma and the database would
                // stay in DELETE mode for the whole process lifetime.
                string? journalMode;
                using (var walCommand = connection.CreateCommand())
                {
                    walCommand.CommandText = "PRAGMA journal_mode = WAL;";
                    journalMode = walCommand.ExecuteScalar() as string;
                }

                if (cacheKey is not null)
                {
                    if (IsWalMode(journalMode))
                    {
                        WalInitializedPaths.TryAdd(cacheKey, 0);
                        WalFailureRecordedPaths.TryRemove(cacheKey, out _);
                    }
                    else if (WalFailureRecordedPaths.TryAdd(cacheKey, 0))
                    {
                        SecurityDiagnostics.Record(
                            "SqliteConnections",
                            $"Database did not enter WAL journal mode (reported '{journalMode ?? "null"}'); will retry on the next connection.",
                            Path.GetDirectoryName(cacheKey));
                    }
                }
            }

            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}
