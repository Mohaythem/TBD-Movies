using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Diagnostics;
using TBDMovies.Domain.Core.Safety;

namespace TBDMovies.Infrastructure.Persistence;

/// <summary>Raised when a required safety backup cannot be created, verified, or restored.</summary>
public sealed class DatabaseBackupException : Exception
{
    public DatabaseBackupException(string message) : base(message) { }
    public DatabaseBackupException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>Summary facts for a verified, restorable database backup file on disk.</summary>
public sealed record DatabaseBackupSummary(
    string FilePath,
    string FileName,
    DateTimeOffset CreatedAt,
    long SizeBytes,
    int SchemaVersion);

/// <summary>
/// Automatic pre-operation safety backups for the local library database. Before a risky database
/// mutation (a forward schema migration of an existing database, a destructive catalog clear) TBDMovies
/// creates a consistent SQLite snapshot, verifies it, and only then lets the mutation proceed. If the
/// backup cannot be created or verified, the caller must abort and leave the database untouched
/// (fail closed). This is not the future portable-backup feature: backups are internal, local, and
/// bounded.
/// </summary>
public static class DatabaseSafetyBackup
{
    /// <summary>Known-good automatic backups kept per database. Older automatic backups are pruned while manual backups are preserved.</summary>
    public const int RetentionCount = 15;

    /// <summary>Default cadence for automatic weekly backups created in the background.</summary>
    public static readonly TimeSpan WeeklyBackupInterval = TimeSpan.FromDays(7);

    /// <summary>Minimum age before a leftover <c>*.scrub.tmp*</c> file may be swept by retention pruning.</summary>
    internal static readonly TimeSpan StaleScrubTempMaxAge = TimeSpan.FromMinutes(10);

    private const string LegacySecretKeysSqlList =
        "'tmdb_read_access_token', 'tmdb_credential_dpapi', 'trakt_credential_dpapi', 'subdl_api_key', 'security_vacuum_pending'";

    private static readonly string[] SqliteSidecarSuffixes = ["-wal", "-shm", "-journal"];

    /// <summary>The dedicated backup directory beside the database file.</summary>
    public static string BackupDirectoryFor(string connectionString)
    {
        var dataSource = new SqliteConnectionStringBuilder(connectionString).DataSource;
        if (string.IsNullOrWhiteSpace(dataSource))
            throw new DatabaseBackupException("The database connection has no file to back up.");
        var directory = Path.GetDirectoryName(Path.GetFullPath(dataSource))
            ?? throw new DatabaseBackupException("Cannot resolve the database directory.");
        return Path.Combine(directory, "backups");
    }

    /// <summary>
    /// Creates and verifies a snapshot of the database at <paramref name="connectionString" />.
    /// Opens the source connection, resolves its schema version, and delegates to the main backup implementation.
    /// </summary>
    public static string CreateVerifiedBackup(string connectionString, string label = "manual", bool pruneOldBackups = true)
    {
        var target = new SqliteConnectionStringBuilder(connectionString).DataSource;
        if (string.IsNullOrWhiteSpace(target) || !File.Exists(target))
            throw new DatabaseBackupException("The database file does not exist.");

        if (!VerifyBackup(target, out var version))
            throw new DatabaseBackupException("The source database failed verification.");

        var sourceConnStr = new SqliteConnectionStringBuilder
        {
            DataSource = target,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();

        using var source = new SqliteConnection(sourceConnStr);
        source.Open();
        return CreateVerifiedBackup(source, connectionString, version, label, pruneOldBackups);
    }

    /// <summary>
    /// Creates a verified automatic weekly backup if no weekly backup exists yet or the newest one
    /// is at least <paramref name="interval" /> old (defaults to 7 days). Returns the created backup
    /// path, or <c>null</c> if a fresh weekly backup already exists or the database file is absent.
    /// </summary>
    public static string? EnsureWeeklyBackupIfDue(
        string connectionString,
        DateTimeOffset? nowUtc = null,
        TimeSpan? interval = null)
    {
        var target = new SqliteConnectionStringBuilder(connectionString).DataSource;
        if (string.IsNullOrWhiteSpace(target) || !File.Exists(target))
            return null;

        var backupDirectory = BackupDirectoryFor(connectionString);
        if (IsReparsePoint(backupDirectory))
            return null;

        var effectiveNow = nowUtc ?? DateTimeOffset.UtcNow;
        var effectiveInterval = interval ?? WeeklyBackupInterval;
        if (effectiveInterval <= TimeSpan.Zero)
            effectiveInterval = WeeklyBackupInterval;

        if (Directory.Exists(backupDirectory))
        {
            string? newestWeeklyPath = null;
            DateTimeOffset? newestWeekly = null;
            try
            {
                foreach (var path in Directory.GetFiles(backupDirectory, "library.*.db"))
                {
                    var fileName = Path.GetFileName(path);
                    if (fileName.Contains(".scrub.tmp", StringComparison.OrdinalIgnoreCase)
                        || !IsWeeklyBackupFileName(fileName)
                        || IsReparsePoint(path))
                    {
                        continue;
                    }

                    var ts = TryParseBackupTimestampUtc(fileName, out var parsed)
                        ? parsed
                        : new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);

                    // A-H3: a future-dated name (clock skew / planted file) must not
                    // suppress weekly backups until filename-date + interval. Allow
                    // only a small skew for a clock that moved backwards slightly.
                    if (ts > effectiveNow.AddHours(1))
                    {
                        continue;
                    }

                    if (!newestWeekly.HasValue || ts > newestWeekly.Value)
                    {
                        newestWeekly = ts;
                        newestWeeklyPath = path;
                    }
                }
            }
            catch
            {
                // Best-effort enumeration; fall through to create a fresh backup if unreadable.
            }

            // A-H3: freshness by filename alone is not enough — a corrupt/truncated
            // weekly (crash mid-copy, disk error) would otherwise suppress every
            // subsequent weekly while looking healthy. Verify the newest candidate
            // before deciding no backup is due.
            if (newestWeekly.HasValue
                && newestWeeklyPath is not null
                && (effectiveNow - newestWeekly.Value) < effectiveInterval
                && VerifyBackup(newestWeeklyPath, out _))
            {
                return null;
            }
        }

        return CreateVerifiedBackup(connectionString, label: "weekly", pruneOldBackups: true);
    }

    internal static bool IsManualBackupFileName(string? fileName) =>
        HasBackupLabel(fileName, "manual");

    internal static bool IsWeeklyBackupFileName(string? fileName) =>
        HasBackupLabel(fileName, "weekly");

    private static bool HasBackupLabel(string? fileName, string expectedLabel)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return false;

