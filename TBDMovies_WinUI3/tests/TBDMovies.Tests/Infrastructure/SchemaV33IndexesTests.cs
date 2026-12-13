using System;
using System.Collections.Immutable;
using System.IO;
using Microsoft.Data.Sqlite;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Shows;
using TBDMovies.Infrastructure.Persistence;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Xunit;

namespace TBDMovies.Tests.Infrastructure;

public sealed class SchemaV33IndexesTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 4, 15, 12, 0, 0, TimeSpan.Zero);

    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly string _connectionString;

    public SchemaV33IndexesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"tbd_v33_idx_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "library.db");
        _connectionString = new SqliteConnectionStringBuilder { DataSource = _dbPath }.ToString();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup of temp directory.
        }
    }

    [Fact]
    public void Migrate_ReachesVersion33_AndCreatesAllFourHotQueryIndexes()
    {
        Assert.Equal(33, DatabaseMigrator.LatestVersion);

        new DatabaseMigrator(_connectionString).Migrate();

        using var connection = TestDb.OpenForeignKeysOn(_connectionString);
        Assert.Equal(33L, ScalarLong(connection, "PRAGMA user_version;"));

        var expectedIndexes = new[]
        {
            "idx_tv_episodes_air_date",
            "idx_media_files_status",
            "idx_file_operations_created_id",
            "idx_localized_metadata_type_lang_entity"
        };

        foreach (var indexName in expectedIndexes)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = $name;";
            cmd.Parameters.AddWithValue("$name", indexName);
            Assert.Equal(1L, Convert.ToInt64(cmd.ExecuteScalar()));
        }
    }

    [Fact]
    public void Migrate_FromV32ToV33_CreatesHotQueryIndexes()
    {
        var migrator = new DatabaseMigrator(_connectionString);
        migrator.Migrate(32);

        using (var before = TestDb.OpenForeignKeysOn(_connectionString))
        {
            Assert.Equal(32L, ScalarLong(before, "PRAGMA user_version;"));
        }

        migrator.Migrate();

        using var after = TestDb.OpenForeignKeysOn(_connectionString);
        Assert.Equal(33L, ScalarLong(after, "PRAGMA user_version;"));

        foreach (var indexName in new[]
        {
            "idx_tv_episodes_air_date",
            "idx_media_files_status",
            "idx_file_operations_created_id",
            "idx_localized_metadata_type_lang_entity"
        })
        {
            using var cmd = after.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = $name;";
            cmd.Parameters.AddWithValue("$name", indexName);
            Assert.Equal(1L, Convert.ToInt64(cmd.ExecuteScalar()));
        }
    }

    [Fact]
    public void MovieRepository_GetByExternalId_MatchesProviderCaseInsensitively()
    {
        new DatabaseMigrator(_connectionString).Migrate();

        int inceptionId;
        int interstellarId;
        using (var uow = new CatalogUnitOfWork(_connectionString))
        {
            inceptionId = uow.Movies.Create(
                new MovieCatalogData(
                    provider: "tmdb",
                    externalId: "27205",
                    title: "Inception",
                    originalTitle: "Inception",
                    year: 2010,
                    overview: "Dream heist.",
                    genres: ImmutableArray.Create("Sci-Fi"),
                    runtimeMinutes: 148,
                    rating: 8.8,
                    posterReference: null,
                    metadataStatus: MetadataStatus.Ready),
                Now).Id;

            interstellarId = uow.Movies.Create(
                new MovieCatalogData(
                    provider: "TMDB",
                    externalId: "157336",
                    title: "Interstellar",
                    originalTitle: "Interstellar",
                    year: 2014,
                    overview: "Wormhole journey.",
                    genres: ImmutableArray.Create("Sci-Fi"),
                    runtimeMinutes: 169,
                    rating: 8.6,
                    posterReference: null,
                    metadataStatus: MetadataStatus.Ready),
                Now).Id;

            uow.Commit();
        }

        using var connection = TestDb.OpenForeignKeysOn(_connectionString);
        var repo = new MovieRepository(connection);

        var upperLookup = repo.GetByExternalId("TMDB", "27205");
        Assert.NotNull(upperLookup);
        Assert.Equal(inceptionId, upperLookup.Id);

        var mixedLookup = repo.GetByExternalId("TmDb", "27205");
        Assert.NotNull(mixedLookup);
        Assert.Equal(inceptionId, mixedLookup.Id);

        var lowerLookup = repo.GetByExternalId("tmdb", "157336");
        Assert.NotNull(lowerLookup);
        Assert.Equal(interstellarId, lowerLookup.Id);

        Assert.Null(repo.GetByExternalId("tmdb", "999999"));
        Assert.Null(repo.GetByExternalId("imdb", "27205"));
    }

    [Fact]
    public void TvShowRepository_GetByExternalId_MatchesProviderCaseInsensitively()
    {
        new DatabaseMigrator(_connectionString).Migrate();

        int breakingBadId;
        int gameOfThronesId;
        using (var uow = new CatalogUnitOfWork(_connectionString))
        {
            breakingBadId = uow.TvShows.Create(
                new TvShowCatalogData(
                    provider: "tmdb",
                    externalId: "1396",
                    title: "Breaking Bad",
                    metadataStatus: MetadataStatus.Ready),
                Now).Id;

            gameOfThronesId = uow.TvShows.Create(
                new TvShowCatalogData(
                    provider: "TMDB",
                    externalId: "1399",
                    title: "Game of Thrones",
                    metadataStatus: MetadataStatus.Ready),
                Now).Id;

            uow.Commit();
        }

        using var connection = TestDb.OpenForeignKeysOn(_connectionString);
        var repo = new TvShowRepository(connection);

        var upperLookup = repo.GetByExternalId("TMDB", "1396");
        Assert.NotNull(upperLookup);
        Assert.Equal(breakingBadId, upperLookup.Id);

        var mixedLookup = repo.GetByExternalId("TmDb", "1396");
        Assert.NotNull(mixedLookup);
        Assert.Equal(breakingBadId, mixedLookup.Id);

        var lowerLookup = repo.GetByExternalId("tmdb", "1399");
        Assert.NotNull(lowerLookup);
        Assert.Equal(gameOfThronesId, lowerLookup.Id);

        Assert.Null(repo.GetByExternalId("tmdb", "999999"));
        Assert.Null(repo.GetByExternalId("imdb", "1396"));
    }

    [Fact]
    public void SqliteConnections_Open_PreservesForeignKeysAndWalAcrossRepeatedOpens()
    {
        SqliteConnections.ClearWalCache();

        // First open creates the file and initializes WAL mode.
        using (var first = SqliteConnections.Open(_connectionString))
        {
            Assert.Equal(1L, ScalarLong(first, "PRAGMA foreign_keys;"));
            Assert.Equal(1L, ScalarLong(first, "PRAGMA secure_delete;"));
            Assert.Equal("wal", ScalarString(first, "PRAGMA journal_mode;"));
        }

        // Second open hits the cached WAL fast-path while keeping foreign_keys=1 and WAL active.
        using (var second = SqliteConnections.Open(_connectionString))
        {
            Assert.Equal(1L, ScalarLong(second, "PRAGMA foreign_keys;"));
            Assert.Equal(1L, ScalarLong(second, "PRAGMA secure_delete;"));
            Assert.Equal("wal", ScalarString(second, "PRAGMA journal_mode;"));
        }

        // In-memory databases always apply pragmas without polluting the file path cache.
        using (var memory = SqliteConnections.Open("Data Source=:memory:"))
        {
            Assert.Equal(1L, ScalarLong(memory, "PRAGMA foreign_keys;"));
            Assert.Equal(1L, ScalarLong(memory, "PRAGMA secure_delete;"));
        }

        // Deleting and recreating the DB file at the same path must re-apply WAL mode.
        SqliteConnection.ClearAllPools();
        File.Delete(_dbPath);
        if (File.Exists(_dbPath + "-wal")) File.Delete(_dbPath + "-wal");
        if (File.Exists(_dbPath + "-shm")) File.Delete(_dbPath + "-shm");

        using (var recreated = SqliteConnections.Open(_connectionString))
        {
            Assert.Equal(1L, ScalarLong(recreated, "PRAGMA foreign_keys;"));
            Assert.Equal("wal", ScalarString(recreated, "PRAGMA journal_mode;"));
        }
    }

    [Fact]
    public void SqliteConnections_Open_ReappliesWalAfterInPlaceBackupRestore()
    {
        new DatabaseMigrator(_connectionString).Migrate();
        SqliteConnections.ClearWalCache();

        string backupPath;
        using (var live = SqliteConnections.Open(_connectionString))
        {
            Assert.Equal("wal", ScalarString(live, "PRAGMA journal_mode;"));
            backupPath = DatabaseSafetyBackup.CreateVerifiedBackup(
                live, _connectionString, DatabaseMigrator.LatestVersion, "v33-wal-test");
        }

        // Restore replaces the live DB file in-place with a DELETE-mode backup file.
        DatabaseSafetyBackup.RestoreFromBackup(backupPath, _connectionString);

        using var reopened = SqliteConnections.Open(_connectionString);
        Assert.Equal(1L, ScalarLong(reopened, "PRAGMA foreign_keys;"));
        Assert.Equal("wal", ScalarString(reopened, "PRAGMA journal_mode;"));
    }

    private static long ScalarLong(SqliteConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static string ScalarString(SqliteConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar())?.ToLowerInvariant() ?? string.Empty;
    }
}
