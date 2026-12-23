using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.External;
using TBDMovies.Application.Repositories;
using TBDMovies.Domain.Library.Personal;
using TBDMovies.Infrastructure.Metadata.Cache;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using TBDMovies.Infrastructure.Security;
using Xunit;

namespace TBDMovies.Tests.Infrastructure;

/// <summary>
/// Regression tests for the 2026-12-22 slice-D persistence/security audit fixes.
/// </summary>
public sealed class Audit20261222PersistenceTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), $"tbdmovies_audit20261222_{Guid.NewGuid():N}");
    private readonly string _connectionString;

    public Audit20261222PersistenceTests()
    {
        Directory.CreateDirectory(_directory);
        _connectionString = $"Data Source={Path.Combine(_directory, "library.db")}";
        new DatabaseMigrator(_connectionString).Migrate();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); } catch { }
    }

    private void Exec(string sql, params (string Name, object Value)[] parameters)
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        command.ExecuteNonQuery();
    }

    private long ScalarLong(string sql)
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private void SeedMovie(int id, string provider, string externalId) =>
        Exec("""
            INSERT INTO movies(id, provider, external_id, title, date_added, created_at, updated_at, genres, metadata_status)
            VALUES ($id, $provider, $external, 'Seed', '2026-01-01', '2026-01-01', '2026-01-01', '[]', 'READY');
            """, ("$id", id), ("$provider", provider), ("$external", externalId));

    [Fact]
    public void AddCloudMedia_MergesDuplicateLocalRowWithSameTmdbId_InsteadOfUniqueViolation()
    {
        var repo = new PersonalLibraryRepository(_connectionString);
        var listId = repo.CreateCustomList("Audit", DateTimeOffset.UtcNow);
        SeedMovie(1, "tmdb", "555");
        SeedMovie(2, "local", "other");
        // Local row for the TMDB movie (tmdb_id not yet stamped) plus a duplicate
        // local row already carrying tmdb_id 555.
        Exec("INSERT INTO custom_list_members(list_id, media_kind, tmdb_id, movie_id, added_at) VALUES ($l, 'MOVIE', NULL, 1, '2026-01-01');",
            ("$l", listId));
        Exec("INSERT INTO custom_list_members(list_id, media_kind, tmdb_id, movie_id, added_at) VALUES ($l, 'MOVIE', 555, 2, '2026-01-01');",
            ("$l", listId));

        repo.AddCloudMediaToCustomList(listId, CustomListMediaKind.Movie, 555, DateTimeOffset.UtcNow);

        Assert.Equal(1, ScalarLong($"SELECT COUNT(*) FROM custom_list_members WHERE list_id = {listId};"));
        Assert.Equal(1, ScalarLong(
            $"SELECT COUNT(*) FROM custom_list_members WHERE list_id = {listId} AND movie_id = 1 AND tmdb_id = 555;"));
    }

    [Fact]
    public void Migrator_RejectsTargetBelowCurrentVersion()
    {
        Assert.Throws<InvalidOperationException>(
            () => new DatabaseMigrator(_connectionString).Migrate(DatabaseMigrator.LatestVersion - 1));
        // Same-version migrate stays a no-op success.
        new DatabaseMigrator(_connectionString).Migrate(DatabaseMigrator.LatestVersion);
    }

    [Fact]
    public void RemoveDeletedMediaFiles_SkipsPathThatExistsOnDiskAgain()
    {
        var mediaDir = Path.Combine(_directory, "media");
        Directory.CreateDirectory(mediaDir);
        var backOnDisk = Path.Combine(mediaDir, "Back.mkv");
        var stillDeleted = Path.Combine(mediaDir, "Gone.mkv");
        File.WriteAllText(backOnDisk, "bytes");
        SeedMovie(1, "tmdb", "777");
        foreach (var path in new[] { backOnDisk, stillDeleted })
        {
            Exec("""
                INSERT INTO media_files(movie_id, current_path, path_key, file_size, status, discovered_at, last_seen_at)
                VALUES (1, $path, $key, 5, 'PRESENT', '2026-01-01', '2026-01-01');
                """, ("$path", path), ("$key", Path.GetFullPath(path).ToUpperInvariant()));
        }

        var repo = new StorageAnalysisRepository(_connectionString);
        var deleted = repo.RemoveDeletedMediaFiles(new[] { backOnDisk, stillDeleted });

        // Only the still-missing file's row may go; the reappeared file keeps its row.
        Assert.Equal(1, deleted);
        Assert.Equal(1, ScalarLong("SELECT COUNT(*) FROM media_files;"));
    }

    [Fact]
    public void ClearCatalog_RefusedByUnresolvedOperation_WritesNoBackup()
    {
        SeedMovie(1, "tmdb", "888");
        Exec("""
            INSERT INTO file_operations(id, operation_type, source_path, destination_path, state, created_at, updated_at)
            VALUES ('op-audit-1', 'MOVE', 'a.mkv', 'b.mkv', 'PLANNED', '2026-01-01', '2026-01-01');
            """);
        var backupsBefore = Directory.Exists(Path.Combine(_directory, "backups"))
            ? Directory.GetFiles(Path.Combine(_directory, "backups"), "*.db").Length
            : 0;

        Assert.Throws<InvalidOperationException>(
            () => new LibraryMaintenanceRepository(_connectionString).ClearCatalog());

        var backupsAfter = Directory.Exists(Path.Combine(_directory, "backups"))
            ? Directory.GetFiles(Path.Combine(_directory, "backups"), "*.db").Length
            : 0;
        Assert.Equal(backupsBefore, backupsAfter);
        Assert.Equal(1, ScalarLong("SELECT COUNT(*) FROM movies;"));
    }

    private sealed class MemorySettings : ISettingsRepository
    {
        private readonly Dictionary<string, string> _values = new();
        public string? Get(string key) => _values.TryGetValue(key, out var value) ? value : null;
        public void Set(string key, string value, DateTimeOffset updatedAt) => _values[key] = value;
        public void Delete(string key) => _values.Remove(key);
    }

    private sealed class EmptyTmdbStore : ITmdbCredentialStore
    {
        public string? Read() => null;
        public void Write(string credential) { }
        public void Delete() { }
    }

    [Fact]
    public void TmdbLegacyDpapi_UnprotectFailure_PreservesRowForRetry()
    {
        var settings = new MemorySettings();
        settings.Set(WindowsTmdbCredentialStore.LegacyDpapiSettingsKey, "cipher", DateTimeOffset.UtcNow);

        var migrated = WindowsTmdbCredentialStore.MigrateLegacyDpapiCore(
            settings,
            new EmptyTmdbStore(),
            (string? _, byte[] _, out string? plaintext) =>
            {
                plaintext = null;
                return DpapiDecryptStatus.UnprotectFailed;
            });

        Assert.False(migrated);
        Assert.Equal("cipher", settings.Get(WindowsTmdbCredentialStore.LegacyDpapiSettingsKey));
    }

    [Fact]
    public void TryDecryptDpapiCore_DistinguishesCorruptBase64FromUnprotectFailure()
    {
        var corrupt = WindowsCredentialVault.TryDecryptDpapiCore(
            "!!!not-base64!!!",
            Array.Empty<byte>(),
            static (_, _) => throw new CryptographicException("must not be called"),
            out var corruptPlain);
        Assert.Equal(DpapiDecryptStatus.CorruptOrUnreadable, corrupt);
        Assert.Null(corruptPlain);

        var validBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("blob"));
        var failed = WindowsCredentialVault.TryDecryptDpapiCore(
            validBase64,
            Array.Empty<byte>(),
            static (_, _) => throw new CryptographicException("dpapi unavailable"),
            out var failedPlain);
        Assert.Equal(DpapiDecryptStatus.UnprotectFailed, failed);
        Assert.Null(failedPlain);
    }

    [Fact]
    public void DiskPosterCache_StaleIndexEntryIsEvicted_AndStaleTempsSwept()
    {
        var cacheDir = Path.Combine(_directory, "posters");
        using var cache = new DiskPosterCache(cacheDir);
        var poster = Path.Combine(cacheDir, "tmdb_poster.jpg");
        File.WriteAllBytes(poster, new byte[200]);
        Assert.Equal(Path.GetFullPath(poster), cache.GetCachedPosterPath("TMDB", "/poster.jpg"));

        File.Delete(poster);
        Assert.Null(cache.GetCachedPosterPath("TMDB", "/poster.jpg"));

        var staleTemp = Path.Combine(cacheDir, ".tmp_deadbeef.tmp");
        File.WriteAllBytes(staleTemp, new byte[10]);
        File.SetLastWriteTimeUtc(staleTemp, DateTime.UtcNow.AddHours(-2));
        var freshTemp = Path.Combine(cacheDir, ".tmp_live.tmp");
        File.WriteAllBytes(freshTemp, new byte[10]);

        var pruned = cache.PruneToSize();

        Assert.True(pruned >= 1);
        Assert.False(File.Exists(staleTemp));
        Assert.True(File.Exists(freshTemp));
    }
}