        // Format: library.{stamp}.v{version}.{label}.{token}.db
        var parts = fileName.Split('.');
        return parts.Length >= 6
            && string.Equals(parts[0], "library", StringComparison.OrdinalIgnoreCase)
            && string.Equals(parts[3], expectedLabel, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParseBackupTimestampUtc(string fileName, out DateTimeOffset timestampUtc)
    {
        timestampUtc = default;
        var parts = fileName.Split('.');
        if (parts.Length < 6)
            return false;

        return DateTimeOffset.TryParseExact(
            parts[1],
            "yyyyMMdd'T'HHmmssfff'Z'",
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
            out timestampUtc);
    }

    /// <summary>
    /// Creates and verifies a snapshot of the database that <paramref name="source" /> is connected to.
    /// Returns the backup path. Throws <see cref="DatabaseBackupException" /> on any failure and removes
    /// a partial file, so the source is left untouched.
    /// </summary>
    public static string CreateVerifiedBackup(
        SqliteConnection source, string connectionString, int sourceVersion, string label,
        bool pruneOldBackups = true)
    {
        var backupDirectory = BackupDirectoryFor(connectionString);
        var backupPath = string.Empty;
        try
        {
            if (IsReparsePoint(backupDirectory))
                throw new DatabaseBackupException("The backup directory is a reparse point.");

            Directory.CreateDirectory(backupDirectory);
            if (IsReparsePoint(backupDirectory))
                throw new DatabaseBackupException("The backup directory is a reparse point.");

            var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'", System.Globalization.CultureInfo.InvariantCulture);
            // A random token keeps two same-millisecond, same-label backups from colliding, so a rapid
            // or concurrent protected operation is never turned into a fail-closed abort by a name clash.
            var token = Guid.NewGuid().ToString("N")[..8];
            backupPath = Path.Combine(backupDirectory, $"library.{stamp}.v{sourceVersion}.{Sanitize(label)}.{token}.db");
            if (File.Exists(backupPath) || IsReparsePoint(backupPath))
                throw new DatabaseBackupException($"A backup already exists at '{backupPath}'.");

            // The SQLite online backup API copies a consistent snapshot, including committed WAL pages,
            // into a fresh standalone database file - never a raw byte copy that can miss WAL state.
            // Pooling is disabled so the destination handle is released immediately and the file can be
            // verified, pruned, or deleted without a lingering pooled handle holding it open.
            var destConnString = new SqliteConnectionStringBuilder
            {
                DataSource = backupPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            }.ToString();

            SqliteConnection? openedDestination = null;
            try
            {
                using var destination = new SqliteConnection(destConnString);
                openedDestination = destination;
                destination.Open();
                using (var pragmaCmd = destination.CreateCommand())
                {
                    pragmaCmd.CommandText = "PRAGMA secure_delete = ON;";
                    pragmaCmd.ExecuteNonQuery();
                }
                source.BackupDatabase(destination);
                using (var modeCmd = destination.CreateCommand())
                {
                    modeCmd.CommandText = "PRAGMA journal_mode = DELETE;";
                    modeCmd.ExecuteNonQuery();
                }
            }
            finally
            {
                if (openedDestination is not null)
                {
                    try { SqliteConnection.ClearPool(openedDestination); } catch { }
                }
            }
        }
        catch (DatabaseBackupException)
        {
            throw;
        }
        catch (Exception exception)
        {
            TryDelete(backupPath);
            throw new DatabaseBackupException("Failed to create the safety backup.", exception);
        }

        if (!VerifyBackup(backupPath, out var verifiedVersion) || verifiedVersion != sourceVersion)
        {
            TryDelete(backupPath);
            throw new DatabaseBackupException($"The safety backup at '{backupPath}' failed verification.");
        }

        // Prune only after the new backup is verified, and never touch it, so retention can never delete
        // the only valid copy or a just-created replacement. Migration callers defer pruning until the
        // complete upgrade commits, so repeated failed retries retain the last clean recovery point.
        if (pruneOldBackups)
            PruneOldBackups(backupDirectory, keep: backupPath);
        return backupPath;
    }

    /// <summary>Prunes migration backups after the protected upgrade has committed successfully.</summary>
    internal static void PruneAfterSuccessfulMigration(string backupPath)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(backupPath));
        if (!string.IsNullOrWhiteSpace(directory))
            PruneOldBackups(directory, keep: backupPath);
    }

