using System.Collections.Immutable;
using System.Net;
using System.Net.Http;
using System.Reflection;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Services;
using TBDMovies.Application.Trakt;
using TBDMovies.Domain.Core.Operations;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Shows;
using TBDMovies.FileSystem.Subtitles;
using TBDMovies.Infrastructure.Metadata.Cache;
using TBDMovies.Infrastructure.Persistence;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using TBDMovies.Tests.Application;
using Xunit;

namespace TBDMovies.Tests.Infrastructure;

/// <summary>
/// 2026-12-27 slice 2 (backend): S7 scrub sidecar rename-aside, S8
/// File.Exists out of the write gate, S9 subtitle ordinal vs media stem,
/// S10 CatalogUnitOfWork.Dispose log-and-swallow, S11 CSV TryApply
/// diagnostics, S12 quarantine cap, S15 ReversedBy, C-M1 orphaned
/// personal_ratings/localized_metadata, C-M2 device-auth vs refresh
/// rotation, C-M3 DiskPosterCache Clear/Dispose cancelling in-flight
/// downloads, C-M4 GetAccessToken fast-path generation recheck, and the
/// C-L4/L5/L6/L10a poster/auth lows. S13 (AppServices CTS capture) is
/// UI-only and covered by source inspection, no unit seam.
/// </summary>
public sealed class Audit20261227Slice2Tests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"tbdmovies_slice2_20261227_{Guid.NewGuid():N}");
    private readonly string _dbPath;
    private readonly string _cs;
    private readonly PersonalLibraryRepository _personal;

    public Audit20261227Slice2Tests()
    {
        Directory.CreateDirectory(_dir);
        _dbPath = Path.Combine(_dir, "library.db");
        _cs = $"Data Source={_dbPath}";
        new DatabaseMigrator(_cs).Migrate();
        _personal = new PersonalLibraryRepository(_cs);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        SqliteConnections.ClearWalCache();
        try { Directory.Delete(_dir, true); } catch { }
    }

    private void Exec(string sql, params (string Name, object Value)[] parameters)
    {
        using var connection = SqliteConnections.Open(_cs);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        command.ExecuteNonQuery();
    }

    private long ScalarLong(string sql)
    {
        using var connection = SqliteConnections.Open(_cs);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private int SeedMovie(string externalId, string title = "Movie")
    {
        using var connection = SqliteConnections.Open(_cs);
        return new MovieRepository(connection).Create(new MovieCatalogData(
            provider: "tmdb", externalId: externalId, title: title, originalTitle: null, year: 2026,
            overview: null, genres: ImmutableArray<string>.Empty, runtimeMinutes: 100, rating: null,
            posterReference: null, metadataStatus: MetadataStatus.Ready), Now).Id;
    }

    // ------------------------------------------------------------- S9

    [Fact]
    public void SubtitleOrdinal_TitleNumberIsNotOrdinal_PrimaryWins()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_dir, "subs")).FullName;
        foreach (var name in new[]
                 {
                     "Apollo.13.mkv", "Apollo.13.ar.srt", "Apollo.13.2.ar.srt",
                     "Movie.mkv", "Movie.ar.srt", "Movie.2.full.ar.srt", "Movie.2.signs.ar.srt",
                     // Review #12: ordinal in the middle of the suffix.
                     "Movie.ar.2.forced.srt", "Movie.forced.2.ar.srt",
                     // Two ordinal tokens: not a duplicate ordinal.
                     "Movie.2.3.ar.srt",
                     "Film.2024.mkv", "Film.2024.ar.srt", "Film.2024.2.ar.srt",
                 })
        {
            File.WriteAllText(Path.Combine(dir, name), string.Empty);
        }

        var service = new SubtitleDiscoveryService();

        var apollo = service.DetectSubtitles(Path.Combine(dir, "Apollo.13.mkv"));
        Assert.Equal(0, apollo.Single(s => s.FileName == "Apollo.13.ar.srt").DuplicateOrdinal);
        Assert.Equal(2, apollo.Single(s => s.FileName == "Apollo.13.2.ar.srt").DuplicateOrdinal);
        Assert.Equal(
            Path.Combine(dir, "Apollo.13.ar.srt"),
            SubtitleDiscoveryService.SelectPreferredSubtitlePath(apollo, "ar"));

        var movie = service.DetectSubtitles(Path.Combine(dir, "Movie.mkv"));
        Assert.Equal(2, movie.Single(s => s.FileName == "Movie.2.full.ar.srt").DuplicateOrdinal);
        Assert.Equal(2, movie.Single(s => s.FileName == "Movie.2.signs.ar.srt").DuplicateOrdinal);
        Assert.Equal(2, movie.Single(s => s.FileName == "Movie.ar.2.forced.srt").DuplicateOrdinal);
        Assert.Equal(2, movie.Single(s => s.FileName == "Movie.forced.2.ar.srt").DuplicateOrdinal);
        Assert.Equal(0, movie.Single(s => s.FileName == "Movie.2.3.ar.srt").DuplicateOrdinal);
        Assert.Equal(
            Path.Combine(dir, "Movie.ar.srt"),
            SubtitleDiscoveryService.SelectPreferredSubtitlePath(movie, "ar"));

        var film = service.DetectSubtitles(Path.Combine(dir, "Film.2024.mkv"));
        Assert.Equal(0, film.Single(s => s.FileName == "Film.2024.ar.srt").DuplicateOrdinal);
        Assert.Equal(2, film.Single(s => s.FileName == "Film.2024.2.ar.srt").DuplicateOrdinal);
        Assert.Equal(
            Path.Combine(dir, "Film.2024.ar.srt"),
            SubtitleDiscoveryService.SelectPreferredSubtitlePath(film, "ar"));
    }

    // ------------------------------------------------------------- S15

    [Fact]
    public void GetOperationDetails_FailedReversal_IsNotReversedBy()
    {
        FileOperationRecord Record(string id, OperationState state, string? reverses = null) => new(
            Id: id, OperationType: OperationType.Move, Source: "a.mkv", Destination: "b.mkv",
            State: state, MediaFileId: null, ReversesOperationId: reverses,
            SourceSize: null, SourceMTimeNs: null, SourceDev: null, SourceIno: null,
            DestinationSize: null, DestinationMTimeNs: null, DestinationDev: null, DestinationIno: null,
            DestinationSha256: null, Strategy: null, ErrorCode: null, ErrorMessage: null,
            CreatedAt: Now, UpdatedAt: Now);

        var store = new FakeOperationStore(
        [
            Record("orig", OperationState.Committed),
            Record("failed-undo", OperationState.Failed, reverses: "orig"),
        ]);
        var service = new OperationHistoryService(store);
        Assert.Null(service.GetOperationDetails("orig").ReversedBy);

        store.Records.Add(Record("live-undo", OperationState.Committed, reverses: "orig"));
        Assert.Equal("live-undo", service.GetOperationDetails("orig").ReversedBy);
    }

    private sealed class FakeOperationStore(List<FileOperationRecord> records) : IFileOperationStore
    {
        public List<FileOperationRecord> Records { get; } = records;
        public FileOperationRecord? GetById(string id) => Records.FirstOrDefault(r => r.Id == id);
        public IReadOnlyList<FileOperationRecord> ListHistory(int limit = 50, int offset = 0) =>
            Records.Skip(offset).Take(limit).ToArray();
        public IReadOnlyList<FileOperationRecord> ListNonterminal() => [];
        public FileOperationRecord Create(FileOperationPlan plan, DateTimeOffset now) =>
            throw new NotSupportedException();
        public FileOperationRecord Transition(string id, OperationState state, OperationUpdate? update = null) =>
            throw new NotSupportedException();
        public FileOperationRecord CommitVerified(string id) => throw new NotSupportedException();
    }

    // ------------------------------------------------------------- S10

    [Fact]
    public void CatalogUnitOfWork_Dispose_NeverMasksBodyExceptionOrCommit()
    {
        var factory = new CatalogUnitOfWorkFactory(_cs);

        // Body exception propagates unchanged even though Dispose rolls back.
        var body = Assert.Throws<InvalidOperationException>((Action)(() =>
        {
            using var uow = factory.Begin();
            uow.Movies.Create(new MovieCatalogData(
                provider: "tmdb", externalId: "s10", title: "Rolled Back", originalTitle: null,
                year: 2026, overview: null, genres: ImmutableArray<string>.Empty,
                runtimeMinutes: 90, rating: null, posterReference: null,
                metadataStatus: MetadataStatus.Ready), Now);
            throw new InvalidOperationException("body failure");
        }));
        Assert.Equal("body failure", body.Message);
        Assert.Equal(0, ScalarLong("SELECT COUNT(*) FROM movies WHERE external_id = 's10';"));

        // Commit then Dispose: no throw, write durable.
        using (var uow = factory.Begin())
        {
            uow.Movies.Create(new MovieCatalogData(
                provider: "tmdb", externalId: "s10b", title: "Committed", originalTitle: null,
                year: 2026, overview: null, genres: ImmutableArray<string>.Empty,
                runtimeMinutes: 90, rating: null, posterReference: null,
                metadataStatus: MetadataStatus.Ready), Now);
            uow.Commit();
        }
        Assert.Equal(1, ScalarLong("SELECT COUNT(*) FROM movies WHERE external_id = 's10b';"));

        // Double dispose is a no-op.
        var uow2 = factory.Begin();
        uow2.Dispose();
        uow2.Dispose();
    }

    // ------------------------------------------------------------- C-M1

    [Fact]
    public void DeleteMovie_RemovesPersonalRatingAndLocalizedMetadata_NoReattachOnIdReuse()
    {
        var movieId = SeedMovie("cm1");
        Exec("""
            INSERT INTO personal_ratings(media_kind, media_id, rating, rated_at, updated_at)
            VALUES ('MOVIE', $id, 9, '2026-12-27', '2026-12-27');
            INSERT INTO localized_metadata(entity_type, entity_id, lang, title)
            VALUES ('movie', $id, 'ar', 'Old Title');
            """, ("$id", movieId));

        using (var connection = SqliteConnections.Open(_cs))
        {
            new MovieRepository(connection).Delete(movieId);
        }

        Assert.Equal(0, ScalarLong("SELECT COUNT(*) FROM personal_ratings;"));
        Assert.Equal(0, ScalarLong("SELECT COUNT(*) FROM localized_metadata;"));

        // The next insert reuses the deleted max id; it must not inherit
        // the rating or localized title.
        var reusedId = SeedMovie("cm1-next", "Different Movie");
        Assert.Equal(movieId, reusedId);
        Assert.Equal(0, ScalarLong("SELECT COUNT(*) FROM personal_ratings;"));
        Assert.Equal(0, ScalarLong("SELECT COUNT(*) FROM localized_metadata;"));
    }

    [Fact]
    public void DeleteShow_RemovesShowSeasonEpisodeRatingsAndLocalizedMetadata()
    {
        int showId, seasonId, episodeId;
        using (var connection = SqliteConnections.Open(_cs))
        {
            var show = new TvShowRepository(connection).Create(
                new TvShowCatalogData("tmdb", "cm1-show", "Show"), Now);
            showId = show.Id;
            var season = new TvSeasonRepository(connection).Create(showId, 1, "S1", null, Now);
            seasonId = season.Id;
            var episode = new TvEpisodeRepository(connection).Create(
                seasonId, 1, "E1", null, null, null, Now);
            episodeId = episode.Id;
        }

        Exec("""
            INSERT INTO personal_ratings(media_kind, media_id, rating, rated_at, updated_at) VALUES
                ('SHOW', $show, 8, '2026-12-27', '2026-12-27'),
                ('EPISODE', $episode, 7, '2026-12-27', '2026-12-27');
            INSERT INTO localized_metadata(entity_type, entity_id, lang, title) VALUES
                ('show', $show, 'ar', 'Show AR'),
                ('season', $season, 'ar', 'Season AR'),
                ('episode', $episode, 'ar', 'Episode AR');
            """, ("$show", showId), ("$season", seasonId), ("$episode", episodeId));

        using (var connection = SqliteConnections.Open(_cs))
        {
            new TvShowRepository(connection).Delete(showId);
        }

        Assert.Equal(0, ScalarLong("SELECT COUNT(*) FROM personal_ratings;"));
        Assert.Equal(0, ScalarLong("SELECT COUNT(*) FROM localized_metadata;"));
    }

    [Fact]
    public void DeleteSeasonAndEpisode_RemoveTheirPolymorphicRows()
    {
        int showId, seasonId, episodeId;
        using (var connection = SqliteConnections.Open(_cs))
        {
            var show = new TvShowRepository(connection).Create(
                new TvShowCatalogData("tmdb", "cm1-show2", "Show2"), Now);
            showId = show.Id;
            seasonId = new TvSeasonRepository(connection).Create(showId, 1, "S1", null, Now).Id;
            episodeId = new TvEpisodeRepository(connection).Create(
                seasonId, 1, "E1", null, null, null, Now).Id;
        }

        Exec("""
            INSERT INTO personal_ratings(media_kind, media_id, rating, rated_at, updated_at) VALUES
                ('SHOW', $show, 8, '2026-12-27', '2026-12-27'),
                ('EPISODE', $episode, 7, '2026-12-27', '2026-12-27');
            INSERT INTO localized_metadata(entity_type, entity_id, lang, title) VALUES
                ('show', $show, 'ar', 'Show AR'),
                ('season', $season, 'ar', 'Season AR'),
                ('episode', $episode, 'ar', 'Episode AR');
            """, ("$show", showId), ("$season", seasonId), ("$episode", episodeId));

        using (var connection = SqliteConnections.Open(_cs))
        {
            new TvEpisodeRepository(connection).Delete(episodeId);
        }
        Assert.Equal(1, ScalarLong("SELECT COUNT(*) FROM personal_ratings;")); // SHOW remains
        Assert.Equal(2, ScalarLong("SELECT COUNT(*) FROM localized_metadata;")); // show+season remain

        using (var connection = SqliteConnections.Open(_cs))
        {
            new TvSeasonRepository(connection).Delete(seasonId);
        }
        Assert.Equal(1, ScalarLong("SELECT COUNT(*) FROM localized_metadata;")); // show remains
    }

    // ------------------------------------------------------------- S8

    [Fact]
    public void ProbeExistence_NetworkTimeoutOrFault_IsUnknown_LocalIsDefinitive()
    {
        Assert.Equal(
            StorageAnalysisRepository.Existence.Unknown,
            StorageAnalysisRepository.ProbeExistence(
                @"\\nas\share\movie.mkv", isNetwork: true,
                fileExists: _ => { Thread.Sleep(5000); return false; },
                networkTimeout: TimeSpan.FromMilliseconds(100)));
        Assert.Equal(
            StorageAnalysisRepository.Existence.Unknown,
            StorageAnalysisRepository.ProbeExistence(
                @"\\nas\share\movie.mkv", isNetwork: true,
                fileExists: _ => throw new IOException("share down")));
        Assert.Equal(
            StorageAnalysisRepository.Existence.Missing,
            StorageAnalysisRepository.ProbeExistence(
                @"\\nas\share\movie.mkv", isNetwork: true, fileExists: _ => false));
        Assert.Equal(
            StorageAnalysisRepository.Existence.Exists,
            StorageAnalysisRepository.ProbeExistence(
                @"C:\Movies\movie.mkv", isNetwork: false, fileExists: _ => true));
        Assert.Equal(
            StorageAnalysisRepository.Existence.Unknown,
            StorageAnalysisRepository.ProbeExistence(
                @"C:\Movies\movie.mkv", isNetwork: false,
                fileExists: _ => throw new IOException("boom")));
    }

    [Fact]
    public void RemoveDeletedMediaFiles_DeletesMissingLocal_KeepsExistingLocal()
    {
        var missingPath = Path.Combine(_dir, "gone.mkv");
        var existingPath = Path.Combine(_dir, "here.mkv");
        File.WriteAllText(existingPath, "x");

        using (var connection = SqliteConnections.Open(_cs))
        {
            var files = new MediaFileRepository(connection);
            files.Add(new VerifiedMediaFileFacts(missingPath, 100, ".mkv", null, null, null, Now), null);
            files.Add(new VerifiedMediaFileFacts(existingPath, 100, ".mkv", null, null, null, Now), null);
        }

        var repo = new StorageAnalysisRepository(_cs);
        var deleted = repo.RemoveDeletedMediaFiles([missingPath, existingPath]);

        Assert.Equal(1, deleted);
        Assert.Equal(1, ScalarLong("SELECT COUNT(*) FROM media_files;"));
    }

    // ------------------------------------------------------------- S7

    [Fact]
    public void ScrubBackupWithWalSidecar_LeavesNoSidecarOrAsideBesideScrubbedMain()
    {
        var backupDir = Directory.CreateDirectory(Path.Combine(_dir, "backups")).FullName;
        var stageDir = Directory.CreateDirectory(Path.Combine(_dir, "stage")).FullName;
        var stageDb = Path.Combine(stageDir, "stage.db");
        var stageCs = new SqliteConnectionStringBuilder { DataSource = stageDb, Pooling = false }.ToString();
        new DatabaseMigrator(stageCs).Migrate();

        const string walSecret = "SLICE2_WAL_SECRET_123456789";
        var backup = Path.Combine(backupDir,
            $"library.20261227T000000000Z.v{DatabaseMigrator.LatestVersion}.slice2.abcdef12.db");
        using (var connection = new SqliteConnection(stageCs))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA wal_autocheckpoint = 0;
                INSERT INTO settings(key, value, updated_at)
                VALUES ('subdl_api_key', $secret, '2026-12-27T00:00:00Z');
                """;
            command.Parameters.AddWithValue("$secret", walSecret);
            command.ExecuteNonQuery();
            Assert.True(File.Exists(stageDb + "-wal"));
            File.Copy(stageDb, backup, overwrite: true);
            File.Copy(stageDb + "-wal", backup + "-wal", overwrite: true);
            if (File.Exists(stageDb + "-shm"))
                File.Copy(stageDb + "-shm", backup + "-shm", overwrite: true);
        }
        SqliteConnection.ClearAllPools();

        // Review M3: a real backup WAL is typically hours/days old. The
        // rename-aside must stamp the aside fresh (File.Move preserves
        // mtime), or the age-gated sweep treats it as stale immediately
        // and can delete the rollback copy mid-scrub / after a crash.
        File.SetLastWriteTimeUtc(backup + "-wal", DateTime.UtcNow.AddHours(-2));

        Assert.Contains(walSecret,
            System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(backup + "-wal")),
            StringComparison.Ordinal);

        Assert.True(DatabaseSafetyBackup.ScrubLegacySecretsFromBackups(_cs));

        // Neither the pre-scrub sidecars nor rename-aside copies may remain
        // beside the scrubbed main file, and the secret is gone.
        Assert.False(File.Exists(backup + "-wal"));
        Assert.False(File.Exists(backup + "-shm"));
        Assert.Empty(Directory.GetFiles(backupDir, "*.scrub-aside"));
        Assert.DoesNotContain(walSecret,
            System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(backup)),
            StringComparison.Ordinal);
        Assert.True(DatabaseSafetyBackup.VerifyBackup(backup, out _));
    }

    [Fact]
    public void Scrub_SweepsStaleScrubAsideLeftovers_KeepsFreshOnes()
    {
        var backupDir = Directory.CreateDirectory(Path.Combine(_dir, "backups")).FullName;
        var staleAside = Path.Combine(backupDir, "library.x.db-wal.deadbeef.scrub-aside");
        var freshAside = Path.Combine(backupDir, "library.y.db-wal.cafebabe.scrub-aside");
        File.WriteAllText(staleAside, "old secret wal");
        File.WriteAllText(freshAside, "in-flight scrub aside");
        File.SetLastWriteTimeUtc(staleAside, DateTime.UtcNow.AddHours(-1));

        Assert.True(DatabaseSafetyBackup.ScrubLegacySecretsFromBackups(_cs));

        Assert.False(File.Exists(staleAside));
        // Fresh asides may belong to a scrub running right now: age-gated.
        // Production asides are genuinely fresh because RenameSidecarsAside
        // resets the mtime after the rename (review M3) — a hand-created
        // fresh file only models that post-fix state.
        Assert.True(File.Exists(freshAside));
    }

    // ------------------------------------------------- review #27

    [Fact]
    public void Scrub_InvalidRetainedCopy_QuarantinedWithSidecars_UniqueNames()
    {
        var backupDir = Directory.CreateDirectory(Path.Combine(_dir, "backups")).FullName;
        // Two invalid retained copies quarantined in the same second must
        // not collide on the quarantine name.
        var first = Path.Combine(backupDir, "library.20261227T000000000Z.v1.a.db.retained");
        var second = Path.Combine(backupDir, "library.20261227T000001000Z.v1.b.db.retained");
        File.WriteAllText(first, "not a sqlite database at all, really");
        File.WriteAllText(first + "-wal", "orphan wal pages");
        File.WriteAllText(second, "also not sqlite, definitely not");

        Assert.True(DatabaseSafetyBackup.ScrubLegacySecretsFromBackups(_cs));

        Assert.False(File.Exists(first));
        Assert.False(File.Exists(second));
        // Sidecar moved with its retained copy, not orphaned.
        Assert.False(File.Exists(first + "-wal"));
        var quarantined = Directory.GetFiles(backupDir, "*.invalid-*")
            .Where(f => !f.EndsWith("-wal", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(2, quarantined.Length);
        var firstQuarantine = quarantined.Single(
            f => f.StartsWith(first + ".invalid-", StringComparison.Ordinal));
        Assert.True(File.Exists(firstQuarantine + "-wal"));
        Assert.Equal("orphan wal pages", File.ReadAllText(firstQuarantine + "-wal"));
    }

    [Fact]
    public void Scrub_UnreadableRetainedCopy_BlockingFailure_NoQuarantineRename()
    {
        var backupDir = Directory.CreateDirectory(Path.Combine(_dir, "backups")).FullName;
        var retained = Path.Combine(backupDir, "library.20261227T000000000Z.v1.c.db.retained");
        File.WriteAllText(retained, "could be a valid retained copy, just locked");

        // Hold the file exclusively so the header read fails. Review #27:
        // a read failure is not proof of a non-SQLite file — the scrub must
        // report failure and leave the copy in place for the next attempt,
        // never quarantine-rename it out of the scrub glob.
        using (new FileStream(retained, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.False(DatabaseSafetyBackup.ScrubLegacySecretsFromBackups(_cs));
        }

        Assert.True(File.Exists(retained));
        Assert.Empty(Directory.GetFiles(backupDir, "*.invalid-*"));
    }

    // ------------------------------------------------------------- S12

    [Fact]
    public async Task CorruptSettingsQuarantine_CappedAtPrimaryPlusLatest_NoTimestampedKeys()
    {
        var settings = new Slice2MemorySettings();
        const string payloadA = "[{\"MediaKind\":\"MOVIE\",\"TmdbId\":1},";
        const string payloadB = "not json B {{{";
        settings.Set("trakt_pending_favorite_actions_corrupt_backup", payloadA, Now);
        settings.Set("trakt_pending_favorite_actions", payloadB, Now);

        var authState = new TraktAuthState(
            TraktAuthConnectionStatus.RequiresReconnect, false, true, "acct-slice2", null);
        using var service = new TraktSyncService(
            new Slice2StubAuthService(authState),
            new Slice2StubTraktClient(),
            new TraktCacheRepository(_cs),
            new TraktAuthConfig("client-slice2", "https://localhost/cb"),
            settings,
            new Slice2FixedTimeProvider(Now),
            personalLibraryRepository: _personal);

        // Repeated loads of the same corrupt payload B (main key reset
        // between loads, as when the queue stays corrupt) must not mint a
        // new backup key each time.
        for (var i = 0; i < 3; i++)
        {
            settings.Set("trakt_pending_favorite_actions", payloadB, Now);
            await service.PushMovieFavoriteAsync(694, isFavorite: true);
        }

        Assert.Equal(payloadA, settings.Get("trakt_pending_favorite_actions_corrupt_backup"));
        Assert.Equal(payloadB, settings.Get("trakt_pending_favorite_actions_corrupt_backup_latest"));
        Assert.DoesNotContain(settings.Keys,
            key => key.Contains("_corrupt_backup_", StringComparison.Ordinal)
                   && !key.EndsWith("_corrupt_backup_latest", StringComparison.Ordinal));
    }

    private sealed class Slice2FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class Slice2MemorySettings : ISettingsRepository
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        public IReadOnlyCollection<string> Keys => _values.Keys.ToArray();
        public string? Get(string key) => _values.TryGetValue(key, out var value) ? value : null;
        public void Set(string key, string value, DateTimeOffset updatedAt) => _values[key] = value;
        public void Delete(string key) => _values.Remove(key);
    }

    private sealed class Slice2StubAuthService(TraktAuthState state) : ITraktAuthService
    {
        public TraktAuthState GetAuthState() => state;
        public Task<TraktDeviceCode> BeginDeviceAuthAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new TraktDeviceCode("dev", "usr", "https://trakt.tv/activate", 600, 5, Now));
        public Task<TraktAuthState> CompleteDeviceAuthAsync(TraktDeviceCode deviceCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(state);
        public Task<string> GetAccessTokenAsync(bool forceRefresh = false, string? rejectedAccessToken = null, CancellationToken cancellationToken = default) =>
            Task.FromResult("token-1");
        public Task RejectAccessTokenAsync(string rejectedAccessToken, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> RecordVerifiedAccountAsync(string accountId, string expectedAccessToken, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private sealed class Slice2StubTraktClient : TraktListWriterDataClientStubBase
    {
    }

    // ------------------------------------------------------------- S11

    [Fact]
    public void ExternalCsv_WatchlistWriteFails_RatingStillApplies_AndFailureDoesNotThrow()
    {
        // The diagnostics log has no test seam (it writes to the app data
        // folder); this pins that the S11 log call does not break the
        // per-action isolation or the summary counts.
        var movieId = SeedMovie("603", "The Matrix");
        Exec("UPDATE movies SET year = 1999 WHERE id = $id;", ("$id", movieId));

        using var connection = SqliteConnections.Open(_cs);
        var service = new ExternalCsvListImportService(
            new MovieRepository(connection),
            new TvShowRepository(connection),
            ThrowingWatchlistProxy.Wrap(_personal),
            new ShowPersonalLibraryRepository(_cs),
            clock: () => Now);

        var summary = service.ImportFromText(
            "Name,Year,Rating\nThe Matrix,1999,4.5\n",
            new ExternalCsvImportOptions(TargetListName: "Letterboxd", AddToWatchlist: true));

        Assert.Equal(1, summary.Matched);
        Assert.Equal(1, summary.Imported);
        Assert.Equal(9, _personal.GetPersonalRatingsByKind("MOVIE")[movieId]);
    }

    /// <summary>Public because DispatchProxy generates a subclass dynamically.</summary>
    public class ThrowingWatchlistProxy : DispatchProxy
    {
        private IPersonalLibraryRepository _inner = null!;

        public static IPersonalLibraryRepository Wrap(IPersonalLibraryRepository inner)
        {
            var proxy = Create<IPersonalLibraryRepository, ThrowingWatchlistProxy>();
            ((ThrowingWatchlistProxy)(object)proxy)._inner = inner;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null) throw new InvalidOperationException("No target method.");
            if (targetMethod.Name == nameof(IPersonalLibraryRepository.AddToWatchlist))
            {
                throw new InvalidOperationException("Simulated watchlist write failure.");
            }
            try
            {
                return targetMethod.Invoke(_inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                throw ex.InnerException;
            }
        }
    }

    // ------------------------------------------------- C-M2 / C-M4 / C-L10a

    private sealed class Slice2AuthClient : ITraktAuthClient
    {
        public Func<Task<TraktTokenPair>>? OnRefresh;
        public TraktDeviceCode DeviceCodeToReturn =
            new("dev-1", "USER-1", "https://trakt.tv/activate", 600, 1, Now);

        public Task<TraktDeviceCode> GenerateDeviceCodeAsync(string clientId, CancellationToken cancellationToken = default) =>
            Task.FromResult(DeviceCodeToReturn);
        public Task<TraktPollResponse> PollDeviceTokenAsync(string deviceCode, string clientId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TraktPollResponse(TraktPollStatus.Pending));
        public Task<TraktTokenPair> RefreshTokenAsync(string clientId, string redirectUri, string refreshToken, CancellationToken cancellationToken = default) =>
            OnRefresh?.Invoke() ?? throw new InvalidOperationException("No refresh handler set.");
        public Task RevokeTokenAsync(string clientId, string token, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class Slice2CredentialStore : ITraktCredentialStore
    {
        public TraktCredentialPayload? Stored;
        public Func<TraktCredentialPayload?, TraktCredentialPayload?>? ReadTransform;
        public TraktCredentialPayload? Read() =>
            ReadTransform is null ? Stored : ReadTransform(Stored);
        public void Write(TraktCredentialPayload payload) => Stored = payload;
        public void Delete() => Stored = null;
    }

    private (TraktAuthService Service, Slice2AuthClient Client, Slice2CredentialStore Store)
        CreateAuthService(bool expiredToken)
    {
        var store = new Slice2CredentialStore
        {
            Stored = new TraktCredentialPayload(
                "client-slice2", "old-access", "old-refresh", "bearer",
                expiredToken ? 60 : 3600, "public",
                (expiredToken ? Now.AddHours(-2) : Now.AddMinutes(-5)).ToUnixTimeSeconds(), AccountId: "acct-1"),
        };
        var client = new Slice2AuthClient();
        var service = new TraktAuthService(
            client, store,
            new TraktAuthConfig("client-slice2", "https://localhost/cb"),
            new Slice2FixedTimeProvider(Now),
            delay: (_, _) => Task.CompletedTask);
        return (service, client, store);
    }

    [Fact]
    public async Task BeginDeviceAuth_DuringRefresh_RotatedPairIsPersistedNotDropped()
    {
        var (service, client, store) = CreateAuthService(expiredToken: true);
        var refreshGate = new TaskCompletionSource<TraktTokenPair>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnRefresh = () => refreshGate.Task;

        var tokenTask = service.GetAccessTokenAsync();
        // User clicks Reconnect while the detached refresh is in flight,
        // then abandons the device flow.
        await service.BeginDeviceAuthAsync();
        refreshGate.SetResult(new TraktTokenPair(
            "new-access", "new-refresh", "bearer", 3600, "public",
            Now.ToUnixTimeSeconds()));

        Assert.Equal("new-access", await tokenTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("new-refresh", store.Stored?.RefreshToken);
        Assert.True(service.GetAuthState().IsConnected);
        Assert.Equal("new-access",
            await service.GetAccessTokenAsync().WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task BeginDeviceAuth_DuringRefresh_InvalidGrantMarksReconnectButKeepsDeviceFlow()
    {
        var (service, client, store) = CreateAuthService(expiredToken: true);
        var refreshGate = new TaskCompletionSource<TraktTokenPair>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnRefresh = () => refreshGate.Task;

        var tokenTask = service.GetAccessTokenAsync();
        await service.BeginDeviceAuthAsync();
        refreshGate.SetException(new TraktInvalidGrantException("invalid_grant"));

        await Assert.ThrowsAsync<TraktAuthException>(
            () => tokenTask.WaitAsync(TimeSpan.FromSeconds(5)));
        // Abandoning the reconnect must not leave Connected on a dead pair.
        Assert.True(service.GetAuthState().RequiresReconnect);
        Assert.True(store.Stored?.RequiresReconnect);
    }

    [Fact]
    public async Task Disconnect_DuringRefresh_RotatedPairIsStillDropped()
    {
        var (service, client, store) = CreateAuthService(expiredToken: true);
        var refreshGate = new TaskCompletionSource<TraktTokenPair>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnRefresh = () => refreshGate.Task;

        var tokenTask = service.GetAccessTokenAsync();
        await service.DisconnectAsync();
        refreshGate.SetResult(new TraktTokenPair(
            "new-access", "new-refresh", "bearer", 3600, "public",
            Now.ToUnixTimeSeconds()));

        await Assert.ThrowsAsync<TraktAuthException>(
            () => tokenTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(store.Stored);
        Assert.False(service.GetAuthState().IsConnected);
    }

    [Fact]
    public async Task GetAccessToken_AfterDisconnect_DoesNotHandOutOldToken()
    {
        var (service, _, _) = CreateAuthService(expiredToken: false);
        Assert.Equal("old-access", await service.GetAccessTokenAsync());

        await service.DisconnectAsync();
        await Assert.ThrowsAsync<TraktAuthException>(() => service.GetAccessTokenAsync());
    }

    [Fact]
    public async Task RecordVerifiedAccount_ReadbackMismatch_RestoresPreviousPayload()
    {
        var (service, _, store) = CreateAuthService(expiredToken: false);
        // Simulate a readback that never shows the new account id.
        store.ReadTransform = payload => payload is null
            ? null
            : payload with { AccountId = "acct-1" };

        await Assert.ThrowsAsync<TraktAuthException>(
            () => service.RecordVerifiedAccountAsync("acct-2", "old-access"));

        store.ReadTransform = null;
        Assert.Equal("acct-1", store.Stored?.AccountId);
        Assert.Equal("acct-1", service.GetAuthState().AccountId);
    }

    // --------------------------------------------- C-M3 / C-L4 / C-L5 / C-L6

    private static byte[] ValidJpeg(int length = 1000)
    {
        var bytes = new byte[Math.Max(150, length)];
        bytes[0] = 0xFF;
        bytes[1] = 0xD8;
        bytes[2] = 0xFF;
        bytes[3] = 0xE0;
        return bytes;
    }

    private sealed class GatedPosterHandler : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public byte[] Bytes { get; set; } = ValidJpeg();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Bytes),
            };
        }
    }

    [Fact]
    public async Task PosterCache_ClearDuringDownload_DoesNotResurrectPoster()
    {
        var cacheDir = Path.Combine(_dir, "posters-clear");
        var handler = new GatedPosterHandler();
        using var cache = new DiskPosterCache(cacheDir, new HttpClient(handler));

        var download = cache.EnsurePosterCachedAsync("TMDB", "/race.jpg");
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, cache.Clear());
        handler.Release.TrySetResult();

        Assert.Null(await download.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(cache.GetCachedPosterPath("TMDB", "/race.jpg"));
        Assert.Empty(Directory.GetFiles(cacheDir, "tmdb_*"));
    }

    [Fact]
    public async Task PosterCache_DisposeDuringDownload_CancelsAndRejectsLaterDownloads()
    {
        var cacheDir = Path.Combine(_dir, "posters-dispose");
        var handler = new GatedPosterHandler();
        var cache = new DiskPosterCache(cacheDir, new HttpClient(handler));

        var download = cache.EnsurePosterCachedAsync("TMDB", "/race.jpg");
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        cache.Dispose();
        handler.Release.TrySetResult();

        Assert.Null(await download.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(Directory.GetFiles(cacheDir, "tmdb_*"));
        Assert.Null(await cache.EnsurePosterCachedAsync("TMDB", "/race.jpg"));
    }

    [Fact]
    public async Task PosterCache_CollidingReferences_GetDistinctFiles_LegacyNameStillResolves()
    {
        var cacheDir = Path.Combine(_dir, "posters-collision");
        var handler = new ImmediatePosterHandler();
        using var cache = new DiskPosterCache(cacheDir, new HttpClient(handler));

        var a = await cache.EnsurePosterCachedAsync("TMDB", "/a:b.jpg");
        var b = await cache.EnsurePosterCachedAsync("TMDB", "/a_b.jpg");
        var otherProvider = await cache.EnsurePosterCachedAsync("OTHER", "/a:b.jpg");
        Assert.NotNull(a);
        Assert.NotNull(b);
        Assert.NotNull(otherProvider);
        Assert.NotEqual(a, b);
        Assert.NotEqual(a, otherProvider);

        // Legacy pre-hash name still resolves from disk.
        var legacy = Path.Combine(cacheDir, "tmdb_legacy.jpg");
        await File.WriteAllBytesAsync(legacy, ValidJpeg());
        Assert.Equal(Path.GetFullPath(legacy), cache.GetCachedPosterPath("TMDB", "/legacy.jpg"));
    }

    private sealed class ImmediatePosterHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(ValidJpeg()),
            });
    }

    [Fact]
    public void PosterCache_VeryLongReference_ReturnsNullInsteadOfThrowing()
    {
        var cacheDir = Path.Combine(_dir, "posters-long");
        using var cache = new DiskPosterCache(cacheDir, new HttpClient(new ImmediatePosterHandler()));
        var huge = "/" + new string('a', 40_000) + ".jpg";
        Assert.Null(cache.TryGetCachedPosterPathInMemory("TMDB", huge));
        Assert.Null(cache.GetCachedPosterPath("TMDB", huge));
    }

    [Fact]
    public async Task PosterCache_ClearAndPrune_LeaveUnrelatedFilesAlone()
    {
        var cacheDir = Path.Combine(_dir, "posters-unrelated");
        using var cache = new DiskPosterCache(cacheDir, new HttpClient(new ImmediatePosterHandler()));
        var downloaded = await cache.EnsurePosterCachedAsync("TMDB", "/keep-clear.jpg");
        Assert.NotNull(downloaded);

        var unrelated = Path.Combine(cacheDir, "family-photo.jpg");
        await File.WriteAllBytesAsync(unrelated, ValidJpeg(5000));
        File.SetLastWriteTimeUtc(unrelated, DateTime.UtcNow.AddDays(-30));
        File.SetLastAccessTimeUtc(unrelated, DateTime.UtcNow.AddDays(-30));

        cache.PruneToSize(100);
        Assert.True(File.Exists(unrelated));

        cache.Clear();
        Assert.True(File.Exists(unrelated));
        Assert.False(File.Exists(downloaded));
    }
}
