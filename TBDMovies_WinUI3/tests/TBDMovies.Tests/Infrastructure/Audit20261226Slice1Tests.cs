using System.Globalization;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Repositories;
using TBDMovies.Domain.Core.Operations;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Personal;
using TBDMovies.Domain.Library.Shows;
using TBDMovies.Infrastructure.Persistence;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Xunit;

namespace TBDMovies.Tests.Infrastructure;

/// <summary>
/// 2026-12-26 slice 1 (Persistence): A-H1/H2/H3, A-M1/M2/M3/M4/M5/M7/M8/M9/M10,
/// A-L1..L5. See AUDIT_2026-12-26_SLICE_A_PERSISTENCE.md.
/// </summary>
public sealed class Audit20261226Slice1Tests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"tbdmovies_slice1_20261226_{Guid.NewGuid():N}");
    private readonly string _dbPath;
    private readonly string _cs;
    private readonly PersonalLibraryRepository _personal;

    public Audit20261226Slice1Tests()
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

    private string BackupDir => Path.Combine(_dir, "backups");

    private int SeedMovie(string externalId, string title = "Movie")
    {
        using var connection = SqliteConnections.Open(_cs);
        return new MovieRepository(connection).Create(new MovieCatalogData(
            provider: "tmdb", externalId: externalId, title: title, originalTitle: null, year: 2026,
            overview: null, genres: ["Drama"], runtimeMinutes: 100, rating: null,
            posterReference: null, metadataStatus: MetadataStatus.Ready), Now).Id;
    }

    private int SeedMediaFile(string fileName, int? movieId = null)
    {
        using var connection = SqliteConnections.Open(_cs);
        var path = Path.Combine(_dir, fileName);
        return new MediaFileRepository(connection).Add(
            new VerifiedMediaFileFacts(path, 100, ".mkv", null, null, null, Now), movieId).Id;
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

    private string? ScalarString(string sql)
    {
        using var connection = SqliteConnections.Open(_cs);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar() as string;
    }

    private static string Stamp(DateTimeOffset value) =>
        value.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture);

    // ------------------------------------------------------------- A-H1

    [Fact]
    public void AddWatchEvent_HistoricalWatch_PreservesNewerWatchlistAndActiveViewing()
    {
        var movieId = SeedMovie("101");
        _personal.AddToWatchlist(movieId, Now);
        Exec("""
            INSERT INTO active_viewings(media_kind, movie_id, title_snapshot, path, started_at)
            VALUES ('MOVIE', $movie, 'Movie', $path, $started);
            """,
            ("$movie", movieId),
            ("$path", Path.Combine(_dir, "movie.mkv")),
            ("$started", Now.ToString("O", CultureInfo.InvariantCulture)));

        // Trakt-imported watch from years ago, recorded today.
        _personal.AddWatchEvent(movieId, Now.AddYears(-5), Now);

        Assert.True(_personal.GetState(movieId).IsWatchlisted);
        Assert.Equal(1, ScalarLong("SELECT COUNT(*) FROM active_viewings;"));
        Assert.Equal(1, _personal.GetState(movieId).WatchCount);
    }

    [Fact]
    public void AddWatchEvent_CurrentWatch_StillClearsWatchlistAndActiveViewing()
    {
        var movieId = SeedMovie("102");
        _personal.AddToWatchlist(movieId, Now.AddHours(-2));
        Exec("""
            INSERT INTO active_viewings(media_kind, movie_id, title_snapshot, path, started_at)
            VALUES ('MOVIE', $movie, 'Movie', $path, $started);
            """,
            ("$movie", movieId),
            ("$path", Path.Combine(_dir, "movie.mkv")),
            ("$started", Now.AddHours(-1).ToString("O", CultureInfo.InvariantCulture)));

        _personal.AddWatchEvent(movieId, Now, Now);

        Assert.False(_personal.GetState(movieId).IsWatchlisted);
        Assert.Equal(0, ScalarLong("SELECT COUNT(*) FROM active_viewings;"));
    }

    [Fact]
    public void AddWatchEvent_SameInstantTwice_DoesNotDuplicate_AndFutureIsRejected()
    {
        var movieId = SeedMovie("103");
        var first = _personal.AddWatchEvent(movieId, Now, Now);
        var second = _personal.AddWatchEvent(movieId, Now, Now);

        Assert.Equal(first.Id, second.Id);
        Assert.Equal(1, _personal.GetState(movieId).WatchCount);
        Assert.Throws<ArgumentOutOfRangeException>(
            () => _personal.AddWatchEvent(movieId, Now.AddDays(1), Now));
    }

    // ------------------------------------------------------------- A-H2

    [Fact]
    public void ScrubLegacySecrets_RetainedPreRestoreCopy_IsScrubbedAndVacuumed()
    {
        Directory.CreateDirectory(BackupDir);
        const string marker = "RETAINED_SECRET_MARKER_20261226";
        var retained = Path.Combine(
            BackupDir, "library.20260101T000000000Z.v0.pre-restore.abcdef12.db.retained");
        using (var connection = new SqliteConnection($"Data Source={retained};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"""
                PRAGMA user_version = {DatabaseMigrator.LatestVersion};
                CREATE TABLE settings(key TEXT PRIMARY KEY, value TEXT NOT NULL, updated_at TEXT NOT NULL);
                INSERT INTO settings(key, value, updated_at)
                VALUES ('tmdb_read_access_token', '{marker}', '2026-01-01T00:00:00Z');
                """;
            command.ExecuteNonQuery();
        }

        Assert.True(DatabaseSafetyBackup.ScrubLegacySecretsFromBackups(_cs));

        using var check = new SqliteConnection($"Data Source={retained};Mode=ReadOnly;Pooling=False");
        check.Open();
        using var count = check.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM settings WHERE key = 'tmdb_read_access_token';";
        Assert.Equal(0L, Convert.ToInt64(count.ExecuteScalar()));
        Assert.DoesNotContain(marker, System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(retained)));
    }

    // ------------------------------------------------------------- A-H3

    [Fact]
    public void EnsureWeeklyBackup_CorruptNewestWeekly_CreatesFreshBackup()
    {
        Directory.CreateDirectory(BackupDir);
        var corrupt = Path.Combine(BackupDir, $"library.{Stamp(Now)}.v33.weekly.deadbeef.db");
        File.WriteAllText(corrupt, "not a sqlite database");

        var created = DatabaseSafetyBackup.EnsureWeeklyBackupIfDue(_cs, nowUtc: Now);

        Assert.NotNull(created);
        Assert.NotEqual(corrupt, created);
        Assert.True(DatabaseSafetyBackup.VerifyBackup(created!, out _));
    }

    [Fact]
    public void EnsureWeeklyBackup_FutureDatedWeekly_DoesNotSuppressBackup()
    {
        var manual = DatabaseSafetyBackup.CreateVerifiedBackup(_cs, label: "manual");
        var futureWeekly = Path.Combine(
            BackupDir, $"library.{Stamp(Now.AddDays(30))}.v33.weekly.abcdef12.db");
        File.Copy(manual, futureWeekly);

        var created = DatabaseSafetyBackup.EnsureWeeklyBackupIfDue(_cs, nowUtc: Now);

        Assert.NotNull(created);
        Assert.True(DatabaseSafetyBackup.IsWeeklyBackupFileName(Path.GetFileName(created!)));
        Assert.True(DatabaseSafetyBackup.VerifyBackup(created!, out _));
    }

    // ------------------------------------------------------------- A-M1

    [Fact]
    public void SqliteConnections_OnlyCachesWalWhenSqliteConfirmsWal_AndRetriesAfterDeleteMode()
    {
        Assert.True(SqliteConnections.IsWalMode("wal"));
        Assert.False(SqliteConnections.IsWalMode("delete"));
        Assert.False(SqliteConnections.IsWalMode(null));

        SqliteConnections.ClearWalCache();
        using (var connection = SqliteConnections.Open(_cs))
        {
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode;";
            Assert.Equal("wal", command.ExecuteScalar() as string);
        }
        Assert.True(SqliteConnections.IsWalInitializedForPath(_dbPath));

        // Simulate the file being replaced/reset to DELETE mode outside restore:
        // after a cache clear the next open must re-apply WAL, not skip it.
        SqliteConnection.ClearAllPools();
        using (var raw = new SqliteConnection($"Data Source={_dbPath};Pooling=False"))
        {
            raw.Open();
            using var command = raw.CreateCommand();
            command.CommandText = "PRAGMA journal_mode = DELETE;";
            Assert.Equal("delete", command.ExecuteScalar() as string);
        }

        SqliteConnections.ClearWalCache();
        using var reopened = SqliteConnections.Open(_cs);
        using var mode = reopened.CreateCommand();
        mode.CommandText = "PRAGMA journal_mode;";
        Assert.Equal("wal", mode.ExecuteScalar() as string);
        Assert.True(SqliteConnections.IsWalInitializedForPath(_dbPath));
    }

    // ------------------------------------------------------------- A-M2 / A-M3

    private FileOperationStore StoreAtFsVerified(string operationId, string source, string destination, int mediaFileId)
    {
        var store = new FileOperationStore(_cs, () => Now);
        store.Create(new FileOperationPlan(operationId, OperationType.Move, source, destination, mediaFileId), Now);
        store.Transition(operationId, OperationState.Validated);
        store.Transition(operationId, OperationState.Executing);
        store.Transition(operationId, OperationState.FsVerified);
        return store;
    }

    [Fact]
    public void CommitVerified_RelinkedRow_RefusesAndLeavesRowUntouched()
    {
        var movieId = SeedMovie("201");
        var source = Path.Combine(_dir, "source.mkv");
        var destination = Path.Combine(_dir, "destination.mkv");
        var relinked = Path.Combine(_dir, "relinked.mkv");
        var mediaFileId = SeedMediaFile("source.mkv", movieId);
        using var store = StoreAtFsVerified("op-relink", source, destination, mediaFileId);

        Exec("UPDATE media_files SET current_path = $path, path_key = $key WHERE id = $id;",
            ("$path", relinked),
            ("$key", Path.GetFullPath(relinked).ToUpperInvariant()),
            ("$id", mediaFileId));

        Assert.Throws<InvalidOperationException>(() => store.CommitVerified("op-relink"));
        Assert.Equal(relinked, ScalarString($"SELECT current_path FROM media_files WHERE id = {mediaFileId};"));
        Assert.Equal(OperationState.RecoveryRequired, store.GetById("op-relink")!.State);
    }

    [Fact]
    public void CommitVerified_DestinationOwnedByAnotherRow_RefusesInsteadOfWedging()
    {
        var movieId = SeedMovie("202");
        var source = Path.Combine(_dir, "owned-source.mkv");
        var destination = Path.Combine(_dir, "owned-destination.mkv");
        var mediaFileId = SeedMediaFile("owned-source.mkv", movieId);
        _ = SeedMediaFile("owned-destination.mkv", movieId);
        using var store = StoreAtFsVerified("op-owned", source, destination, mediaFileId);

        Assert.Throws<InvalidOperationException>(() => store.CommitVerified("op-owned"));
        Assert.Equal(source, ScalarString($"SELECT current_path FROM media_files WHERE id = {mediaFileId};"));
        Assert.Equal(OperationState.RecoveryRequired, store.GetById("op-owned")!.State);
    }

    [Fact]
    public void CreateReverse_AfterFailedUndo_Succeeds_ButLiveReverseStillBlocks()
    {
        using var store = new FileOperationStore(_cs, () => Now);
        var a = Path.Combine(_dir, "a.mkv");
        var b = Path.Combine(_dir, "b.mkv");
        store.Create(new FileOperationPlan("op-original", OperationType.Move, a, b), Now);
        store.Create(new FileOperationPlan("op-undo-1", OperationType.Move, b, a, null, "op-original"), Now);
        store.Transition("op-undo-1", OperationState.Failed);

        var retry = store.Create(
            new FileOperationPlan("op-undo-2", OperationType.Move, b, a, null, "op-original"), Now);
        Assert.Equal("op-undo-2", retry.Id);

        Assert.Throws<InvalidOperationException>(() => store.Create(
            new FileOperationPlan("op-undo-3", OperationType.Move, b, a, null, "op-original"), Now));
    }

    // ------------------------------------------------------------- A-M4

    [Fact]
    public void Restore_IntoAbsentTarget_WhenSwappedInFileFailsVerification_LeavesNoDatabase()
    {
        var targetDir = Path.Combine(_dir, "absent-target");
        var targetBackups = Path.Combine(targetDir, "backups");
        Directory.CreateDirectory(targetBackups);
        var targetDb = Path.Combine(targetDir, "library.db");
        var targetCs = $"Data Source={targetDb}";

        // A WAL-mode "backup" whose schema lives only in its -wal sidecar: it
        // passes the pre-restore check with the sidecar present, but the staged
        // main-file copy alone is not a restorable database.
        var backup = Path.Combine(targetBackups, $"library.{Stamp(Now)}.v33.manual.abcdef12.db");
        using var writer = new SqliteConnection($"Data Source={backup};Pooling=False");
        writer.Open();
        using (var command = writer.CreateCommand())
        {
            command.CommandText = $"""
                PRAGMA journal_mode = WAL;
                CREATE TABLE movies(id INTEGER PRIMARY KEY);
                PRAGMA user_version = {DatabaseMigrator.LatestVersion};
                """;
            command.ExecuteNonQuery();
        }

        Assert.ThrowsAny<Exception>(() => DatabaseSafetyBackup.RestoreFromBackup(backup, targetCs));

        Assert.False(File.Exists(targetDb));
        Assert.False(File.Exists(targetDb + ".restore.journal"));
    }

    [Fact]
    public void Restore_IntoAbsentTarget_WithValidBackup_Succeeds()
    {
        var manual = DatabaseSafetyBackup.CreateVerifiedBackup(_cs, label: "manual");
        var targetDir = Path.Combine(_dir, "absent-ok");
        var targetBackups = Path.Combine(targetDir, "backups");
        Directory.CreateDirectory(targetBackups);
        var copied = Path.Combine(targetBackups, Path.GetFileName(manual));
        File.Copy(manual, copied);
        var targetDb = Path.Combine(targetDir, "library.db");

        DatabaseSafetyBackup.RestoreFromBackup(copied, $"Data Source={targetDb}");

        Assert.True(File.Exists(targetDb));
        Assert.True(DatabaseSafetyBackup.VerifyBackup(targetDb, out _));
    }

    // ------------------------------------------------------------- A-M5

    [Fact]
    public void SavePlaybackProgress_OlderSave_DoesNotOverwriteNewerProgress()
    {
        var mediaFileId = SeedMediaFile("progress.mkv");
        _personal.SavePlaybackProgress(mediaFileId, 500, 3600, Now);
        _personal.SavePlaybackProgress(mediaFileId, 100, 3600, Now.AddHours(-1));

        var progress = _personal.GetPlaybackProgress(mediaFileId);
        Assert.NotNull(progress);
        Assert.Equal(500, progress!.PositionSeconds);

        // An equal-instant save still applies (same session continuing).
        _personal.SavePlaybackProgress(mediaFileId, 600, 3600, Now);
        Assert.Equal(600, _personal.GetPlaybackProgress(mediaFileId)!.PositionSeconds);
    }

    // ------------------------------------------------------------- A-M7

    [Fact]
    public void AddMovieToCustomList_NonNumericExternalId_DoesNotDeriveTmdbId()
    {
        var suffixed = SeedMovie("123abc", "Suffixed");
        var zero = SeedMovie("0", "Zero");
        var normal = SeedMovie("550", "Normal");
        var listId = _personal.CreateCustomList("Glob list", Now);

        _personal.AddMovieToCustomList(listId, suffixed, Now);
        _personal.AddMovieToCustomList(listId, zero, Now);
        _personal.AddMovieToCustomList(listId, normal, Now);

        var items = _personal.ListCustomListItems(listId).ToDictionary(item => item.Id);
        Assert.Null(items[suffixed].TmdbId);
        Assert.Null(items[zero].TmdbId);
        Assert.Equal(550, items[normal].TmdbId);
    }

    // ------------------------------------------------------------- A-M8

    private sealed class ThrowingTracker : ILibraryRevisionTracker
    {
        public long CatalogRevision => 0;
        public long PersonalRevision => 0;
        public long PlaybackRevision => 0;
        public LibrarySnapshotToken Snapshot => default;
        public long IncrementCatalog() => throw new InvalidOperationException("tracker boom");
        public long IncrementPersonal() => 0;
        public long IncrementPlayback() => 0;
        public void IncrementAll() { }
    }

    [Fact]
    public void CatalogUnitOfWork_ThrowingCommittedCallback_DoesNotMakeDurableCommitLookFailed()
    {
        var factory = new CatalogUnitOfWorkFactory(_cs, new ThrowingTracker());
        using (var unit = factory.Begin())
        {
            unit.Movies.Create(new MovieCatalogData(
                provider: "tmdb", externalId: "301", title: "Committed", originalTitle: null, year: 2026,
                overview: null, genres: ["Drama"], runtimeMinutes: 90, rating: null,
                posterReference: null, metadataStatus: MetadataStatus.Ready), Now);
            unit.Commit(); // callback throws internally; commit is already durable
            Assert.Throws<InvalidOperationException>(() => unit.Commit());
        }

        Assert.Equal(1, ScalarLong("SELECT COUNT(*) FROM movies WHERE external_id = '301';"));
    }

    // ------------------------------------------------------------- A-M9

    [Fact]
    public void CatalogReads_OneCorruptGenresOrTimestampRow_DegradesInsteadOfKillingRead()
    {
        var movieId = SeedMovie("401", "Corrupt Movie");
        Exec("UPDATE movies SET genres = 'not json', date_added = 'garbage' WHERE id = $id;",
            ("$id", movieId));

        using (var connection = SqliteConnections.Open(_cs))
        {
            var movies = new MovieRepository(connection).ListAll();
            var movie = Assert.Single(movies);
            Assert.True(movie.Genres.IsEmpty);
            Assert.Equal(DateTimeOffset.MinValue, movie.DateAdded);
        }

        int showId;
        using (var connection = SqliteConnections.Open(_cs))
        {
            showId = new TvShowRepository(connection)
                .Create(new TvShowCatalogData("tmdb", "402", "Corrupt Show", year: 2026), Now).Id;
        }
        Exec("UPDATE tv_shows SET genres = '[123', created_at = 'garbage' WHERE id = $id;",
            ("$id", showId));

        using var showConnection = SqliteConnections.Open(_cs);
        var show = Assert.Single(new TvShowRepository(showConnection).ListAll());
        Assert.True(show.Genres.IsEmpty);
        Assert.Equal(DateTimeOffset.MinValue, show.CreatedAt);
    }

    // ------------------------------------------------------------- A-M10

    [Fact]
    public void ScrubSweep_FreshScrubTempIsPreserved_OldScrubTempIsSwept()
    {
        Directory.CreateDirectory(BackupDir);
        var fresh = Path.Combine(BackupDir, "library.x.db.aaaa.scrub.tmp");
        var old = Path.Combine(BackupDir, "library.y.db.bbbb.scrub.tmp");
        File.WriteAllText(fresh, "in flight");
        File.WriteAllText(old, "crashed");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddMinutes(-11));

        Assert.True(DatabaseSafetyBackup.ScrubLegacySecretsFromBackups(_cs));

        Assert.True(File.Exists(fresh));
        Assert.False(File.Exists(old));
    }

    // ------------------------------------------------------------- A-L1

    [Fact]
    public void RemoveDeletedMediaFiles_FileBackOnDisk_KeepsItsRow()
    {
        var movieId = SeedMovie("501");
        var backOnDisk = Path.Combine(_dir, "back.mkv");
        File.WriteAllText(backOnDisk, "bytes");
        _ = SeedMediaFile("back.mkv", movieId);
        _ = SeedMediaFile("gone.mkv", movieId);

        var deleted = new StorageAnalysisRepository(_cs)
            .RemoveDeletedMediaFiles([backOnDisk, Path.Combine(_dir, "gone.mkv")]);

        Assert.Equal(1, deleted);
        Assert.Equal(backOnDisk, ScalarString("SELECT current_path FROM media_files;"));
    }

    // ------------------------------------------------------------- A-L2

    [Fact]
    public void GetEntityIdsWithLanguage_BlankTitleRowIsNotCached_AndRegionalTagResolvesArabic()
    {
        Exec("""
            INSERT INTO localized_metadata(entity_type, entity_id, lang, title) VALUES
                ('movie', 1, 'ar', NULL),
                ('movie', 2, 'ar', '  '),
                ('movie', 3, 'ar', 'عنوان');
            """);

        var repo = new LocalizedMetadataRepository(_cs);
        var ids = repo.GetEntityIdsWithLanguage("movie", "ar-EG");

        Assert.Equal([3], ids.OrderBy(id => id).ToArray());
    }

    // ------------------------------------------------------------- A-L3 / A-L4

    [Fact]
    public void SetListLastSynced_PendingDeleteTombstoneSurvives()
    {
        var listId = _personal.CreateCustomList("Doomed list", Now);
        Exec("UPDATE custom_lists SET sync_status = 'PENDING_DELETE', is_deleted = 1 WHERE id = $id;",
            ("$id", listId));

        _personal.SetListLastSynced(listId, Now.AddMinutes(1));

        Assert.Equal("PENDING_DELETE",
            ScalarString($"SELECT sync_status FROM custom_lists WHERE id = {listId};"));
        Assert.Throws<ArgumentOutOfRangeException>(() => _personal.SetListLastSynced(0, Now));
    }

    [Fact]
    public void ClearTraktPendingActions_ClearsEveryQueue()
    {
        var listId = _personal.CreateCustomList("Queue list", Now);
        _personal.EnqueueTraktPendingWatched("MOVIE", 550, null, null, Now, true, Now);
        _personal.EnqueueTraktPendingWatchlist("MOVIE", 550, "ADD", Now);
        _personal.EnqueuePendingAction(listId, CustomListMediaKind.Movie, 550, "ADD", Now);

        _personal.ClearTraktPendingActions();

        Assert.Empty(_personal.ListTraktPendingWatched());
        Assert.Empty(_personal.ListTraktPendingWatchlist());
        Assert.Empty(_personal.ListPendingActions());
    }

    // ------------------------------------------------------------- A-L5

    [Fact]
    public void ListActive_NonPositiveLimit_ThrowsInsteadOfUnlimited()
    {
        var repo = new ViewingActivityRepository(_cs);
        Assert.Throws<ArgumentOutOfRangeException>(() => repo.ListActive(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => repo.ListActive(-1));
    }

    [Fact]
    public void ListUpcoming_InvalidAirDateAndCloudShow_DoNotConsumeLimit()
    {
        int validSecondId;
        using var connection = SqliteConnections.Open(_cs);
        var shows = new TvShowRepository(connection);
        var seasons = new TvSeasonRepository(connection);
        var episodes = new TvEpisodeRepository(connection);

        var show = shows.Create(new TvShowCatalogData("tmdb", "601", "Local Show", year: 2026), Now);
        var cloudShow = shows.Create(new TvShowCatalogData("tmdb", "602", "Cloud Show", year: 2026), Now);
        var season = seasons.Create(show.Id, 1, null, null, Now);
        var cloudSeason = seasons.Create(cloudShow.Id, 1, null, null, Now);

        var invalid = episodes.Create(season.Id, 1, "Invalid Date", null, 45,
            new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero), Now);
        episodes.Create(season.Id, 2, "Valid One", null, 45,
            new DateTimeOffset(2026, 12, 6, 0, 0, 0, TimeSpan.Zero), Now);
        validSecondId = episodes.Create(season.Id, 3, "Valid Two", null, 45,
            new DateTimeOffset(2026, 12, 7, 0, 0, 0, TimeSpan.Zero), Now).Id;
        episodes.Create(cloudSeason.Id, 1, "Cloud Ep", null, 45,
            new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero), Now);

        Exec("UPDATE tv_episodes SET air_date = '2026-12-05T99:99:99' WHERE id = $id;",
            ("$id", invalid.Id));
        Exec("UPDATE tv_shows SET is_cloud_only = 1 WHERE id = $id;", ("$id", cloudShow.Id));

        var upcoming = episodes.ListUpcoming(
            new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2027, 1, 3, 0, 0, 0, TimeSpan.Zero),
            limit: 2);

        Assert.Equal(new string?[] { "Valid One", "Valid Two" }, upcoming.Select(item => item.EpisodeTitle).ToArray());
        Assert.Equal(validSecondId, upcoming[1].EpisodeId);
    }

    [Fact]
    public void ListDuplicateEpisodeFiles_MissingFilesAreNotDuplicates()
    {
        using var connection = SqliteConnections.Open(_cs);
        var shows = new TvShowRepository(connection);
        var seasons = new TvSeasonRepository(connection);
        var episodes = new TvEpisodeRepository(connection);
        var mediaFiles = new MediaFileRepository(connection);

        var show = shows.Create(new TvShowCatalogData("tmdb", "701", "Dup Show", year: 2026), Now);
        var season = seasons.Create(show.Id, 1, null, null, Now);
        var duplicated = episodes.Create(season.Id, 1, "Duplicated", null, 45, null, Now);
        var singlePresent = episodes.Create(season.Id, 2, "Single Present", null, 45, null, Now);

        int AddFile(string name)
        {
            var path = Path.Combine(_dir, name);
            return mediaFiles.Add(
                new VerifiedMediaFileFacts(path, 100, ".mkv", null, null, null, Now)).Id;
        }

        var present1 = AddFile("dup1.mkv");
        var present2 = AddFile("dup2.mkv");
        var missing = AddFile("dup-missing.mkv");
        var onlyPresent = AddFile("only-present.mkv");
        var onlyMissing = AddFile("only-missing.mkv");
        episodes.LinkMediaFile(duplicated.Id, present1, Now);
        episodes.LinkMediaFile(duplicated.Id, present2, Now);
        episodes.LinkMediaFile(duplicated.Id, missing, Now);
        episodes.LinkMediaFile(singlePresent.Id, onlyPresent, Now);
        episodes.LinkMediaFile(singlePresent.Id, onlyMissing, Now);
        Exec($"UPDATE media_files SET status = 'MISSING' WHERE id IN ({missing}, {onlyMissing});");

        var groups = episodes.ListDuplicateEpisodeFiles();

        var group = Assert.Single(groups);
        Assert.Equal(1, group.EpisodeNumber);
        Assert.Equal(2, group.FilePaths.Count);
        Assert.DoesNotContain(group.FilePaths, path => path.Contains("missing"));
    }
}