    /// <summary>
    /// Opens the backup read-only and proves it is structurally usable: an integrity check passes and
    /// the schema version can be read. Does not touch the source database.
    /// </summary>
    public static bool VerifyBackup(string backupPath, out int userVersion)
    {
        userVersion = -1;
        if (string.IsNullOrWhiteSpace(backupPath)
            || IsReparsePoint(backupPath)
            || HasReparseSidecar(backupPath)
            || !File.Exists(backupPath))
        {
            return false;
        }

        SqliteConnection? openedConnection = null;
        try
        {
            var connString = new SqliteConnectionStringBuilder
            {
                DataSource = backupPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString();

            using var connection = new SqliteConnection(connString);
            openedConnection = connection;
            connection.Open();
            using (var integrity = connection.CreateCommand())
            {
                integrity.CommandText = "PRAGMA integrity_check;";
                if (integrity.ExecuteScalar() as string != "ok") return false;
            }
            using var version = connection.CreateCommand();
            version.CommandText = "PRAGMA user_version;";
            userVersion = Convert.ToInt32(version.ExecuteScalar());
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (openedConnection is not null)
            {
                try { SqliteConnection.ClearPool(openedConnection); } catch { }
            }
        }
    }

    /// <summary>
    /// Backend restore primitive. Replaces the database at <paramref name="connectionString" /> with a
    /// verified, compatible backup. The caller must ensure TBDMovies is not using the database (hold the
    /// single-instance guard). The current database is preserved with a WAL-safe snapshot, the
    /// replacement is staged and swapped in with an atomic same-volume replace, and the result is
    /// validated; on failure the original is rolled back. The live WAL is checkpointed into the
    /// main file before sidecars are removed, so a crash before the replace cannot strand
    /// committed pages in a deleted -wal. The restore is journaled
    /// (<c>library.db.restore.journal</c>, fsynced state transitions) and the pre-restore
    /// snapshot is never simply deleted: on success it is retained as a timestamped
    /// <c>library.*.pre-restore.*.db</c> backup (visible in <see cref="ListBackups" />,
    /// subject to normal retention pruning), so it survives the caller's post-restore
    /// migration failing or the process dying after the swap. An interrupted restore's
    /// journal/.pre-restore/.restore-incoming orphans are reconciled at the start of the
    /// next restore and via <see cref="ReconcileInterruptedRestore" /> (which the app
    /// should also call at startup, before migrating). This primitive IS wired into the
    /// Settings restore workflow.
    /// </summary>
    /// <summary>
    /// Returns true only when <paramref name="backupPath" /> resolves cleanly inside the dedicated
    /// <c>backups/</c> directory for <paramref name="connectionString" />, and neither the backup
    /// directory nor the backup file is a reparse point.
    /// </summary>
    public static bool IsWithinBackupDirectory(string backupPath, string connectionString)
    {
        if (string.IsNullOrWhiteSpace(backupPath) || string.IsNullOrWhiteSpace(connectionString))
        {
            return false;
        }

        string backupDirectory;
        string fullBackupPath;
        try
        {
            backupDirectory = Path.GetFullPath(BackupDirectoryFor(connectionString));
            fullBackupPath = Path.GetFullPath(backupPath);
        }
        catch
        {
            return false;
        }

        if (IsReparsePoint(backupDirectory) || IsReparsePoint(fullBackupPath))
        {
            return false;
        }

        var normalizedRoot = backupDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        if (!fullBackupPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Also reject any intermediate reparse-point subdirectory inside backups/.
        var currentDir = Path.GetDirectoryName(fullBackupPath);
        while (!string.IsNullOrWhiteSpace(currentDir)
            && currentDir.Length > backupDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Length)
        {
            if (IsReparsePoint(currentDir))
            {
                return false;
            }
            currentDir = Path.GetDirectoryName(currentDir);
        }

        return true;
    }

    public static void RestoreFromBackup(string backupPath, string connectionString)
    {
        var target = new SqliteConnectionStringBuilder(connectionString).DataSource;
        var dataDir = string.IsNullOrWhiteSpace(target) ? null : Path.GetDirectoryName(Path.GetFullPath(target));

        if (!IsWithinBackupDirectory(backupPath, connectionString))
        {
            SecurityDiagnostics.Record(
                "DatabaseRestore",
                $"Refused restore path outside backup directory: '{backupPath}'.",
                dataDir);
            throw new DatabaseBackupException($"Refusing to restore from '{backupPath}' because it is outside the backups directory.");
        }

        // Accept only a structurally sound TBDMovies database within the supported schema range, so a
        // restore can never overwrite the library with an unrelated or unsupported-version file.
        if (!IsRestorableDatabase(backupPath, out _))
            throw new DatabaseBackupException($"The backup at '{backupPath}' is not a restorable TBDMovies database.");

        if (string.IsNullOrWhiteSpace(target))
            throw new DatabaseBackupException("The database connection has no file to restore into.");
        target = Path.GetFullPath(target);

        dataDir = Path.GetDirectoryName(target);
        if (!string.IsNullOrWhiteSpace(dataDir) && IsReparsePoint(dataDir))
            throw new DatabaseBackupException($"Refusing to restore into reparse-point directory '{dataDir}'.");
        if (IsReparsePoint(target) || HasReparseSidecar(target))
            throw new DatabaseBackupException($"Refusing to restore over reparse-point target or sidecar '{target}'.");

        using var gate = DatabaseWriteGate.Enter(connectionString);
        SqliteConnection.ClearAllPools();

        // Reconcile any interrupted earlier restore first. Crucially, an existing
        // .pre-restore is RETAINED as a timestamped backup here, never silently deleted
        // to make room for this restore's snapshot: it may be the only copy of the
        // library as it was before that earlier (possibly crashed) restore.
        var preRestore = target + ".pre-restore";
        var incoming = target + ".restore-incoming";
        var journal = target + ".restore.journal";
        ReconcileInterruptedRestoreLocked(target, connectionString);
        if (File.Exists(preRestore) || Directory.Exists(preRestore))
            throw new DatabaseBackupException(
                "A previous pre-restore snapshot could not be retained; refusing to overwrite it. Restore aborted, database untouched.");
        DeleteFileAndSidecarsOrThrow(incoming);

        // Journal before touching anything, so a crash at any later point leaves
        // evidence reconciliation can act on. Fail closed if the journal cannot be
        // written durably.
        WriteRestoreJournalOrThrow(journal, "staged", backupPath);

        // Preserve the current database with a WAL-safe snapshot, not a raw main-file copy, so committed
        // pages still in the WAL are captured in the preserved copy. Fail closed if .pre-restore or
        // .restore-incoming (or any of their SQLite sidecars) was planted as a reparse point.
        // True only when the live database was readable SQLite and the snapshot captured it
        // WAL-safely. The raw-copy fallback below guarantees an empty/absent WAL, so only the
        // readable path needs (and can survive) a checkpoint before sidecars are removed.
        var liveDatabaseReadable = false;
        if (File.Exists(target))
        {
            SqliteConnection? openedLive = null;
            SqliteConnection? openedSnapshot = null;
            try
            {
                var liveConnString = new SqliteConnectionStringBuilder
                {
                    DataSource = target,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false
                }.ToString();
                var snapshotConnString = new SqliteConnectionStringBuilder
                {
                    DataSource = preRestore,
                    Mode = SqliteOpenMode.ReadWriteCreate,
                    Pooling = false
                }.ToString();

                using var live = new SqliteConnection(liveConnString);
                openedLive = live;
                live.Open();
                using (var busyCmd = live.CreateCommand())
                {
                    busyCmd.CommandText = "PRAGMA busy_timeout = 10000;";
                    busyCmd.ExecuteNonQuery();
                }
                using var snapshot = new SqliteConnection(snapshotConnString);
                openedSnapshot = snapshot;
                snapshot.Open();
                using (var pragmaCmd = snapshot.CreateCommand())
                {
                    pragmaCmd.CommandText = "PRAGMA secure_delete = ON;";
                    pragmaCmd.ExecuteNonQuery();
                }
                live.BackupDatabase(snapshot);
                using (var modeCmd = snapshot.CreateCommand())
                {
                    modeCmd.CommandText = "PRAGMA journal_mode = DELETE;";
                    modeCmd.ExecuteNonQuery();
                }

                liveDatabaseReadable = true;
            }
            catch (Exception ex)
            {
                DeleteFileAndSidecarsOrThrow(preRestore);
                var walPath = target + "-wal";
                if (File.Exists(walPath))
                {
                    long walLength;
                    try
                    {
                        walLength = new FileInfo(walPath).Length;
                    }
                    catch
                    {
                        walLength = -1;
                    }

                    if (walLength != 0)
                    {
                        throw new DatabaseBackupException(
                            "Failed to create a WAL-safe pre-restore snapshot while a non-empty WAL file exists.",
                            ex);
                    }
                }

                // The current database is not a usable SQLite file and has no active WAL; keep a raw copy as best-effort evidence.
                if (IsReparsePoint(target))
                    throw new DatabaseBackupException($"Refusing to copy reparse-point target '{target}'.");
                File.Copy(target, preRestore, overwrite: true);
                ClearReadOnlyBestEffort(preRestore);
            }
            finally
            {
                if (openedSnapshot is not null)
                {
                    try { SqliteConnection.ClearPool(openedSnapshot); } catch { }
                }
                if (openedLive is not null)
                {
                    try { SqliteConnection.ClearPool(openedLive); } catch { }
                }
            }
        }

        if (liveDatabaseReadable)
        {
            // Fold every committed WAL page into the main file BEFORE the swap removes sidecars.
            // Deleting a non-empty -wal first would leave the live main file missing those pages
            // if the process died before File.Replace; after a truncating checkpoint the main
            // file is complete on its own, so that crash window loses nothing. If the checkpoint
            // cannot complete (a reader outside the write gate holds a snapshot), abort here —
            // before staging or touching the target — instead of deleting the only copy of
            // those pages. The .pre-restore snapshot and journal stay behind as evidence;
            // the next restore (or startup reconciliation) retains the snapshot as a
            // timestamped backup instead of deleting it.
            CheckpointWalOrThrow(target);
        }

        WriteRestoreJournalOrThrow(journal, "snapshot-ready", backupPath);

        // Stage the replacement, then swap it in atomically on the same volume. Removing a stale WAL/SHM
        // sidecar is fatal before any swap, so the swapped-in file is authoritative.
        DeleteFileAndSidecarsOrThrow(incoming);
        // A-M4: remember whether a live DB existed at all. With no original and no
        // .pre-restore snapshot, rollback means removing the swapped-in file again,
        // not leaving an unverified restore behind as the library.
        var targetExistedBeforeSwap = File.Exists(target);
        var swappedIn = false;
        try
        {
            if (IsReparsePoint(incoming) || HasReparseSidecar(incoming))
                throw new DatabaseBackupException($"Refusing to stage restore into reparse-point '{incoming}'.");
            File.Copy(backupPath, incoming, overwrite: true);
            ClearReadOnlyBestEffort(incoming);
            if (IsReparsePoint(target) || HasReparseSidecar(target))
                throw new DatabaseBackupException($"Refusing to overwrite reparse-point target '{target}'.");
            ClearReadOnlyBestEffort(target);
            DeleteOrThrow(target + "-wal");
            DeleteOrThrow(target + "-shm");
            DeleteOrThrow(target + "-journal");
            // Record swap intent durably BEFORE the atomic replace: after this point a
            // crash leaves journal=swapped with either the old or the new target, and
            // reconciliation decides from the files themselves (both outcomes are safe
            // because the pre-restore snapshot is retained either way).
            WriteRestoreJournalOrThrow(journal, "swapped", backupPath);
            if (File.Exists(target))
                File.Replace(incoming, target, destinationBackupFileName: null);
            else
                File.Move(incoming, target);
            swappedIn = true;

            if (!IsRestorableDatabase(target, out _))
                throw new DatabaseBackupException("The restored database failed verification.");

            WriteRestoreJournalOrThrow(journal, "verified", backupPath);

            // Retain, never delete, the pre-restore snapshot: the caller's post-restore
            // migration has not run yet, and if it fails (or the process dies) this
            // retained backup is the way back. Best-effort: if retention fails the
            // .pre-restore file itself is left in place for reconciliation, and the
            // verified restore still stands.
            RetainPreRestoreBestEffort(preRestore, connectionString);
            TryDelete(journal);

            SqliteConnection.ClearAllPools();
            SqliteConnections.ClearWalCache();
        }
        catch
        {
            TryDelete(incoming);
            var rollbackOk = !File.Exists(preRestore);
            if (swappedIn && !targetExistedBeforeSwap && !File.Exists(preRestore))
            {
                // A-M4: there was no original database to roll back to, so restore
                // the original absence instead of keeping the unverified file.
                TryDelete(target);
                rollbackOk = !File.Exists(target);
            }
            if (!IsReparsePoint(preRestore) && File.Exists(preRestore) && !IsReparsePoint(target))
            {
                try
                {
                    ClearReadOnlyBestEffort(target);
                    // The swapped-in file (or its verification open) may have left -wal/-shm beside
                    // the target; pairing those foreign sidecars with the rolled-back main file
                    // would corrupt the next open. The snapshot is journal_mode=DELETE and complete
                    // on its own, so clear sidecars first. Best-effort: a delete failure here must
                    // not mask the original error or skip the rollback copy.
                    TryDeleteSidecarsOnly(target);
                    File.Copy(preRestore, target, overwrite: true); // roll back the current data
                    rollbackOk = true;
                }
                catch (Exception rollbackException)
                {
                    // Never let a failed rollback mask the original restore error, and
                    // keep journal + .pre-restore in place so reconciliation can retry.
                    SecurityDiagnostics.Record(
                        "DatabaseRestore",
                        $"Rollback from pre-restore snapshot failed: {rollbackException.GetType().Name}: {rollbackException.Message}",
                        dataDir);
                }
            }

            if (rollbackOk)
            {
                RetainPreRestoreBestEffort(preRestore, connectionString);
                TryDelete(journal);
            }

            SqliteConnection.ClearAllPools();
            SqliteConnections.ClearWalCache();
            throw;
        }
    }

    /// <summary>
    /// Reconciles an interrupted restore for the database at <paramref name="connectionString" />:
    /// if a restore journal or .pre-restore/.restore-incoming orphans are present, the live
    /// database is left whole (rolled back from the pre-restore snapshot when it is missing
    /// or unreadable and the snapshot is restorable), the pre-restore snapshot is retained
    /// as a timestamped backup instead of deleted, and the journal/incoming orphans are
    /// removed. Returns true when anything was reconciled. The app should call this at
    /// startup, after claiming the single-instance guard and before migrating; it is also
    /// run at the start of every <see cref="RestoreFromBackup" />.
    /// </summary>
    public static bool ReconcileInterruptedRestore(string connectionString)
    {
        var target = new SqliteConnectionStringBuilder(connectionString).DataSource;
        if (string.IsNullOrWhiteSpace(target))
            throw new DatabaseBackupException("The database connection has no file to reconcile.");
        target = Path.GetFullPath(target);

        var dataDir = Path.GetDirectoryName(target);
        if (!string.IsNullOrWhiteSpace(dataDir) && IsReparsePoint(dataDir))
            throw new DatabaseBackupException($"Refusing to reconcile in reparse-point directory '{dataDir}'.");
        if (IsReparsePoint(target) || HasReparseSidecar(target))
            throw new DatabaseBackupException($"Refusing to reconcile over reparse-point target or sidecar '{target}'.");

        using var gate = DatabaseWriteGate.Enter(connectionString);
        SqliteConnection.ClearAllPools();
        var reconciled = ReconcileInterruptedRestoreLocked(target, connectionString);
        if (reconciled)
        {
            SqliteConnection.ClearAllPools();
            SqliteConnections.ClearWalCache();
        }

        return reconciled;
    }

    /// <summary>Caller must hold the database write gate.</summary>
    private static bool ReconcileInterruptedRestoreLocked(string target, string connectionString)
    {
        var preRestore = target + ".pre-restore";
        var incoming = target + ".restore-incoming";
        var journal = target + ".restore.journal";

        // Fail closed on planted reparse points, exactly as the restore itself does.
        foreach (var path in new[] { preRestore, incoming, journal })
        {
            if (IsReparsePoint(path) || HasReparseSidecar(path))
                throw new DatabaseBackupException($"Refusing to reconcile reparse-point restore artifact '{path}'.");
        }

        var hasJournal = File.Exists(journal) || Directory.Exists(journal);
        var hasPreRestore = File.Exists(preRestore) || Directory.Exists(preRestore);
        var hasIncoming = File.Exists(incoming) || Directory.Exists(incoming)
            || SqliteSidecarSuffixes.Any(suffix => File.Exists(incoming + suffix));
        if (!hasJournal && !hasPreRestore && !hasIncoming)
        {
            // Sidecars without their main file cannot recover anything; sweep them so a
            // later snapshot is not paired with foreign WAL pages.
            TryDeleteSidecarsOnly(preRestore);
            return false;
        }

        if (File.Exists(preRestore))
        {
            if (!File.Exists(target) && hasJournal)
            {
                // Crash left no live database; the snapshot is the only copy. Put it back
                // (with any sidecars) rather than letting startup create an empty library.
                TryDeleteSidecarsOnly(target);
                ClearReadOnlyBestEffort(preRestore);
                File.Move(preRestore, target);
                foreach (var suffix in SqliteSidecarSuffixes)
                {
                    if (File.Exists(preRestore + suffix) && !IsReparsePoint(preRestore + suffix))
                        File.Move(preRestore + suffix, target + suffix, overwrite: true);
                }
            }
            else if (File.Exists(target)
                && !VerifyBackup(target, out _))
            {
                var preRestoreHadSidecars = HasAnySidecar(preRestore);
                if (IsRestorableDatabase(preRestore, out _))
                {
                    // Live file is unreadable (crash mid-swap or torn write) and the snapshot
                    // is sound: roll back, then retain the snapshot as a backup as well.
                    // VerifyBackup (not IsRestorableDatabase) judges the live file so a
                    // newer-schema database is never rolled back just for being newer.
                    ClearReadOnlyBestEffort(target);
                    TryDeleteSidecarsOnly(target);
                    File.Copy(preRestore, target, overwrite: true);
                    // Opening a WAL-header snapshot read-only in IsRestorableDatabase can
                    // materialize an empty -shm/-wal sidecar; strip it when the snapshot
                    // originally had none so RetainPreRestoreBestEffort keeps it restorable.
                    if (!preRestoreHadSidecars)
                        TryDeleteSidecarsOnly(preRestore);
                    RetainPreRestoreBestEffort(preRestore, connectionString);
                }
                else
                {
                    RetainPreRestoreBestEffort(preRestore, connectionString);
                }
            }
            else
            {
                // Live database is whole (or absent without a journal): the snapshot is
                // retained as a timestamped backup, never deleted outright.
                RetainPreRestoreBestEffort(preRestore, connectionString);
            }
        }

        // The incoming file is only ever a copy of a backup that still exists in
        // backups/, so removing it loses nothing. The journal has served its purpose
        // once the files above are settled; if the pre-restore snapshot could not be
        // retained it is still on disk and the caller decides whether to proceed.
        DeleteFileAndSidecarsOrThrow(incoming);
        DeleteOrThrow(journal);
        return true;
    }

    /// <summary>
    /// Moves a .pre-restore snapshot into <c>backups/</c> as a timestamped retained backup
    /// and returns its path, or null when there is nothing to retain or retention failed
    /// (in which case the snapshot file is left exactly where it was — retention failure
    /// must never become deletion). A snapshot that is a restorable TBDMovies database
    /// gets a normal <c>library.*.pre-restore.*.db</c> name: it shows in
    /// <see cref="ListBackups" />, is covered by the legacy-secret scrub, and is bounded
    /// by normal retention pruning. Anything else (raw copy of a corrupt database,
    /// newer-schema snapshot, snapshot with sidecars) is kept as <c>*.db.retained</c>,
    /// pruned to the newest two.
    /// </summary>
    private static string? RetainPreRestoreBestEffort(string preRestore, string connectionString)
    {
        if (!File.Exists(preRestore))
            return null;

        try
        {
            if (IsReparsePoint(preRestore) || HasReparseSidecar(preRestore))
                return null;

            var backupDirectory = BackupDirectoryFor(connectionString);
            if (IsReparsePoint(backupDirectory))
                return null;
            Directory.CreateDirectory(backupDirectory);
            if (IsReparsePoint(backupDirectory))
                return null;

            var hasSidecars = HasAnySidecar(preRestore);
            var version = 0;
            var restorable = !hasSidecars && IsRestorableDatabase(preRestore, out version);
            var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'", System.Globalization.CultureInfo.InvariantCulture);
            var token = Guid.NewGuid().ToString("N")[..8];
            var retainedName = restorable
                ? $"library.{stamp}.v{version}.pre-restore.{token}.db"
                : $"library.{stamp}.v0.pre-restore.{token}.db.retained";
            var retainedPath = Path.Combine(backupDirectory, retainedName);
            if (File.Exists(retainedPath) || IsReparsePoint(retainedPath))
                return null;

            ClearReadOnlyBestEffort(preRestore);
            File.Move(preRestore, retainedPath);
            foreach (var suffix in SqliteSidecarSuffixes)
            {
                if (File.Exists(preRestore + suffix) && !IsReparsePoint(preRestore + suffix))
                {
                    try { File.Move(preRestore + suffix, retainedPath + suffix, overwrite: true); }
                    catch { /* sidecar stays beside the old name; main file is retained */ }
                }
            }

            if (!restorable)
                PruneRetainedPreRestoreCopies(backupDirectory);
            return retainedPath;
        }
        catch (Exception ex)
        {
            SecurityDiagnostics.Record(
                "DatabaseRestore",
                $"Could not retain pre-restore snapshot (left in place): {ex.GetType().Name}: {ex.Message}",
                Path.GetDirectoryName(Path.GetFullPath(preRestore)));
            return null;
        }
    }

    private static void PruneRetainedPreRestoreCopies(string backupDirectory)
    {
        try
        {
            var retained = Directory.GetFiles(backupDirectory, "library.*.pre-restore.*.db.retained")
                .OrderByDescending(path => path, StringComparer.Ordinal)
                .ToList();
            foreach (var stale in retained.Skip(2))
            {
                TryDelete(stale);
            }
        }
        catch
        {
            // Best-effort bound only.
        }
    }

    private static void WriteRestoreJournalOrThrow(string journal, string state, string backupPath)
    {
        try
        {
            if (IsReparsePoint(journal) || Directory.Exists(journal))
                throw new IOException($"Refusing to write restore journal at '{journal}'.");
            var content = System.Text.Encoding.UTF8.GetBytes(
                $"state={state}\nbackup={backupPath}\nutc={DateTimeOffset.UtcNow:O}\n");
            using var stream = new FileStream(journal, FileMode.Create, FileAccess.Write, FileShare.None);
            stream.Write(content, 0, content.Length);
            stream.Flush(flushToDisk: true);
        }
        catch (Exception ex)
        {
            throw new DatabaseBackupException("Failed to write the restore journal; restore aborted.", ex);
        }
    }

    /// <summary>
    /// Lists all verified, restorable database backups in the database's dedicated backup directory,
    /// ordered newest first.
    /// </summary>
    public static IReadOnlyList<DatabaseBackupSummary> ListBackups(string connectionString)
    {
        var backupDir = BackupDirectoryFor(connectionString);
        if (!Directory.Exists(backupDir) || IsReparsePoint(backupDir))
            return Array.Empty<DatabaseBackupSummary>();

        var list = new List<DatabaseBackupSummary>();
        string[] files;
        try
        {
            files = Directory.GetFiles(backupDir, "*.db");
        }
        catch
        {
            // An unreadable backup directory must not crash the Settings page that
            // lists backups; it simply has nothing listable right now.
            return Array.Empty<DatabaseBackupSummary>();
        }
        foreach (var file in files)
        {
            try
            {
                if (IsRestorableDatabase(file, out var schemaVersion))
                {
                    var info = new FileInfo(file);
                    list.Add(new DatabaseBackupSummary(
                        info.FullName,
                        info.Name,
                        info.LastWriteTimeUtc,
                        info.Length,
                        schemaVersion));
                }
            }
            catch
            {
                // Ignore inaccessible or locked files during listing
            }
        }

        return list.OrderByDescending(b => b.CreatedAt).ToArray();
    }

    /// <summary>
    /// A backup is restorable only if it is structurally sound, carries a supported TBDMovies schema
    /// version, and has the core catalog table. This blocks overwriting the library with an unrelated or
    /// unsupported-version database.
    /// </summary>
    public static bool IsRestorableDatabase(string path, out int userVersion)
    {
        userVersion = -1;
        if (!VerifyBackup(path, out var version)) return false;
        if (version < 1 || version > Migrations.DatabaseMigrator.LatestVersion) return false;
        if (IsReparsePoint(path) || HasReparseSidecar(path)) return false;
        SqliteConnection? openedConnection = null;
        try
        {
            var connString = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString();

            using var connection = new SqliteConnection(connString);
            openedConnection = connection;
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='movies';";
            if (Convert.ToInt32(command.ExecuteScalar()) != 1) return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (openedConnection is not null)
            {
                try { SqliteConnection.ClearPool(openedConnection); } catch { }
            }
        }

        userVersion = version;
        return true;
    }

    /// <summary>
    /// Truncating-checkpoints the WAL at <paramref name="target" /> into its main file, or throws
    /// <see cref="DatabaseBackupException" /> leaving the target and its sidecars untouched.
    /// A non-WAL database (checkpoint reports log = -1) is already complete in its main file.
    /// </summary>
    private static void CheckpointWalOrThrow(string target)
    {
        try
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = target,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false
            }.ToString();

            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            using (var busyCommand = connection.CreateCommand())
            {
                busyCommand.CommandText = "PRAGMA busy_timeout = 10000;";
                busyCommand.ExecuteNonQuery();
            }

            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            using var reader = command.ExecuteReader();
            if (!reader.Read())
            {
                throw new DatabaseBackupException("WAL checkpoint before restore returned no result.");
            }

            var busy = reader.GetInt32(0);
            var logPages = reader.GetInt32(1);
            var checkpointedPages = reader.GetInt32(2);
            if (busy != 0 || (logPages >= 0 && checkpointedPages < logPages))
            {
                throw new DatabaseBackupException(
                    "Could not checkpoint the live database WAL before restore; another reader may be holding it. Restore aborted, database untouched.");
            }
        }
        catch (DatabaseBackupException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new DatabaseBackupException("Failed to checkpoint the live database WAL before restore. Restore aborted, database untouched.", ex);
        }

        // Belt and braces: after a truncating checkpoint the WAL must be empty or absent.
        // A non-empty WAL here means a writer outside the write gate appended after the
        // checkpoint; deleting it would lose those pages, so abort instead.
        var walPath = target + "-wal";
        if (File.Exists(walPath) && new FileInfo(walPath).Length > 0)
        {
            throw new DatabaseBackupException(
                "Live database WAL is still non-empty after checkpoint; restore aborted, database untouched.");
        }
    }

