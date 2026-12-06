using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace TBDMovies.Infrastructure.Persistence;

/// <summary>
/// Serialises every catalog and personal-library write against a given database file inside this
/// process. SQLite permits one writer at a time; TBDMovies opens catalog work and personal-library
/// work on independent connections that each take an IMMEDIATE (write-lock) transaction, so the two
/// competed for the single writer slot. SQLite's own busy handling is unfair and its wait is bounded
/// by Microsoft.Data.Sqlite's command timeout rather than by <c>PRAGMA busy_timeout</c>, so a burst
/// of catalog writes could starve a "Mark Watched" write until it failed with "database is locked".
/// A fair in-process gate keyed by the database path removes that contention entirely: writers queue
/// here instead of colliding at the SQLite layer. Reads that do not take the write lock are not gated.
/// </summary>
internal static class DatabaseWriteGate
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new();

#if DEBUG
    // Developer tripwire (SEC-I2): acquisition is documented as non-reentrant for a given database
    // and TBDMovies never nests one gated scope for the same DB inside another, so a thread that
    // acquires the same gate while already holding it is a latent self-deadlock. Holding DB A while
    // entering DB B is permitted when keyed per canonical DB key. Debug builds fail fast on same-DB
    // re-entrancy; Release builds compile this tracking away entirely (zero overhead on the hot path).
    // Known blind spot: async re-entrancy across thread-pool threads is not observed by a
    // thread-local; the synchronous call-site contract is what this guards.
    private static readonly ThreadLocal<HashSet<string>> DebugHeldKeys = new(() => new HashSet<string>(StringComparer.Ordinal));
#endif

    /// <summary>
    /// Blocks until this process's writer slot for <paramref name="connectionString" />'s database is
    /// free, then returns a token that releases it on <see cref="IDisposable.Dispose" />. Acquisition
    /// is not re-entrant for the same database: a thread that already holds a gate must not acquire
    /// that same gate again.
    /// </summary>
    public static IDisposable Enter(string connectionString)
    {
        var key = KeyFor(connectionString);
        var gate = Gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));

#if DEBUG
        var held = DebugHeldKeys.Value!;
        if (!held.Add(key))
        {
            throw new InvalidOperationException(
                "DatabaseWriteGate.Enter was acquired re-entrantly on this thread for the same database. Gated scopes are not nestable; see DatabaseWriteGate doc comment.");
        }

        try
        {
            gate.Wait();
        }
        catch
        {
            held.Remove(key);
            throw;
        }

        return new Releaser(gate, key);
#else
        gate.Wait();
        return new Releaser(gate);
#endif
    }

    internal static string KeyFor(string connectionString)
    {
        try
        {
            var dataSource = new SqliteConnectionStringBuilder(connectionString).DataSource;
            if (string.IsNullOrWhiteSpace(dataSource)) return connectionString;
            if (dataSource == ":memory:" || dataSource.StartsWith("file::memory:", StringComparison.OrdinalIgnoreCase))
                return connectionString;

            var pathPart = dataSource;
            if (dataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                var queryIdx = dataSource.IndexOfAny(['?', '#']);
                var uriWithoutQuery = queryIdx >= 0 ? dataSource[..queryIdx] : dataSource;
                if (Uri.TryCreate(uriWithoutQuery, UriKind.Absolute, out var uri) && uri.IsFile && !string.IsNullOrWhiteSpace(uri.LocalPath))
                {
                    pathPart = uri.LocalPath;
                }
                else
                {
                    pathPart = uriWithoutQuery["file:".Length..];
                }
            }

            return Path.GetFullPath(pathPart).ToLowerInvariant();
        }
        catch
        {
            return connectionString;
        }
    }

    private sealed class Releaser : IDisposable
    {
        private SemaphoreSlim? _gate;
#if DEBUG
        private readonly string _key;
        public Releaser(SemaphoreSlim gate, string key)
        {
            _gate = gate;
            _key = key;
        }
#else
        public Releaser(SemaphoreSlim gate) => _gate = gate;
#endif

        public void Dispose()
        {
            var gate = Interlocked.Exchange(ref _gate, null);
            if (gate is null) return;
#if DEBUG
            DebugHeldKeys.Value?.Remove(_key);
#endif
            gate.Release();
        }
    }
}
