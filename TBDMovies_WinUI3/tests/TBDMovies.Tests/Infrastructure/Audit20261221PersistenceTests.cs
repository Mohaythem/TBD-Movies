using System;
using System.Collections.Immutable;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TBDMovies.Application.External;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Metadata.Contracts;
using TBDMovies.Infrastructure.Metadata.Tmdb;
using TBDMovies.Infrastructure.Persistence;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Microsoft.Data.Sqlite;
using Xunit;

namespace TBDMovies.Tests.Infrastructure;

/// <summary>
/// Regression tests for the 2026-12-21 persistence audit fixes: read-only unit of work is
/// enforced by SQLite with a snapshot transaction, TMDB response bodies are byte-bounded,
/// and restore checkpoints the live WAL (aborting untouched when it cannot) before any swap.
/// </summary>
public sealed class Audit20261221PersistenceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"tbdmovies_audit20261221_{Guid.NewGuid():N}");
    private readonly string _dbPath;
    private readonly string _connectionString;

    public Audit20261221PersistenceTests()
    {
        Directory.CreateDirectory(_directory);
        _dbPath = Path.Combine(_directory, "library.db");
        _connectionString = $"Data Source={_dbPath}";
        new DatabaseMigrator(_connectionString).Migrate();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); } catch { }
    }

    private static MovieCatalogData Movie(string externalId, string title) => new(
        "tmdb", externalId, title, null, 1995, null,
        ImmutableArray<string>.Empty, null, null, null,
        MetadataStatus.NeedsMatch, null, null);

    private void SeedMovieDirect(int id)
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA foreign_keys = ON;
            INSERT INTO movies(id, provider, external_id, title, date_added, created_at, updated_at, genres, metadata_status)
            VALUES ($id, 'tmdb', $id, 'Seed', '2026-01-01', '2026-01-01', '2026-01-01', '[]', 'READY');
            """;
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    private int CountMoviesDirect()
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA foreign_keys = ON;";
            pragma.ExecuteNonQuery();
        }
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM movies;";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    [Fact]
    public void BeginReadOnly_WriteThroughRepository_ThrowsAndPersistsNothing()
    {
        var factory = new CatalogUnitOfWorkFactory(_connectionString);
        using (var readOnly = factory.BeginReadOnly())
        {
            Assert.Throws<SqliteException>(() =>
                readOnly.Movies.Create(Movie("ro_1", "MustNotPersist"), DateTimeOffset.UtcNow));
        }

        Assert.Equal(0, CountMoviesDirect());
    }

    [Fact]
    public void BeginReadOnly_SeesOneSnapshotAcrossConcurrentCommit()
    {
        var factory = new CatalogUnitOfWorkFactory(_connectionString);
        using (var write = factory.Begin())
        {
            write.Movies.Create(Movie("snap_1", "One"), DateTimeOffset.UtcNow);
            write.Commit();
        }

        using (var readOnly = factory.BeginReadOnly())
        {
            Assert.Equal(1, readOnly.Movies.CountAll()); // first read takes the snapshot

            using (var write = factory.Begin())
            {
                write.Movies.Create(Movie("snap_2", "Two"), DateTimeOffset.UtcNow);
                write.Commit();
            }

            Assert.Equal(1, readOnly.Movies.CountAll()); // still the same snapshot
        }

        using var fresh = factory.BeginReadOnly();
        Assert.Equal(2, fresh.Movies.CountAll());
    }

    [Fact]
    public void BeginReadOnly_MissingDatabase_ThrowsWithoutCreatingFile()
    {
        var missingPath = Path.Combine(_directory, "missing.db");
        var factory = new CatalogUnitOfWorkFactory($"Data Source={missingPath}");

        Assert.Throws<SqliteException>(() => factory.BeginReadOnly());
        Assert.False(File.Exists(missingPath));
    }

    private sealed class StubHandler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond());
    }

    private sealed class UnknownLengthContent(long totalBytes) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var chunk = new byte[64 * 1024];
            Array.Fill(chunk, (byte)'x');
            var remaining = totalBytes;
            while (remaining > 0)
            {
                var count = (int)Math.Min(chunk.Length, remaining);
                await stream.WriteAsync(chunk.AsMemory(0, count));
                remaining -= count;
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    [Fact]
    public async Task Tmdb_OversizedDeclaredBody_IsInvalidResponse()
    {
        var handler = new StubHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[10 * 1024 * 1024 + 1])
        });
        using var http = new HttpClient(handler);
        using var client = new TmdbClient(() => "test-token", http);

        var error = await Assert.ThrowsAsync<MetadataServiceException>(
            () => client.SearchMoviesAsync(new MovieSearchQuery("Heat")));
        Assert.Equal(MetadataFailureKind.InvalidResponse, error.Kind);
    }

    [Fact]
    public async Task Tmdb_OversizedStreamedBody_IsInvalidResponse()
    {
        var handler = new StubHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new UnknownLengthContent(11L * 1024 * 1024)
        });
        using var http = new HttpClient(handler);
        using var client = new TmdbClient(() => "test-token", http);

        var error = await Assert.ThrowsAsync<MetadataServiceException>(
            () => client.SearchMoviesAsync(new MovieSearchQuery("Heat")));
        Assert.Equal(MetadataFailureKind.InvalidResponse, error.Kind);
    }

    [Fact]
    public async Task Tmdb_NormalBody_StillParses()
    {
        var handler = new StubHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"results":[]}""", Encoding.UTF8, "application/json")
        });
        using var http = new HttpClient(handler);
        using var client = new TmdbClient(() => "test-token", http);

        var results = await client.SearchMoviesAsync(new MovieSearchQuery("Heat"));
        Assert.Empty(results);
    }

    [Fact]
    public void Restore_SucceedsAndLeavesNoSidecarsOrPreRestore()
    {
        SeedMovieDirect(1);
        var backup = DatabaseSafetyBackup.CreateVerifiedBackup(_connectionString);
        SeedMovieDirect(2);
        Assert.Equal(2, CountMoviesDirect());

        DatabaseSafetyBackup.RestoreFromBackup(backup, _connectionString);

        Assert.Equal(1, CountMoviesDirect());
        Assert.False(File.Exists(_dbPath + ".pre-restore"));
        Assert.False(File.Exists(_dbPath + ".restore-incoming"));
        Assert.False(File.Exists(_dbPath + "-wal") && new FileInfo(_dbPath + "-wal").Length > 0);
    }

    [Fact]
    public void Restore_WhenWalCheckpointBlockedByReader_AbortsLeavingLiveDatabaseUntouched()
    {
        SeedMovieDirect(1);
        var backup = DatabaseSafetyBackup.CreateVerifiedBackup(_connectionString);

        // Committed pages that live only in the WAL, plus a reader holding a snapshot so a
        // truncating checkpoint cannot complete. Restore must abort before deleting the
        // -wal or swapping anything in, not destroy the only copy of movie 2's pages.
        using var writer = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Pooling = false
        }.ToString());
        writer.Open();
        using (var command = writer.CreateCommand())
        {
            command.CommandText = """
                PRAGMA foreign_keys = ON;
                PRAGMA journal_mode = WAL;
                PRAGMA wal_autocheckpoint = 0;
                INSERT INTO movies(id, provider, external_id, title, date_added, created_at, updated_at, genres, metadata_status)
                VALUES (2, 'tmdb', '2', 'WalOnly', '2026-01-01', '2026-01-01', '2026-01-01', '[]', 'READY');
                """;
            command.ExecuteNonQuery();
        }

        Assert.True(File.Exists(_dbPath + "-wal") && new FileInfo(_dbPath + "-wal").Length > 0);

        using var reader = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        reader.Open();
        using var readTransaction = reader.BeginTransaction(deferred: true);
        using (var command = reader.CreateCommand())
        {
            command.Transaction = readTransaction;
            command.CommandText = "SELECT COUNT(*) FROM movies;";
            Assert.Equal(2, Convert.ToInt32(command.ExecuteScalar()));
        }

        Assert.Throws<DatabaseBackupException>(
            () => DatabaseSafetyBackup.RestoreFromBackup(backup, _connectionString));

        readTransaction.Rollback();
        reader.Close();
        writer.Close();

        // Backup was not applied and the WAL-only movie survived the aborted restore.
        Assert.Equal(2, CountMoviesDirect());
    }
}