    private static void DeleteFileAndSidecarsOrThrow(string basePath)
    {
        DeleteOrThrow(basePath);
        foreach (var suffix in SqliteSidecarSuffixes)
        {
            DeleteOrThrow(basePath + suffix);
        }
    }

    private static void DeleteOrThrow(string path)
    {
        try
        {
            if (IsReparsePoint(path))
            {
                throw new IOException($"Refusing to modify or delete reparse-point path '{path}'.");
            }

            if (Directory.Exists(path))
            {
                throw new IOException($"Unexpected directory at database path '{path}'.");
            }

            if (File.Exists(path))
            {
                ClearReadOnlyBestEffort(path);
                File.Delete(path);
            }
        }
        catch (Exception exception)
        {
            throw new DatabaseBackupException($"Could not remove '{path}' before restore.", exception);
        }
    }

    /// <summary>
    /// Scrubs legacy plaintext/DPAPI credential rows from pre-purge safety backups under <c>backups/</c>
    /// using an atomic temp-copy VACUUM + integrity check so crash-recovery backups never retain secrets (SEC-03).
    /// </summary>
    public static bool ScrubLegacySecretsFromBackups(string connectionString, bool forceVacuumReclaim = false)
    {
        var builder = new SqliteConnectionStringBuilder(connectionString);
        if (string.IsNullOrWhiteSpace(builder.DataSource)
            || builder.Mode == SqliteOpenMode.Memory
            || string.Equals(builder.DataSource, ":memory:", StringComparison.OrdinalIgnoreCase)
            || builder.DataSource.StartsWith("file::memory:", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string backupDirectory;
        try
        {
            backupDirectory = BackupDirectoryFor(connectionString);
        }
        catch (Exception ex)
        {
            SecurityDiagnostics.Record(
                "DatabaseSafetyBackup",
                $"Cannot resolve backup directory for secret scrub: {ex.GetType().Name}: {ex.Message}");
            return false;
        }

        var dataFolder = Path.GetDirectoryName(backupDirectory);
        if (IsReparsePoint(backupDirectory))
        {
            SecurityDiagnostics.Record(
                "DatabaseSafetyBackup",
                "Refusing to scrub backups because backup directory is a reparse point.",
                dataFolder);
            return false;
        }

        if (!Directory.Exists(backupDirectory))
        {
            return true;
        }

        var allSucceeded = SweepStaleScrubTempFiles(backupDirectory, dataFolder);

        string[] backupFiles;
        try
        {
            // A-H2: retained pre-restore copies (library.*.db.retained) are exactly
            // the snapshots of a corrupt/newer-schema live DB and can carry the same
            // legacy secret rows; they must be scrubbed too, not only *.db backups.
            backupFiles = Directory.GetFiles(backupDirectory, "library.*.db")
                .Concat(Directory.GetFiles(backupDirectory, "library.*.db.retained"))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception ex)
        {
            SecurityDiagnostics.Record(
                "DatabaseSafetyBackup",
                $"Failed to enumerate backup directory for secret scrub: {ex.GetType().Name}: {ex.Message}",
                dataFolder);
            return false;
        }

        foreach (var backupPath in backupFiles)
        {
            if (backupPath.Contains(".scrub.tmp", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Review 2026-12-26: a retained copy that is not a SQLite file at
            // all can never be scrubbed; failing forever would re-VACUUM and
            // rewrite every backup on each startup. Quarantine-rename it
            // (preserved, no longer matched by the scrub glob) and continue.
            // Review 2026-12-27 #27: only quarantine when the header was
            // actually read and is wrong. A read failure (locked/unreadable)
            // may be a valid retained copy — renaming it would clear the
            // pending scrub while secret rows survive unscanned — so it is
            // a blocking failure with no rename, retried next scrub.
            if (backupPath.EndsWith(".db.retained", StringComparison.OrdinalIgnoreCase))
            {
                var header = ReadSqliteHeaderState(backupPath);
                if (header == SqliteHeaderState.Unreadable)
                {
                    SecurityDiagnostics.Record(
                        "DatabaseSafetyBackup",
                        $"Cannot read retained copy '{Path.GetFileName(backupPath)}' to verify its header; not quarantining, scrub remains pending.",
                        dataFolder);
                    allSucceeded = false;
                    continue;
                }

                if (header == SqliteHeaderState.Invalid)
                {
                    if (!QuarantineInvalidRetainedCopy(backupPath, dataFolder))
                    {
                        allSucceeded = false;
                    }
                    continue;
                }
            }

            if (!ScrubSingleBackupFile(backupPath, forceVacuumReclaim, dataFolder))
            {
                allSucceeded = false;
            }
        }

        return allSucceeded;
    }

    private enum SqliteHeaderState
    {
        Valid,
        // Header bytes were read successfully and are not SQLite's
        // (including a file too short to hold a header).
        Invalid,
        // The header could not be read at all (locked, ACL, IO error):
        // the file may still be a valid SQLite copy.
        Unreadable,
    }

    private static SqliteHeaderState ReadSqliteHeaderState(string path)
    {
        try
        {
            Span<byte> header = stackalloc byte[16];
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            // Read may return short reads; loop until full or EOF so a
            // valid header is never misread as invalid.
            var read = 0;
            while (read < header.Length)
            {
                var chunk = stream.Read(header[read..]);
                if (chunk == 0)
                {
                    break;
                }
                read += chunk;
            }

            if (read < header.Length)
            {
                return SqliteHeaderState.Invalid;
            }

            return header.SequenceEqual("SQLite format 3\0"u8)
                ? SqliteHeaderState.Valid
                : SqliteHeaderState.Invalid;
        }
        catch
        {
            return SqliteHeaderState.Unreadable;
        }
    }

    // #27: quarantine name carries a GUID so two quarantines in the same
    // second (or a leftover from an earlier one) can never collide, and the
    // retained copy's sidecars move with it — an orphaned -wal beside the
    // original name could pair with a future file or leak secret pages.
    // Sidecars move first; any failure rolls them back and reports failure
    // with the original pairing intact.
    private static bool QuarantineInvalidRetainedCopy(string backupPath, string? dataFolder)
    {
        var quarantine = backupPath + ".invalid-"
            + DateTime.UtcNow.ToString("yyyyMMddHHmmss")
            + "-" + Guid.NewGuid().ToString("N");
        var movedSidecars = new List<(string Quarantined, string Original)>();
        try
        {
            if (IsReparsePoint(backupPath) || HasReparseSidecar(backupPath))
            {
                SecurityDiagnostics.Record(
                    "DatabaseSafetyBackup",
                    $"Refusing to quarantine retained copy '{Path.GetFileName(backupPath)}' because it or a sidecar is a reparse point.",
                    dataFolder);
                return false;
            }

            foreach (var suffix in SqliteSidecarSuffixes)
            {
                var sidecar = backupPath + suffix;
                if (File.Exists(sidecar))
                {
                    File.Move(sidecar, quarantine + suffix);
                    movedSidecars.Add((quarantine + suffix, sidecar));
                }
            }

            File.Move(backupPath, quarantine);
            SecurityDiagnostics.Record(
                "DatabaseSafetyBackup",
                $"Quarantined non-SQLite retained copy '{Path.GetFileName(backupPath)}' (cannot be secret-scrubbed).",
                dataFolder);
            return true;
        }
        catch (Exception ex)
        {
            for (var i = movedSidecars.Count - 1; i >= 0; i--)
            {
                try
                {
                    if (File.Exists(movedSidecars[i].Quarantined)
                        && !File.Exists(movedSidecars[i].Original))
                    {
                        File.Move(movedSidecars[i].Quarantined, movedSidecars[i].Original);
                    }
                }
                catch
                {
                    // Best effort: the quarantined sidecar name is inert and
                    // the failure below keeps the scrub pending.
                }
            }

            SecurityDiagnostics.Record(
                "DatabaseSafetyBackup",
                $"Failed to quarantine non-SQLite retained copy: {ex.GetType().Name}: {ex.Message}",
                dataFolder);
            return false;
        }
    }

    private static bool SweepStaleScrubTempFiles(string backupDirectory, string? dataFolder)
    {
        string[] staleScrubFiles;
        try
        {
            // S7: also sweep *.scrub-aside sidecars left by a crash between
            // rename-aside and aside deletion (inert beside the scrubbed
            // main file, but they may hold pre-scrub secret WAL pages).
            staleScrubFiles = Directory.GetFiles(backupDirectory, "*.scrub.tmp*")
                .Concat(Directory.GetFiles(backupDirectory, "*.scrub-aside"))
                .ToArray();
        }
        catch (Exception ex)
        {
            SecurityDiagnostics.Record(
                "DatabaseSafetyBackup",
                $"Failed to enumerate stale scrub temp files: {ex.GetType().Name}: {ex.Message}",
                dataFolder);
            return false;
        }

        var allDeleted = true;
        // A-M10: age-gate exactly like PruneOldBackups — a fresh *.scrub.tmp may
        // belong to a scrub running right now in another call; deleting it
        // mid-rewrite destroys that scrub's only complete copy.
        var staleThresholdUtc = DateTime.UtcNow - StaleScrubTempMaxAge;
        foreach (var stalePath in staleScrubFiles)
        {
            if (!IsStaleScrubTempFile(stalePath, staleThresholdUtc))
            {
                continue;
            }

            if (!TryDeleteFileAndSidecarsStrict(stalePath, dataFolder, "stale scrub temp"))
            {
                allDeleted = false;
            }
        }

        return allDeleted;
    }

    private static bool ScrubSingleBackupFile(string backupPath, bool forceVacuumReclaim, string? dataFolder)
    {
        if (IsReparsePoint(backupPath) || HasReparseSidecar(backupPath))
        {
            SecurityDiagnostics.Record(
                "DatabaseSafetyBackup",
                $"Refusing to scrub backup '{Path.GetFileName(backupPath)}' because backup or sidecar is a reparse point.",
                dataFolder);
            return false;
        }

        var tempScrubPath = $"{backupPath}.{Guid.NewGuid():N}.scrub.tmp";
        try
        {
            var hasSidecars = HasAnySidecar(backupPath);
            int originalVersion;
            var hasSettingsTable = false;
            var secretCount = 0;
            var needsRewrite = false;
            var roConnString = new SqliteConnectionStringBuilder
            {
                DataSource = backupPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString();

            SqliteConnection? openedRo = null;
            try
            {
                using var ro = new SqliteConnection(roConnString);
                openedRo = ro;
                ro.Open();
                using (var verCmd = ro.CreateCommand())
                {
                    verCmd.CommandText = "PRAGMA user_version;";
                    originalVersion = Convert.ToInt32(verCmd.ExecuteScalar());
                }

                using (var tblCmd = ro.CreateCommand())
                {
                    tblCmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='settings';";
                    hasSettingsTable = Convert.ToInt32(tblCmd.ExecuteScalar()) > 0;
                }

                if (hasSettingsTable)
                {
                    using var countCmd = ro.CreateCommand();
                    countCmd.CommandText = $"SELECT COUNT(*) FROM settings WHERE key IN ({LegacySecretKeysSqlList});";
                    secretCount = Convert.ToInt32(countCmd.ExecuteScalar());
                }

                needsRewrite = hasSidecars || (hasSettingsTable && secretCount > 0) || forceVacuumReclaim;
                if (needsRewrite)
                {
                    TryDelete(tempScrubPath);
                    if (IsReparsePoint(tempScrubPath) || HasReparseSidecar(tempScrubPath))
                    {
                        throw new IOException($"Refusing to stage scrub temp at reparse point '{Path.GetFileName(tempScrubPath)}'.");
                    }

                    var tempDestConnString = new SqliteConnectionStringBuilder
                    {
                        DataSource = tempScrubPath,
                        Mode = SqliteOpenMode.ReadWriteCreate,
                        Pooling = false
                    }.ToString();

                    SqliteConnection? openedTempDest = null;
                    try
                    {
                        using var tempDest = new SqliteConnection(tempDestConnString);
                        openedTempDest = tempDest;
                        tempDest.Open();
                        using (var pragmaCmd = tempDest.CreateCommand())
                        {
                            pragmaCmd.CommandText = "PRAGMA secure_delete = ON;";
                            pragmaCmd.ExecuteNonQuery();
                        }
                        ro.BackupDatabase(tempDest);
                    }
                    finally
                    {
                        if (openedTempDest is not null)
                        {
                            try { SqliteConnection.ClearPool(openedTempDest); } catch { }
                        }
                    }
                }
            }
            finally
            {
                if (openedRo is not null)
                {
                    try { SqliteConnection.ClearPool(openedRo); } catch { }
                }
            }

            if (!needsRewrite)
            {
                return true;
            }

            ClearReadOnlyBestEffort(tempScrubPath);

            var rwConnString = new SqliteConnectionStringBuilder
            {
                DataSource = tempScrubPath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false
            }.ToString();

            SqliteConnection? openedRw = null;
            try
            {
                using var rw = new SqliteConnection(rwConnString);
                openedRw = rw;
                rw.Open();
                using var scrubCmd = rw.CreateCommand();
                scrubCmd.CommandText = hasSettingsTable
                    ? $"""
                        PRAGMA secure_delete = ON;
                        PRAGMA journal_mode = DELETE;
                        DELETE FROM settings
                        WHERE key IN ({LegacySecretKeysSqlList});
                        VACUUM;
                        """
                    : """
                        PRAGMA secure_delete = ON;
                        PRAGMA journal_mode = DELETE;
                        VACUUM;
                        """;
                scrubCmd.ExecuteNonQuery();
            }
            finally
            {
                if (openedRw is not null)
                {
                    try { SqliteConnection.ClearPool(openedRw); } catch { }
                }
            }

            if (!VerifyBackup(tempScrubPath, out var verifiedVersion) || verifiedVersion != originalVersion)
            {
                TryDelete(tempScrubPath);
                SecurityDiagnostics.Record(
                    "DatabaseSafetyBackup",
                    $"Scrubbed backup verification failed for '{Path.GetFileName(backupPath)}'.",
                    dataFolder);
                return false;
            }

            if (IsReparsePoint(backupPath) || HasReparseSidecar(backupPath))
            {
                TryDelete(tempScrubPath);
                SecurityDiagnostics.Record(
                    "DatabaseSafetyBackup",
                    $"Refusing to replace backup '{Path.GetFileName(backupPath)}' because backup or sidecar is a reparse point.",
                    dataFolder);
                return false;
            }

            // A-M10: move the verified scrubbed copy over the backup BEFORE
            // deleting the backup's sidecars. Deleting sidecars first leaves a
            // crash window where the main file is missing its WAL pages and the
            // only complete copy sits in *.scrub.tmp awaiting the sweep.
            // Audit 2026-12-27 S7: moving first alone left the opposite
            // window — scrubbed main beside the pre-scrub -wal/-shm, whose
            // replay on the next read-write open resurrects secret rows.
            // Rename the sidecars aside first (SQLite ignores the
            // *.scrub-aside suffix, so every crash point leaves an inert
            // pairing), then move, then delete the asides.
            ClearReadOnlyBestEffort(backupPath);
            if (!RenameSidecarsAside(backupPath, dataFolder, out var renamedSidecars))
            {
                TryDelete(tempScrubPath);
                return false;
            }

            try
            {
                File.Move(tempScrubPath, backupPath, overwrite: true);
            }
            catch
            {
                // The original main file is still in place; put its
                // sidecars back so the backup stays complete.
                RollbackSidecarRenames(renamedSidecars, dataFolder);
                throw;
            }

            TryDeleteSidecarsOnly(tempScrubPath);
            if (!DeleteScrubAsides(renamedSidecars, dataFolder))
            {
                // The scrubbed main file is already in place and the asides
                // are inert; still report failure so the next scrub/sweep
                // retries removing the pre-scrub sidecar copies.
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            TryDelete(tempScrubPath);
            SecurityDiagnostics.Record(
                "DatabaseSafetyBackup",
                $"Failed to scrub legacy secrets from backup '{Path.GetFileName(backupPath)}': {ex.GetType().Name}: {ex.Message}",
                dataFolder);
            return false;
        }
    }

    private static void PruneOldBackups(string backupDirectory, string keep)
    {
        var dataFolder = Path.GetDirectoryName(backupDirectory);
        if (IsReparsePoint(backupDirectory))
        {
            SecurityDiagnostics.Record(
                "DatabaseSafetyBackup",
                "Refusing to prune backups because backup directory is a reparse point.",
                dataFolder);
            return;
        }

        // Best-effort sweep of any leftover crash temp files during retention pruning.
        // Only delete *.scrub.tmp* files older than StaleScrubTempMaxAge so we never race
        // with an active ScrubSingleBackupFile writing a fresh temp file.
        try
        {
            var staleThresholdUtc = DateTime.UtcNow - StaleScrubTempMaxAge;
            foreach (var staleScrub in Directory.GetFiles(backupDirectory, "*.scrub.tmp*")
                         .Concat(Directory.GetFiles(backupDirectory, "*.scrub-aside")))
            {
                if (IsStaleScrubTempFile(staleScrub, staleThresholdUtc))
                {
                    TryDelete(staleScrub);
                }
            }
        }
        catch
        {
            // Best-effort sweep only.
        }

        List<string> backups;
        try
        {
            backups = Directory.GetFiles(backupDirectory, "library.*.db")
                .Where(path => !path.Contains(".scrub.tmp", StringComparison.OrdinalIgnoreCase))
                .Where(path => !string.Equals(Path.GetFullPath(path), Path.GetFullPath(keep), StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(path => path, StringComparer.Ordinal) // timestamped names sort chronologically
                .ToList();
        }
        catch (Exception ex)
        {
            // Retention is best effort. A pruning failure must never invalidate the new, verified backup.
            SecurityDiagnostics.Record(
                "DatabaseSafetyBackup",
                $"Failed to enumerate backups for retention pruning: {ex.GetType().Name}: {ex.Message}",
                dataFolder);
            return;
        }

        // Keep up to RetentionCount automatic backups; manual backups are always preserved.
        var keepIsManual = IsManualBackupFileName(Path.GetFileName(keep));
        var automaticBackups = backups
            .Where(path => !IsManualBackupFileName(Path.GetFileName(path)))
            .ToList();
        var keepOtherAutomatic = keepIsManual ? RetentionCount : Math.Max(0, RetentionCount - 1);
        foreach (var stale in automaticBackups.Skip(keepOtherAutomatic))
        {
            try
            {
                if (IsReparsePoint(stale))
                {
                    SecurityDiagnostics.Record(
                        "DatabaseSafetyBackup",
                        $"Refusing to prune reparse-point backup '{Path.GetFileName(stale)}'.",
                        dataFolder);
                    continue;
                }

                if (File.Exists(stale))
                {
                    ClearReadOnlyBestEffort(stale);
                    File.Delete(stale);
                }
                TryDeleteSidecarsOnly(stale);
            }
            catch (Exception ex)
            {
                SecurityDiagnostics.Record(
                    "DatabaseSafetyBackup",
                    $"Failed to prune stale backup '{Path.GetFileName(stale)}': {ex.GetType().Name}: {ex.Message}",
                    dataFolder);
            }
        }
    }

    private static bool IsStaleScrubTempFile(string path, DateTime staleThresholdUtc)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || IsReparsePoint(path) || !File.Exists(path))
            {
                return false;
            }

            return File.GetLastWriteTimeUtc(path) <= staleThresholdUtc;
        }
        catch
        {
            return false;
        }
    }

    private static string Sanitize(string label)
    {
        var cleaned = new string((label ?? string.Empty)
            .Select(character => char.IsLetterOrDigit(character) || character is '-' ? character : '-')
            .ToArray());
        return string.IsNullOrEmpty(cleaned) ? "backup" : cleaned;
    }

    private static bool TryDeleteFileAndSidecarsStrict(string path, string? dataFolder, string description)
    {
        if (IsReparsePoint(path))
        {
            SecurityDiagnostics.Record(
                "DatabaseSafetyBackup",
                $"Refusing to delete reparse-point {description} '{Path.GetFileName(path)}'.",
                dataFolder);
            return false;
        }

        var ok = true;
        try
        {
            if (File.Exists(path))
            {
                ClearReadOnlyBestEffort(path);
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            SecurityDiagnostics.Record(
                "DatabaseSafetyBackup",
                $"Failed to delete {description} '{Path.GetFileName(path)}': {ex.GetType().Name}: {ex.Message}",
                dataFolder);
            ok = false;
        }

        if (!DeleteSidecarsStrict(path, dataFolder))
        {
            ok = false;
        }

        return ok;
    }

    // S7: rename each existing sidecar to {sidecar}.{guid}.scrub-aside.
    // On any failure, already-renamed sidecars are rolled back so the
    // original backup+sidecar pairing is restored untouched.
    private static bool RenameSidecarsAside(
        string backupPath,
        string? dataFolder,
        out List<(string Aside, string Original)> renamed)
    {
        renamed = new List<(string Aside, string Original)>();
        foreach (var suffix in SqliteSidecarSuffixes)
        {
            var sidecar = backupPath + suffix;
            if (!File.Exists(sidecar) && !Directory.Exists(sidecar) && !IsReparsePoint(sidecar))
            {
                continue;
            }

            var aside = $"{sidecar}.{Guid.NewGuid():N}.scrub-aside";
            if (IsReparsePoint(sidecar) || IsReparsePoint(aside))
            {
                SecurityDiagnostics.Record(
                    "DatabaseSafetyBackup",
                    $"Refusing to scrub backup '{Path.GetFileName(backupPath)}' because sidecar '{Path.GetFileName(sidecar)}' is a reparse point.",
                    dataFolder);
                RollbackSidecarRenames(renamed, dataFolder);
                renamed.Clear();
                return false;
            }

            try
            {
                ClearReadOnlyBestEffort(sidecar);
                File.Move(sidecar, aside);
                renamed.Add((aside, sidecar));
                // Review 2026-12-27 M3: File.Move preserves the sidecar's
                // last-write time, and a backup WAL is typically hours/days
                // old — without this the aside is instantly "stale" to the
                // age-gated sweep, which could delete the rollback copy
                // mid-scrub or right after a crash. Stamp it fresh; on
                // failure the catch rolls the rename back.
                File.SetLastWriteTimeUtc(aside, DateTime.UtcNow);
            }
            catch (Exception ex)
            {
                SecurityDiagnostics.Record(
                    "DatabaseSafetyBackup",
                    $"Failed to rename sidecar '{Path.GetFileName(sidecar)}' aside before scrub replace: {ex.GetType().Name}: {ex.Message}",
                    dataFolder);
                RollbackSidecarRenames(renamed, dataFolder);
                renamed.Clear();
                return false;
            }
        }

        return true;
    }

    private static void RollbackSidecarRenames(
        List<(string Aside, string Original)> renamed,
        string? dataFolder)
    {
        for (var i = renamed.Count - 1; i >= 0; i--)
        {
            var (aside, original) = renamed[i];
            try
            {
                if (File.Exists(aside) && !File.Exists(original) && !IsReparsePoint(aside))
                {
                    File.Move(aside, original);
                }
            }
            catch (Exception ex)
            {
                // The aside is inert (SQLite ignores the suffix) and the
                // sweep removes it; the backup may be missing WAL pages,
                // which the next scrub detects via verification failure.
                SecurityDiagnostics.Record(
                    "DatabaseSafetyBackup",
                    $"Failed to restore sidecar '{Path.GetFileName(original)}' after scrub replace failure: {ex.GetType().Name}: {ex.Message}",
                    dataFolder);
            }
        }
    }

    private static bool DeleteScrubAsides(
        List<(string Aside, string Original)> renamed,
        string? dataFolder)
    {
        var ok = true;
        foreach (var (aside, _) in renamed)
        {
            if (IsReparsePoint(aside))
            {
                SecurityDiagnostics.Record(
                    "DatabaseSafetyBackup",
                    $"Refusing to delete reparse-point scrub aside '{Path.GetFileName(aside)}'.",
                    dataFolder);
                ok = false;
                continue;
            }

            try
            {
                if (File.Exists(aside))
                {
                    ClearReadOnlyBestEffort(aside);
                    File.Delete(aside);
                }
            }
            catch (Exception ex)
            {
                SecurityDiagnostics.Record(
                    "DatabaseSafetyBackup",
                    $"Failed to delete scrub aside '{Path.GetFileName(aside)}': {ex.GetType().Name}: {ex.Message}",
                    dataFolder);
                ok = false;
            }
        }

        return ok;
    }

    private static bool DeleteSidecarsStrict(string basePath, string? dataFolder)
    {
        var ok = true;
        foreach (var suffix in SqliteSidecarSuffixes)
        {
            var sidecar = basePath + suffix;
            if (IsReparsePoint(sidecar))
            {
                SecurityDiagnostics.Record(
                    "DatabaseSafetyBackup",
                    $"Refusing to delete reparse-point sidecar '{Path.GetFileName(sidecar)}'.",
                    dataFolder);
                ok = false;
                continue;
            }

            try
            {
                if (File.Exists(sidecar))
                {
                    ClearReadOnlyBestEffort(sidecar);
                    File.Delete(sidecar);
                }
            }
            catch (Exception ex)
            {
                SecurityDiagnostics.Record(
                    "DatabaseSafetyBackup",
                    $"Failed to delete sidecar '{Path.GetFileName(sidecar)}': {ex.GetType().Name}: {ex.Message}",
                    dataFolder);
                ok = false;
            }
        }

        return ok;
    }

    private static void TryDelete(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            if (!IsReparsePoint(path) && File.Exists(path))
            {
                ClearReadOnlyBestEffort(path);
                File.Delete(path);
            }
        }
        catch
        {
            // Best effort cleanup.
        }

        TryDeleteSidecarsOnly(path);
    }

    private static void TryDeleteSidecarsOnly(string basePath)
    {
        if (string.IsNullOrEmpty(basePath))
        {
            return;
        }

        foreach (var suffix in SqliteSidecarSuffixes)
        {
            var sidecar = basePath + suffix;
            try
            {
                if (!IsReparsePoint(sidecar) && File.Exists(sidecar))
                {
                    ClearReadOnlyBestEffort(sidecar);
                    File.Delete(sidecar);
                }
            }
            catch
            {
                // Best effort cleanup.
            }
        }
    }

    private static void ClearReadOnlyBestEffort(string path)
    {
        if (string.IsNullOrEmpty(path) || IsReparsePoint(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                var attrs = File.GetAttributes(path);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
                }
            }
        }
        catch
        {
            // Best effort attribute clearing.
        }
    }

    private static bool HasReparseSidecar(string basePath)
    {
        if (string.IsNullOrWhiteSpace(basePath))
        {
            return false;
        }

        foreach (var suffix in SqliteSidecarSuffixes)
        {
            if (IsReparsePoint(basePath + suffix))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasAnySidecar(string basePath)
    {
        if (string.IsNullOrWhiteSpace(basePath))
        {
            return false;
        }

        foreach (var suffix in SqliteSidecarSuffixes)
        {
            var sidecar = basePath + suffix;
            if (IsReparsePoint(sidecar) || File.Exists(sidecar) || Directory.Exists(sidecar))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsReparsePoint(string path) => PathSafetyGuards.IsReparsePoint(path);
}
