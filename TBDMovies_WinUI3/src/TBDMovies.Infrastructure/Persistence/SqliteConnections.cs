using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;

namespace TBDMovies.Infrastructure.Persistence;

internal static class SqliteConnections
{
    private static readonly ConcurrentDictionary<string, byte> WalInitializedPaths = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private const string ReadOnlyPragmas = """
        PRAGMA foreign_keys = ON;
        PRAGMA secure_delete = ON;
        PRAGMA busy_timeout = 10000;
        PRAGMA cache_size = -64000;
        PRAGMA mmap_size = 268435456;
        PRAGMA temp_store = MEMORY;
        """;

    private const string ReadWriteInitialPragmas = """
        PRAGMA foreign_keys = ON;
        PRAGMA journal_mode = WAL;
        PRAGMA synchronous = NORMAL;
        PRAGMA secure_delete = ON;
        PRAGMA busy_timeout = 10000;
        PRAGMA cache_size = -64000;
        PRAGMA mmap_size = 268435456;
        PRAGMA temp_store = MEMORY;
        """;

    private const string ReadWriteCachedPragmas = """
        PRAGMA foreign_keys = ON;
        PRAGMA synchronous = NORMAL;
        PRAGMA secure_delete = ON;
        PRAGMA busy_timeout = 10000;
        PRAGMA cache_size = -64000;
        PRAGMA mmap_size = 268435456;
        PRAGMA temp_store = MEMORY;
        """;

    internal static void ClearWalCache() => WalInitializedPaths.Clear();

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
            }
        }

        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = isReadOnly
                ? ReadOnlyPragmas
                : (skipWalPragma ? ReadWriteCachedPragmas : ReadWriteInitialPragmas);
            command.ExecuteNonQuery();

            if (!isReadOnly && !skipWalPragma && cacheKey is not null)
            {
                WalInitializedPaths.TryAdd(cacheKey, 0);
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
