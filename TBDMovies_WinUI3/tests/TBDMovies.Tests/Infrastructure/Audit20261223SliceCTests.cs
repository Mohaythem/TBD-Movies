using System;
using System.Collections.Immutable;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Playback;
using TBDMovies.Application.Trakt;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Playback;
using TBDMovies.Tests.Application;
using TBDMovies.FileSystem.Inspection;
using TBDMovies.Infrastructure.Persistence;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Xunit;

namespace TBDMovies.Tests.Infrastructure;

/// <summary>
/// Regression tests for the 2026-12-23 slice-C deferred items: restore journal /
/// .pre-restore retention, NetworkReadGuard hung-poison probe + separate queue
/// deadline, and Playback Stop scrobble surviving its wait bound.
/// </summary>
public sealed class Audit20261223SliceCTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), $"tbdmovies_audit20261223c_{Guid.NewGuid():N}");
    private readonly string _dbPath;
    private readonly string _connectionString;
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    public Audit20261223SliceCTests()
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

    private string BackupDir => DatabaseSafetyBackup.BackupDirectoryFor(_connectionString);

    private void SeedMovie(int id)
    {
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO movies(id, provider, external_id, title, date_added, created_at, updated_at, genres, metadata_status)
            VALUES ($id, 'tmdb', $id, 'Seed', '2026-01-01', '2026-01-01', '2026-01-01', '[]', 'READY');
            """;
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    private static int CountMoviesIn(string dbPath)
    {
        var connString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();
        using var connection = new SqliteConnection(connString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM movies;";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private string[] RetainedPreRestoreBackups() =>
        Directory.Exists(BackupDir)
            ? Directory.GetFiles(BackupDir, "library.*.pre-restore.*.db")
            : [];

    // ---- Restore journal / .pre-restore retention ---------------------------

    [Fact]
    public void Restore_RetainsPreRestoreSnapshotAsListedBackup_AndRemovesJournal()
    {
        SeedMovie(1);
        var backup = DatabaseSafetyBackup.CreateVerifiedBackup(_connectionString);
        SeedMovie(2);

        DatabaseSafetyBackup.RestoreFromBackup(backup, _connectionString);

        Assert.Equal(1, CountMoviesIn(_dbPath));
        Assert.False(File.Exists(_dbPath + ".pre-restore"));
        Assert.False(File.Exists(_dbPath + ".restore-incoming"));
        Assert.False(File.Exists(_dbPath + ".restore.journal"));

        // The pre-restore state (2 movies) survives as a retained, restorable backup,
        // so a post-restore migration failure still has a way back.
        var retained = Assert.Single(RetainedPreRestoreBackups());
        Assert.Equal(2, CountMoviesIn(retained));
        Assert.Contains(DatabaseSafetyBackup.ListBackups(_connectionString), b => b.FilePath == retained);
    }

    [Fact]
    public void Restore_RetainsOrphanPreRestoreFromInterruptedRestore_InsteadOfDeletingIt()
    {
        SeedMovie(1);
        var backup = DatabaseSafetyBackup.CreateVerifiedBackup(_connectionString);
        SeedMovie(2);

        // Simulate an interrupted earlier restore leaving its snapshot behind.
        SqliteConnection.ClearAllPools();
        File.Copy(_dbPath, _dbPath + ".pre-restore");
        File.WriteAllText(_dbPath + ".restore.journal", "state=swapped\n");

        DatabaseSafetyBackup.RestoreFromBackup(backup, _connectionString);

        Assert.Equal(1, CountMoviesIn(_dbPath));
        Assert.False(File.Exists(_dbPath + ".restore.journal"));
        // Both the orphan snapshot and this restore's own snapshot were retained.
        var retained = RetainedPreRestoreBackups();
        Assert.Equal(2, retained.Length);
        Assert.All(retained, path => Assert.Equal(2, CountMoviesIn(path)));
    }

    [Fact]
    public void Reconcile_CorruptTargetWithJournal_RollsBackFromPreRestoreAndRetainsIt()
    {
        SeedMovie(1);
        SqliteConnection.ClearAllPools();
        File.Copy(_dbPath, _dbPath + ".pre-restore");
        File.WriteAllText(_dbPath + ".restore.journal", "state=swapped\n");
        File.WriteAllText(_dbPath + ".restore-incoming", "partial");
        File.WriteAllText(_dbPath, "torn write, not sqlite");

        Assert.True(DatabaseSafetyBackup.ReconcileInterruptedRestore(_connectionString));

        Assert.Equal(1, CountMoviesIn(_dbPath));
        Assert.False(File.Exists(_dbPath + ".restore.journal"));
        Assert.False(File.Exists(_dbPath + ".restore-incoming"));
        Assert.False(File.Exists(_dbPath + ".pre-restore"));
        var retained = Assert.Single(RetainedPreRestoreBackups());
        Assert.Equal(1, CountMoviesIn(retained));
    }

    [Fact]
    public void Reconcile_MissingTargetWithJournal_RestoresPreRestoreSnapshot()
    {
        SeedMovie(1);
        SqliteConnection.ClearAllPools();
        File.Copy(_dbPath, _dbPath + ".pre-restore");
        File.WriteAllText(_dbPath + ".restore.journal", "state=swapped\n");
        File.Delete(_dbPath);

        Assert.True(DatabaseSafetyBackup.ReconcileInterruptedRestore(_connectionString));

        Assert.Equal(1, CountMoviesIn(_dbPath));
        Assert.False(File.Exists(_dbPath + ".restore.journal"));
    }

    [Fact]
    public void Reconcile_NoArtifacts_ReturnsFalseAndLeavesDatabaseAlone()
    {
        SeedMovie(1);

        Assert.False(DatabaseSafetyBackup.ReconcileInterruptedRestore(_connectionString));
        Assert.Equal(1, CountMoviesIn(_dbPath));
    }

    // ---- NetworkReadGuard ----------------------------------------------------

    [Fact]
    public void Guard_ProbeAfterPoisonExpiry_LiftsPoisonWhileOriginalReadStillHung()
    {
        using var release = new ManualResetEventSlim(false);
        var guard = new NetworkReadGuard(TimeSpan.FromMilliseconds(50));

        var first = guard.Execute(
            @"\\server\share\hung.mkv",
            () => { release.Wait(); return true; },
            () => false);
        Assert.False(first);

        // Immediately afterwards the share is still poisoned: fail fast, no new I/O.
        var started = 0;
        Assert.False(guard.Execute(
            @"\\server\share\other.mkv",
            () => { Interlocked.Increment(ref started); return true; },
            () => false));
        Assert.Equal(0, started);

        // After the probe interval (max(4x timeout, 250ms)) one trial read goes
        // through; its success lifts the poison even though the original read is
        // still hung, so a recovered/slow share is not blacklisted indefinitely.
        Thread.Sleep(400);
        Assert.True(guard.Execute(@"\\server\share\probe.mkv", () => true, () => false));
        Assert.True(guard.Execute(@"\\server\share\after.mkv", () => true, () => false));

        release.Set();
    }

    [Fact]
    public async Task Guard_QueueWait_DoesNotBurnExecutionTimeout()
    {
        var guard = new NetworkReadGuard(TimeSpan.FromMilliseconds(200), maxConcurrencyPerShare: 1);
        using var holderStarted = new ManualResetEventSlim(false);

        var holder = Task.Run(() => guard.Execute(
            @"\\server\share\held.mkv",
            () => { holderStarted.Set(); Thread.Sleep(600); return true; },
            () => false,
            timeoutOverride: TimeSpan.FromSeconds(5)));
        Assert.True(holderStarted.Wait(TimeSpan.FromSeconds(2)));

        // Queues ~600ms for the slot, then reads for 500ms. With one shared deadline
        // the 1s budget would expire mid-read; with separate queue/execution
        // deadlines the read gets its full budget after acquiring the slot.
        var waiter = guard.Execute(
            @"\\server\share\waiter.mkv",
            () => { Thread.Sleep(500); return true; },
            () => false,
            timeoutOverride: TimeSpan.FromMilliseconds(1000));

        Assert.True(waiter);
        Assert.True(await holder);
    }

    [Fact]
    public void Guard_ShareKey_NormalizesDeviceUncSpelling()
    {
        Assert.Equal(@"\\SERVER\SHARE", NetworkReadGuard.ShareKey(@"\\.\UNC\server\share\file.mkv"));
    }

    // ---- Playback Stop scrobble ----------------------------------------------

    [Fact]
    public async Task Playback_StopWaitExpiry_DoesNotDropStop_AndLocalProgressPersistsFirst()
    {
        var factory = new CatalogUnitOfWorkFactory(_connectionString);
        int fileId;
        using (var uow = factory.Begin())
        {
            var movie = uow.Movies.Create(
                new MovieCatalogData(null, null, "Movie", null, 2020, null,
                    ImmutableArray<string>.Empty, null, null, null, MetadataStatus.Pending),
                Now);
            fileId = uow.MediaFiles.Add(
                new VerifiedMediaFileFacts(Path.Combine(_directory, "Movie.mkv"), 100, ".mkv", null, null, null, Now),
                movie.Id).Id;
            uow.Commit();
        }

        var personal = new PersonalLibraryRepository(_connectionString);
        personal.SavePlaybackProgress(fileId, 500.0, 3600.0, Now);

        var client = new BlockingStartTraktClient();
        var tracker = new PlaybackTrackingService(
            new CapturingLauncher(),
            traktDataClient: client,
            traktAuthService: new FakeTraktAuthService(),
            traktClientId: "cid",
            personalLibraryRepository: personal,
            clock: () => Now);
        var target = new PlaybackMediaTarget(
            fileId, Path.Combine(_directory, "Movie.mkv"), 3600.0,
            IsMovie: true, MovieTmdbId: 42, MovieTitle: "Movie");

        Assert.True(await tracker.StartPlaybackAsync(target));
        Assert.True(client.StartEntered.Wait(TimeSpan.FromSeconds(2)));

        // Stop is queued behind the blocked Start in the scrobble chain; the caller's
        // wait bound expires long before the Start returns.
        using var waitCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        await tracker.StopActivePlaybackAsync(waitCts.Token);

        // Local progress was persisted before/without waiting for the network, and
        // the Stop has not been sent yet — but it must not have been dropped.
        Assert.Equal(500.0, personal.GetPlaybackProgress(fileId)?.PositionSeconds);
        Assert.Equal(0, client.StopCalls);

        client.ReleaseStart.Set();
        Assert.True(SpinWait.SpinUntil(() => client.StopCalls == 1, TimeSpan.FromSeconds(2)),
            "Stop scrobble was dropped when the wait bound expired");
    }

    private sealed class CapturingLauncher : IPlayerProcessLauncher
    {
        public Task<bool> LaunchAndTrackAsync(
            string mediaPath,
            double startPositionSeconds,
            double? totalDurationSeconds,
            MediaPlayerType playerType,
            string? customPlayerPath,
            string? customArgsTemplate,
            Func<double, double?, Task> onPlaybackEnded,
            CancellationToken cancellationToken = default,
            Func<double, double?, bool, Task>? onProgressTick = null,
            string? subtitleFilePath = null) => Task.FromResult(true);
    }

    private sealed class FakeTraktAuthService : ITraktAuthService
    {
        public TraktAuthState GetAuthState() =>
            TraktAuthState.ConnectedState("dummy_user", DateTimeOffset.UtcNow.AddHours(1));
        public Task<string> GetAccessTokenAsync(bool forceRefresh = false, string? rejectedAccessToken = null, CancellationToken cancellationToken = default) =>
            Task.FromResult("dummy_token");
        public Task<TraktDeviceCode> BeginDeviceAuthAsync(CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
        public Task<TraktAuthState> CompleteDeviceAuthAsync(TraktDeviceCode deviceCode, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RejectAccessTokenAsync(string rejectedAccessToken, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public Task<bool> RecordVerifiedAccountAsync(string accountId, string expectedAccessToken, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private sealed class BlockingStartTraktClient : TraktDataClientStubBase
    {
        public ManualResetEventSlim StartEntered { get; } = new(false);
        public ManualResetEventSlim ReleaseStart { get; } = new(false);
        private int _stopCalls;
        public int StopCalls => Volatile.Read(ref _stopCalls);

        public override Task<TraktScrobbleResult> ScrobbleStartAsync(
            TraktScrobblePayload payload, string clientId, string accessToken,
            CancellationToken cancellationToken = default)
        {
            return Task.Run(() =>
            {
                StartEntered.Set();
                ReleaseStart.Wait();
                return new TraktScrobbleResult(true, "start", payload.Progress);
            });
        }

        public override Task<TraktScrobbleResult> ScrobbleStopAsync(
            TraktScrobblePayload payload, string clientId, string accessToken,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _stopCalls);
            return Task.FromResult(new TraktScrobbleResult(true, "pause", payload.Progress));
        }
    }
}
