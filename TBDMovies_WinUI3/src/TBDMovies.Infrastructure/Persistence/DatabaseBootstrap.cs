using Microsoft.Data.Sqlite;

namespace TBDMovies.Infrastructure.Persistence;

/// <summary>
/// Database connection pool lifecycle helpers.
/// </summary>
public static class DatabaseBootstrap
{
    /// <summary>
    /// Returns every pooled connection to the operating system.
    /// <para>
    /// Microsoft.Data.Sqlite pools connections, so closing one does not necessarily close the file
    /// handle behind it. While any handle is open SQLite cannot check-point and remove the write-ahead
    /// log, which leaves a stub database file next to a growing <c>-wal</c>. A host calls this once,
    /// after it has disposed everything it owns, to make the last close a real last close.
    /// </para>
    /// </summary>
    public static void ReleasePooledConnections()
    {
        SqliteConnection.ClearAllPools();
        SqliteConnections.ClearWalCache();
    }
}
