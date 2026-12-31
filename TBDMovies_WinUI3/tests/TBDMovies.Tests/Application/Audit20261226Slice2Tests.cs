using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.External;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Core.Operations;
using TBDMovies.Domain.Core.Safety;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Shows;
using TBDMovies.Domain.Media;
using TBDMovies.FileSystem.Inspection;
using TBDMovies.FileSystem.Operations;
using TBDMovies.FileSystem.Safety;
using TBDMovies.FileSystem.Subtitles;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Xunit;

namespace TBDMovies.Tests.Application;

/// <summary>Slice 2 of the 2026-12-26 daily audit: FileSystem + file-ops fixes.</summary>
public sealed class Audit20261226Slice2Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"tbd_slice2_{Guid.NewGuid():N}");

    public Audit20261226Slice2Tests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private string Dir(string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static string Write(string dir, string name, string content = "x")
    {
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    // ---------- H2: one dead approved root must not break local operations ----------

    [Fact]
    public void PathPolicy_UnavailableUnrelatedRoot_DoesNotBreakLocalValidation()
    {
        var local = Dir("local");
        var source = Write(local, "movie.mkv");
        Write(local, "taken.mkv");
        var deadRoot = Path.Combine(_root, "dead-nas-folder-that-does-not-exist");

        // Before the fix the ctor threw "Approved root is unavailable" for the
        // dead root; now validation proceeds and reports the real problem.
        var policy = new PathPolicy(new[] { local, deadRoot });
        // Case-insensitive collision is reported before any identity probe,
        // so this also runs on Linux where WindowsNative.Identity cannot.
        Assert.Throws<CaseInsensitiveCollisionException>(() =>
            policy.ValidatePlan(source, Path.Combine(local, "TAKEN.mkv"), OperationType.Move));
    }

    [Fact]
    public void PathPolicy_CandidateUnderOnlyUnavailableRoot_StillRefused()
    {
        var local = Dir("local2");
        var source = Write(local, "movie.mkv");
        var deadRoot = Path.Combine(_root, "gone");
        var policy = new PathPolicy(new[] { deadRoot });
        var ex = Assert.Throws<UnsafePathException>(() =>
            policy.ValidatePlan(source, Path.Combine(local, "new.mkv"), OperationType.Move));
        Assert.Contains("outside approved roots", ex.Message);
    }

    [Theory]
    [InlineData("LIBRAR~1.DB")]
    [InlineData("OPERAT~1.DB-WAL")]
    [InlineData("library.db-journal")]
    [InlineData("operations.db-journal")]
    public void PathPolicy_ProtectedDatabaseAliases_AreRefused(string destinationName)
    {
        var local = Dir("dbguard");
        var source = Write(local, "movie.mkv");
        var policy = new PathPolicy(new[] { local });
        Assert.Throws<UnsafePathException>(() =>
            policy.ValidatePlan(source, Path.Combine(local, destinationName), OperationType.Move));
    }

    // ---------- H1 + undo sidecar ledger + failed-undo retry ----------

    private sealed class FakeStore : IFileOperationStore
    {
        public List<FileOperationRecord> Records { get; } = new();

        public FileOperationRecord? GetById(string id) => Records.FirstOrDefault(r => r.Id == id);
        public IReadOnlyList<FileOperationRecord> ListHistory(int limit = 50, int offset = 0) =>
            Records.Skip(offset).Take(limit).ToArray();
        public IReadOnlyList<FileOperationRecord> ListNonterminal() =>
            Records.Where(r => r.State is not (OperationState.Committed or OperationState.Failed)).ToArray();

        public FileOperationRecord Create(FileOperationPlan plan, DateTimeOffset now)
        {
            var record = new FileOperationRecord(
                plan.OperationId, plan.OperationType, plan.Source, plan.Destination,
                OperationState.Planned, plan.MediaFileId, plan.ReversesOperationId,
                null, null, null, null, null, null, null, null, null, null, null, null, now, now);
            Records.Add(record);
            return record;
        }

        public FileOperationRecord Transition(string id, OperationState state, OperationUpdate? update = null)
        {
            var index = Records.FindIndex(r => r.Id == id);
            var current = Records[index];
            var next = current with
            {
                State = state,
                SourceSize = update?.SourceSize ?? current.SourceSize,
                SourceMTimeNs = update?.SourceMTimeNs ?? current.SourceMTimeNs,
                SourceDev = update?.SourceDev ?? current.SourceDev,
                SourceIno = update?.SourceIno ?? current.SourceIno,
                DestinationSize = update?.DestinationSize ?? current.DestinationSize,
                DestinationMTimeNs = update?.DestinationMTimeNs ?? current.DestinationMTimeNs,
                DestinationDev = update?.DestinationDev ?? current.DestinationDev,
                DestinationIno = update?.DestinationIno ?? current.DestinationIno,
            };
            Records[index] = next;
            return next;
        }

        public FileOperationRecord CommitVerified(string id) => Transition(id, OperationState.Committed);

        public void Seed(FileOperationRecord record) => Records.Add(record);
    }

    private sealed class FakeMediaFiles : IMediaFileRepository
    {
        public required MediaFile File;
        public MediaFile? GetById(int id) => id == File.Id ? File : null;
        public MediaFile? GetByPath(string path) =>
            StringComparer.OrdinalIgnoreCase.Equals(path, File.CurrentPath) ? File : null;
        public IReadOnlyList<MediaFile> GetByMovieId(int movieId) => new[] { File };
        public IReadOnlyList<MediaFile> ListAll() => new[] { File };
        public IReadOnlyList<MediaFile> ListMissing() => Array.Empty<MediaFile>();
        public IReadOnlySet<int> ListMovieIdsWithPresentFile() => new HashSet<int>();
        public IReadOnlyDictionary<int, int> CountFilesByMovie() => new Dictionary<int, int>();
        public MediaFile Add(VerifiedMediaFileFacts facts, int? movieId = null) => throw new NotImplementedException();
        public MediaFile LinkToMovie(int id, int movieId) => throw new NotImplementedException();
        public MediaFile RefreshVerifiedFacts(int id, VerifiedMediaFileFacts facts) => throw new NotImplementedException();
        public MediaFile MarkMissing(int id, DateTimeOffset observedAt) => throw new NotImplementedException();
        public MediaFile Relink(int id, string expectedPath, VerifiedMediaFileFacts facts) => throw new NotImplementedException();
        public void Delete(int id) => throw new NotImplementedException();
    }

    /// <summary>Real filesystem moves; records the roots it was handed.</summary>
    private sealed class FakeCoordinator(FakeStore store, FakeMediaFiles media) : IFileOperationCoordinator
    {
        public List<IReadOnlyList<string>> SeenRoots { get; } = new();

        private static SourceIdentity Identity(string path)
        {
            var info = new FileInfo(path);
            return new SourceIdentity(info.Length, info.LastWriteTimeUtc.Ticks * 100L, 1UL,
                (ulong)Math.Abs(StringComparer.OrdinalIgnoreCase.GetHashCode(info.FullName)));
        }

        public (FileOperationPlan Plan, SourceIdentity SourceIdentity) Preview(
            OperationType t, string s, string d, IReadOnlyList<string> roots, int? m = null, string? rev = null)
        {
            SeenRoots.Add(roots);
            return (new FileOperationPlan($"preview-{Guid.NewGuid():D}", t, s, d, m, rev), Identity(s));
        }

        public (FileOperationPlan Plan, SourceIdentity SourceIdentity) Plan(
            OperationType t, string s, string d, IReadOnlyList<string> roots, int? m = null, string? rev = null,
            SourceIdentity? expectedSourceIdentity = null)
        {
            SeenRoots.Add(roots);
            var identity = Identity(s);
            if (expectedSourceIdentity is not null && expectedSourceIdentity != identity)
                throw new InvalidOperationException("Source identity changed after preview.");
            var plan = new FileOperationPlan(Guid.NewGuid().ToString("D"), t, s, d, m, rev);
            store.Create(plan, DateTimeOffset.UtcNow);
            store.Transition(plan.OperationId, OperationState.Validated, new OperationUpdate(
                SourceSize: identity.Size, SourceMTimeNs: identity.MTimeNs,
                SourceDev: identity.Dev, SourceIno: identity.Ino));
            return (plan, identity);
        }

        public FileOperationRecord Execute(string operationId, IReadOnlyList<string> approvedRoots)
        {
            SeenRoots.Add(approvedRoots);
            var record = store.GetById(operationId)!;
            store.Transition(record.Id, OperationState.Executing);
            File.Move(record.Source, record.Destination, overwrite: false);
            var identity = Identity(record.Destination);
            store.Transition(record.Id, OperationState.FsVerified, new OperationUpdate(
                DestinationSize: identity.Size, DestinationMTimeNs: identity.MTimeNs,
                DestinationDev: identity.Dev, DestinationIno: identity.Ino));
            var committed = store.CommitVerified(record.Id);
            var now = DateTimeOffset.UtcNow;
            media.File = new MediaFile(media.File.Id, media.File.MovieId, record.Destination,
                identity.Size, ".mkv", null, null, null, MediaFileStatus.Present, now, now);
            return committed;
        }

        public RecoveryInspection InspectRecovery(string operationId, IReadOnlyList<string> approvedRoots) =>
            throw new NotSupportedException();
        public FileOperationRecord Recover(string operationId, IReadOnlyList<string> approvedRoots) =>
            throw new NotSupportedException();
        public IReadOnlyList<StaleTempFileInfo> DetectStaleTempFiles(IEnumerable<string> directoryRoots) =>
            Array.Empty<StaleTempFileInfo>();
    }

    private (FakeStore Store, FakeMediaFiles Media, FakeCoordinator Coordinator, string SourceDir, string DestDir, string LedgerDir)
        OrganizeFixture()
    {
        var sourceDir = Dir("configured");
        var destDir = Dir("unconfigured-picked-folder");
        var ledgerDir = Dir("ledger");
        var now = DateTimeOffset.UtcNow;
        var media = new FakeMediaFiles
        {
            File = new MediaFile(7, null, Path.Combine(sourceDir, "movie.mkv"), 10, ".mkv",
                null, null, null, MediaFileStatus.Present, now, now)
        };
        var store = new FakeStore();
        return (store, media, new FakeCoordinator(store, media), sourceDir, destDir, ledgerDir);
    }

    [Fact]
    public void Undo_MoveToUnconfiguredFolder_Succeeds_AndUndoOfUndoRestoresSidecars()
    {
        var (store, media, coordinator, sourceDir, destDir, ledgerDir) = OrganizeFixture();
        var sourceVideo = Write(sourceDir, "movie.mkv", "VIDEO-CONTENT");
        var sourceSub = Write(sourceDir, "movie.ar.srt", "AR");

        // Organize self-approves the picked folder (production wiring).
        var organization = new OrganizationService(media, coordinator, sidecarLedgerDirectory: ledgerDir);
        var preview = organization.PrepareOrganization(7, destDir, "Movie (2024).mkv");
        var organized = organization.ConfirmOrganization(preview.PreviewId);
        Assert.Equal(OperationState.Committed, organized.Record.State);
        Assert.True(File.Exists(Path.Combine(destDir, "Movie (2024).mkv")));
        Assert.True(File.Exists(Path.Combine(destDir, "Movie (2024).ar.srt")));

        // Undo roots provider knows ONLY the configured source folder (H1).
        var history = new OperationHistoryService(store, coordinator, media,
            approvedRootsProvider: () => new[] { sourceDir },
            sidecarLedgerDirectory: ledgerDir);
        var undoPreview = history.PrepareUndo(organized.Record.Id);
        Assert.Single(undoPreview.SidecarSubtitles!);
        var undo = history.ConfirmUndo(undoPreview.PreviewId);
        Assert.Equal(OperationState.Committed, undo.Record.State);
        Assert.True(File.Exists(sourceVideo));
        Assert.True(File.Exists(sourceSub));
        // The coordinator was handed the unconfigured destination dir as a root.
        Assert.Contains(coordinator.SeenRoots,
            roots => roots.Contains(destDir, StringComparer.OrdinalIgnoreCase));

        // Undo-of-undo: sidecars were ledgered under the undo record (M2).
        Assert.Single(SidecarOperationLedger.GetMoves(ledgerDir, undo.Record.Id));
        var redoPreview = history.PrepareUndo(undo.Record.Id);
        Assert.Single(redoPreview.SidecarSubtitles!);
        var redo = history.ConfirmUndo(redoPreview.PreviewId);
        Assert.Equal(OperationState.Committed, redo.Record.State);
        Assert.True(File.Exists(Path.Combine(destDir, "Movie (2024).mkv")));
        Assert.True(File.Exists(Path.Combine(destDir, "Movie (2024).ar.srt")));
    }

    [Fact]
    public void Undo_AfterFailedReverseAttempt_CanBeRetried()
    {
        var (store, media, coordinator, sourceDir, destDir, ledgerDir) = OrganizeFixture();
        Write(sourceDir, "movie.mkv", "VIDEO-CONTENT");
        var organization = new OrganizationService(media, coordinator, sidecarLedgerDirectory: ledgerDir);
        var organized = organization.ConfirmOrganization(
            organization.PrepareOrganization(7, destDir, "Movie (2024).mkv").PreviewId);

        // A previous undo attempt journaled and FAILED (source intact).
        var now = DateTimeOffset.UtcNow;
        store.Seed(new FileOperationRecord(
            "failed-undo", OperationType.Move,
            organized.Record.Destination, organized.Record.Source,
            OperationState.Failed, 7, organized.Record.Id,
            null, null, null, null, null, null, null, null, null, null, "Boom", "boom", now, now));

        var history = new OperationHistoryService(store, coordinator, media,
            approvedRootsProvider: () => new[] { sourceDir },
            sidecarLedgerDirectory: ledgerDir);
        var undo = history.ConfirmUndo(history.PrepareUndo(organized.Record.Id).PreviewId);
        Assert.Equal(OperationState.Committed, undo.Record.State);
        Assert.True(File.Exists(Path.Combine(sourceDir, "movie.mkv")));
        // Details now point at the live reversal, not the failed attempt.
        Assert.Equal(undo.Record.Id, history.GetOperationDetails(organized.Record.Id).ReversedBy);
    }

    // Audit 2026-12-30 H3: the fake-coordinator tests above never exercise
    // the real coordinator/PathPolicy approvedRoots refusal that was the
    // original H1 bug (FakeCoordinator.Execute ignores approvedRoots).
    // This runs organize -> undo -> undo-of-undo through the real
    // FileOperationCoordinator + FileOperationStore + catalog, with the
    // undo roots provider knowing ONLY the configured source folder, plus
    // a negative control proving the real PathPolicy refuses the same
    // reverse move when the unconfigured folder is not handed over.
    [Fact]
    public void Undo_MoveToUnconfiguredFolder_RealCoordinatorAndStore()
    {
        var sourceDir = Dir("real-configured");
        var destDir = Dir("real-unconfigured-picked-folder");
        var ledgerDir = Dir("real-ledger");
        var sourceVideo = Write(sourceDir, "movie.mkv", new string('v', 4096));
        var sourceSub = Write(sourceDir, "movie.ar.srt", "AR");

        var connectionString = $"Data Source={Path.Combine(_root, "real-undo.db")}";
        new DatabaseMigrator(connectionString).Migrate();
        var factory = new CatalogUnitOfWorkFactory(connectionString);
        var now = DateTimeOffset.UtcNow;
        int mediaFileId;
        using (var uow = factory.Begin())
        {
            var movie = uow.Movies.Create(new MovieCatalogData(null, null, "Movie", null, 2024, null,
                ImmutableArray<string>.Empty, null, null, null, MetadataStatus.Pending), now);
            var file = uow.MediaFiles.Add(new VerifiedMediaFileFacts(
                sourceVideo, new FileInfo(sourceVideo).Length, ".mkv", null, null, null, now), movie.Id);
            mediaFileId = file.Id;
            uow.Commit();
        }

        var store = new FileOperationStore(connectionString);
        var coordinator = new FileOperationCoordinator(store);
        var mediaFiles = new PerCallMediaFileRepository(factory);

        var organization = new OrganizationService(mediaFiles, coordinator, sidecarLedgerDirectory: ledgerDir);
        var organized = organization.ConfirmOrganization(
            organization.PrepareOrganization(mediaFileId, destDir, "Movie (2024).mkv").PreviewId);
        Assert.Equal(OperationState.Committed, organized.Record.State);
        var destVideo = Path.Combine(destDir, "Movie (2024).mkv");
        Assert.True(File.Exists(destVideo));
        Assert.True(File.Exists(Path.Combine(destDir, "Movie (2024).ar.srt")));
        Assert.Equal(destVideo, mediaFiles.GetById(mediaFileId)!.CurrentPath);

        // Negative control: with only the configured folder approved, the
        // real PathPolicy refuses to plan the reverse move out of the
        // unconfigured folder — the refusal the fake coordinator hid.
        Assert.Throws<UnsafePathException>(() => coordinator.Preview(
            OperationType.Move, destVideo, sourceVideo, new[] { sourceDir }, mediaFileId));

        // Undo roots provider knows ONLY the configured source folder; the
        // service must add the record's own directories or the real
        // coordinator refuses (H1).
        var history = new OperationHistoryService(store, coordinator, mediaFiles,
            approvedRootsProvider: () => new[] { sourceDir },
            sidecarLedgerDirectory: ledgerDir);
        var undoPreview = history.PrepareUndo(organized.Record.Id);
        Assert.Single(undoPreview.SidecarSubtitles!);
        var undo = history.ConfirmUndo(undoPreview.PreviewId);
        Assert.Equal(OperationState.Committed, undo.Record.State);
        Assert.Equal(organized.Record.Id, undo.Record.ReversesOperationId);
        Assert.True(File.Exists(sourceVideo));
        Assert.True(File.Exists(sourceSub));
        Assert.False(File.Exists(destVideo));
        Assert.Equal(sourceVideo, mediaFiles.GetById(mediaFileId)!.CurrentPath);

        // Undo-of-undo through the real store/coordinator restores both
        // the video and its sidecar into the unconfigured folder.
        var redoPreview = history.PrepareUndo(undo.Record.Id);
        Assert.Single(redoPreview.SidecarSubtitles!);
        var redo = history.ConfirmUndo(redoPreview.PreviewId);
        Assert.Equal(OperationState.Committed, redo.Record.State);
        Assert.True(File.Exists(destVideo));
        Assert.True(File.Exists(Path.Combine(destDir, "Movie (2024).ar.srt")));
        Assert.Equal(destVideo, mediaFiles.GetById(mediaFileId)!.CurrentPath);

        coordinator.Dispose();
        store.Dispose();
        SqliteConnection.ClearAllPools();
    }

    // ---------- Classifier narrow fail-closed ----------

    [Theory]
    [InlineData(@"/\nas\share\movie.mkv")]
    [InlineData(@"\/nas/share/movie.mkv")]
    [InlineData(@"\\.\GLOBALROOT\Device\Mup\nas\share\movie.mkv")]
    [InlineData(@"\\?\GLOBALROOT\Device\LanmanRedirector\nas\share\movie.mkv")]
    [InlineData(@"\\?\Volume{12345678-1234-1234-1234-123456789abc}\movie.mkv")]
    public void Classifier_ExtraUncForms_AreNetwork(string path) =>
        Assert.True(NetworkPathClassifier.IsNetworkPath(path));

    [Fact]
    public void Classifier_UnknownDriveType_AndProviderThrow_FailClosedToNetwork()
    {
        Assert.True(NetworkPathClassifier.IsNetworkPath(@"Z:\movie.mkv", _ => DriveType.Unknown));
        Assert.True(NetworkPathClassifier.IsNetworkPath(@"Z:\movie.mkv",
            _ => throw new IOException("drive probe failed")));
        Assert.False(NetworkPathClassifier.IsNetworkPath(@"C:\movie.mkv", _ => DriveType.Fixed));
        Assert.False(NetworkPathClassifier.IsNetworkPath(@"E:\movie.mkv", _ => DriveType.Removable));
    }

    // ---------- MediaFolderConfig canonical key ----------

    [Fact]
    public void MediaFolderConfig_ExtendedLengthSpelling_MergesWithDisabledEntry()
    {
        var entries = MediaFolderConfigCodec.Parse(
            """[{"path":"D:\\Movies","kind":"auto","enabled":false},{"path":"\\\\?\\D:\\Movies","kind":"auto","enabled":true}]""");
        var entry = Assert.Single(entries);
        Assert.False(entry.Enabled); // disabled wins: no spelling bypass
    }

    [Fact]
    public void MediaFolderConfig_DotSegmentsAndUncSpellings_Merge()
    {
        var entries = MediaFolderConfigCodec.Parse(
            """[{"path":"D:\\Media\\..\\Movies","enabled":true},{"path":"d:/movies/","enabled":false},{"path":"\\\\?\\UNC\\nas\\share","enabled":true},{"path":"//nas/share","enabled":false}]""");
        Assert.Equal(2, entries.Count);
        Assert.All(entries, e => Assert.False(e.Enabled));
    }

    // ---------- Subtitle ordinal ----------

    [Fact]
    public void SubtitleOrdinal_ReleaseYearIsNotDuplicateOrdinal()
    {
        DetectedSubtitle Sub(string name) =>
            new($@"D:\M\{name}", name, ".srt", "AR", "Arabic", IsForced: false, IsSdh: false);
        var primary = Sub("Movie.2024.ar.srt");
        var duplicate = Sub("Movie.2024.2.ar.srt");
        Assert.Equal(primary.FilePath,
            SubtitleDiscoveryService.SelectPreferredSubtitlePath(new[] { duplicate, primary }, "ar"));
        // Downloader duplicate slot still sorts after the primary.
        var plain = Sub("Movie.ar.srt");
        var dup2 = Sub("Movie.2.ar.srt");
        Assert.Equal(plain.FilePath,
            SubtitleDiscoveryService.SelectPreferredSubtitlePath(new[] { dup2, plain }, "ar"));
    }

    // ---------- NetworkReadGuard probe fault clears poison ----------

    [Fact]
    public void Guard_ProbeFault_ClearsPoison()
    {
        using var release = new ManualResetEventSlim(false);
        var guard = new NetworkReadGuard(TimeSpan.FromMilliseconds(50));
        try
        {
            Assert.False(guard.Execute(@"\\server\share\hung.mkv",
                () => { release.Wait(); return true; }, () => false));

            // Wait for the probe window, then probe with a faulting read: the
            // share answered (ordinary fault), so poison must lift.
            var probed = false;
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (DateTime.UtcNow < deadline && !probed)
            {
                try
                {
                    guard.Execute<bool>(@"\\server\share\gone.mkv",
                        () => throw new IOException("file deleted"), () => false);
                    Thread.Sleep(20); // not probe-due yet, unavailable sentinel
                }
                catch (IOException)
                {
                    probed = true;
                }
            }

            Assert.True(probed);
            Assert.True(guard.Execute(@"\\server\share\ok.mkv", () => true, () => false));
        }
        finally
        {
            release.Set();
        }
    }

    // ---------- Coordinator tri-state probe ----------

    [Fact]
    public void ProbeEntry_AccessDenied_IsUnknownNotMissing()
    {
        var path = Path.Combine(_root, "whatever.mkv");
        Assert.Equal(FileOperationCoordinator.EntryState.Unknown,
            FileOperationCoordinator.ProbeEntry(path, _ => throw new UnauthorizedAccessException()));
        Assert.Equal(FileOperationCoordinator.EntryState.Missing,
            FileOperationCoordinator.ProbeEntry(path, _ => throw new FileNotFoundException()));
        Assert.Equal(FileOperationCoordinator.EntryState.Exists,
            FileOperationCoordinator.ProbeEntry(path, _ => FileAttributes.Normal));
    }

    // ---------- MediaFileActions folder mode ----------

    [Fact]
    public void MediaFileActions_DirectoryMode_AlwaysExplorerNeverShellExecutePath()
    {
        // Even if the path now points at an executable, directory mode must
        // hand it to Explorer as an argument, not shell-execute it.
        var swapped = Path.Combine(_root, "evil.exe");
        var start = MediaFileActions.BuildStartInfo(swapped, selectFile: false, directory: true);
        Assert.EndsWith("explorer.exe", start.FileName, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("evil.exe", start.Arguments);
    }

    // ---------- SmartCleanup identity ----------

    [Fact]
    public async Task SmartCleanup_IdentityMismatch_RefusesDelete_MatchDeletes()
    {
        var dir = Dir("cleanup");
        var orphan = Write(dir, "orphan.ar.srt", "subtitle-content");
        var info = new FileInfo(orphan);

        var refused = await SmartCleanupService.DeleteCandidatesSafelyAsync(
            new[] { new SmartCleanupService.CleanupCandidate(orphan, info.Length + 1, info.LastWriteTimeUtc) },
            new[] { dir });
        Assert.Equal(0, refused.DeletedCount);
        Assert.True(File.Exists(orphan));

        var deleted = await SmartCleanupService.DeleteCandidatesSafelyAsync(
            new[] { new SmartCleanupService.CleanupCandidate(orphan, info.Length, info.LastWriteTimeUtc) },
            new[] { dir });
        Assert.Equal(1, deleted.DeletedCount);
        Assert.False(File.Exists(orphan));
    }

    // ---------- Sidecar rename fast path ----------

    [Fact]
    public void SidecarMove_SameFolder_RenamesPreservingContentAndMtime()
    {
        var dir = Dir("sidecar");
        var source = Write(dir, "movie.ar.srt", "AR-CONTENT");
        var destination = Path.Combine(dir, "Movie (2024).ar.srt");
        var mtime = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(source, mtime);

        var moved = SidecarSubtitlePlanner.ExecuteSidecarMoves(
            new[] { new SidecarSubtitleMove(source, destination) }, new[] { dir });

        Assert.Single(moved);
        Assert.False(File.Exists(source));
        Assert.Equal("AR-CONTENT", File.ReadAllText(destination));
        Assert.Equal(mtime, File.GetLastWriteTimeUtc(destination));
    }

    [Fact]
    public void SidecarMove_DestinationAppears_NeverOverwrites()
    {
        var dir = Dir("sidecar-collision");
        var source = Write(dir, "movie.ar.srt", "SOURCE");
        var destination = Write(dir, "Movie (2024).ar.srt", "EXISTING");

        var moved = SidecarSubtitlePlanner.ExecuteSidecarMoves(
            new[] { new SidecarSubtitleMove(source, destination) }, new[] { dir });

        Assert.Empty(moved);
        Assert.Equal("SOURCE", File.ReadAllText(source));
        Assert.Equal("EXISTING", File.ReadAllText(destination));
    }

    // ---------- LibraryRepair Present guard ----------

    [Fact]
    public void LibraryRepair_OnlyMissingFile_RefusesMoveToSeries()
    {
        var dbPath = Path.Combine(_root, "repair.db");
        var connectionString = $"Data Source={dbPath}";
        new DatabaseMigrator(connectionString).Migrate();
        var factory = new CatalogUnitOfWorkFactory(connectionString);
        var now = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        int movieId, showId;
        using (var uow = factory.Begin())
        {
            var movie = uow.Movies.Create(
                new MovieCatalogData(null, null, "Show 5", null, null, null,
                    ImmutableArray<string>.Empty, null, null, null, MetadataStatus.Pending), now);
            movieId = movie.Id;
            var filePath = Write(_root, "show5.mkv", "payload");
            var file = uow.MediaFiles.Add(
                new VerifiedMediaFileFacts(filePath, new FileInfo(filePath).Length, ".mkv", null, null, null, now),
                movie.Id);
            uow.MediaFiles.MarkMissing(file.Id, now);
            showId = uow.TvShows.Create(new TvShowCatalogData(null, null, "Show"), now).Id;
            uow.Commit();
        }

        var repair = new LibraryRepairService(factory, () => now);
        Assert.Throws<InvalidOperationException>(() => repair.MoveMovieToSeries(movieId, showId, 1, 5));

        using var check = factory.Begin();
        Assert.NotNull(check.Movies.GetById(movieId)); // personal state preserved
        SqliteConnection.ClearAllPools();
    }
}
