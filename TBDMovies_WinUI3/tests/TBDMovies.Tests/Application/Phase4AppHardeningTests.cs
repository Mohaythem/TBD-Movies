using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TBDMovies.Application.Dto;
using TBDMovies.Application.External;
using TBDMovies.Application.Playback;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Services;
using TBDMovies.Application.Trakt;
using TBDMovies.Domain.Core.Operations;
using TBDMovies.Domain.Core.Safety;
using TBDMovies.Domain.Library.Availability;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Personal;
using TBDMovies.Domain.Media;
using TBDMovies.Domain.Playback;
using TBDMovies.FileSystem.Discovery;
using TBDMovies.FileSystem.Safety;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class Phase4AppHardeningTests : IDisposable
{
    private readonly string _workspace = Path.Combine(
        Path.GetTempPath(),
        $"tbd_phase4_app_hardening_{Guid.NewGuid():N}");

    public Phase4AppHardeningTests()
    {
        Directory.CreateDirectory(_workspace);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var full = Path.GetFullPath(_workspace);
        Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), full, StringComparison.OrdinalIgnoreCase);
        try
        {
            if (Directory.Exists(full))
            {
                Directory.Delete(full, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup on Windows after SQLite pool release
        }
    }

    // -------------------------------------------------------------------------
    // H16: LibraryExportFormatter CSV formula injection neutralization
    // -------------------------------------------------------------------------
    [Fact]
    public void H16_FormatCsv_NeutralizesAllFormulaTriggersBeforeQuoting_AndLeavesBenignCellsUnchanged()
    {
        var rows = new[]
        {
            new LibraryExportFormatter.ExportRow(
                "Movie", "=CMD|' /C calc'!A0", "+1+1", "-2+3", 2024, "@SUM(1,2)",
                true, 8, false, false, ["Action"]),
            new LibraryExportFormatter.ExportRow(
                "Movie", "\tTabInject", "\rCrInject", "=HYPERLINK(\"http://x\",\"y\")", 2023, "12345",
                false, null, true, false, ["=1,2", "Drama"]),
            new LibraryExportFormatter.ExportRow(
                "Movie", "Inception", "Inception", "استهلال", 2010, "27205",
                true, 9, true, false, ["Sci-Fi", "Thriller"])
        };

        var csv = LibraryExportFormatter.FormatCsv(rows);
        var lines = csv.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(4, lines.Length);

        // Row 1: =, +, -, @ triggers prefixed with single quote
        Assert.Contains(",'=CMD|' /C calc'!A0,'+1+1,'-2+3,2024,\"'@SUM(1,2)\",", lines[1]);

        // Row 2: \t, \r, formula with quotes/commas prefixed BEFORE CSV quoting
        Assert.Contains(",'\tTabInject,", lines[2]);
        Assert.Contains("\"'=HYPERLINK(\"\"http://x\"\",\"\"y\"\")\"", lines[2]);
        Assert.Contains("\"'=1,2; Drama\"", lines[2]);
        Assert.Contains("\"\'\rCrInject\"", csv);

        // Row 3: benign cells must NOT be prefixed with single quote
        Assert.StartsWith("Movie,Inception,Inception,استهلال,2010,27205,Yes,9,Yes,No,Sci-Fi; Thriller,", lines[3]);
    }

    // -------------------------------------------------------------------------
    // H17: PlaybackTrackingService catches OCE on _scrobbleGate.WaitAsync timeout
    // -------------------------------------------------------------------------
    [Fact]
    public async Task H17_PlaybackTrackingService_ScrobbleGateTimeout_ReturnsFalseAndEnqueuesPendingWatched()
    {
        var dbPath = Path.Combine(_workspace, $"playback_h17_{Guid.NewGuid():N}.db");
        var connStr = $"Data Source={dbPath}";
        new DatabaseMigrator(connStr).Migrate();

        using (var conn = TestDb.OpenForeignKeysOn(connStr))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO movies (id, title, year, created_at, updated_at, date_added)
                VALUES
                    (10, 'Qualifying Movie', 2025, datetime('now'), datetime('now'), datetime('now')),
                    (11, 'Short Watch Movie', 2025, datetime('now'), datetime('now'), datetime('now'));
                INSERT INTO media_files (id, movie_id, current_path, path_key, file_size, status, discovered_at, last_seen_at)
                VALUES
                    (100, 10, '/media/qualifying.mkv', '/media/qualifying.mkv', 2048, 'PRESENT', datetime('now'), datetime('now')),
                    (101, 11, '/media/short.mkv', '/media/short.mkv', 2048, 'PRESENT', datetime('now'), datetime('now'));
            ";
            cmd.ExecuteNonQuery();
        }

        var personalRepo = new PersonalLibraryRepository(connStr);
        var startGateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStartGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var blockingTrakt = new BlockingStartTraktClient(startGateEntered, releaseStartGate);
        var launcher = new ImmediateExitLauncher(startGateEntered);
        var fixedNow = new DateTimeOffset(2026, 12, 20, 14, 0, 0, TimeSpan.Zero);

        var service = new PlaybackTrackingService(
            launcher,
            traktDataClient: blockingTrakt,
            traktAuthService: new ConnectedTraktAuthService(),
            traktClientId: "test_client_id",
            personalLibraryRepository: personalRepo,
            clock: () => fixedNow);

        var qualifyingTarget = new PlaybackMediaTarget(
            MediaFileId: 100,
            FilePath: "/media/qualifying.mkv",
            TotalDurationSeconds: 1000,
            IsMovie: true,
            MovieId: 10,
            MovieTmdbId: 55001,
            MovieTitle: "Qualifying Movie",
            MovieYear: 2025);

        try
        {
            // Exit at 90% while ScrobbleStartAsync holds _scrobbleGate past the 5s Stop timeout.
            launcher.SimulatedExitPosition = 900;
            var started = await service.StartPlaybackAsync(qualifyingTarget);
            Assert.True(started);

            // Wait for the exit callback (which hits the 5s scrobble gate timeout) to finish cleanly.
            var exitTask = launcher.ExitCallbackTask;
            Assert.NotNull(exitTask);
            var completedInTime = await Task.WhenAny(exitTask!, Task.Delay(TimeSpan.FromSeconds(12))) == exitTask;
            Assert.True(completedInTime, "Exit callback should finish after 5s scrobble gate timeout.");
            await exitTask!; // Must NOT throw OperationCanceledException

            var pending = personalRepo.ListTraktPendingWatched();
            var item = Assert.Single(pending);
            Assert.Equal("MOVIE", item.MediaKind);
            Assert.Equal(55001, item.TmdbId);
            Assert.True(item.IsWatched);
        }
        finally
        {
            releaseStartGate.TrySetResult();
        }

        // Discriminating negative check: non-qualifying playback (<80%) must NOT enqueue a second pending item.
        var nonQualifyingTarget = new PlaybackMediaTarget(
            MediaFileId: 101,
            FilePath: "/media/short.mkv",
            TotalDurationSeconds: 1000,
            IsMovie: true,
            MovieId: 11,
            MovieTmdbId: 55002,
            MovieTitle: "Short Watch Movie",
            MovieYear: 2025);

        var fastLauncher = new ImmediateExitLauncher(waitForGate: null) { SimulatedExitPosition = 300 };
        var fastService = new PlaybackTrackingService(
            fastLauncher,
            traktDataClient: new FailingStopTraktClient(),
            traktAuthService: new ConnectedTraktAuthService(),
            traktClientId: "test_client_id",
            personalLibraryRepository: personalRepo,
            clock: () => fixedNow);

        await fastService.StartPlaybackAsync(nonQualifyingTarget);
        await fastLauncher.ExitCallbackTask!;

        var pendingAfterSecond = personalRepo.ListTraktPendingWatched();
        Assert.Single(pendingAfterSecond);
        Assert.DoesNotContain(pendingAfterSecond, p => p.TmdbId == 55002);
    }

    // -------------------------------------------------------------------------
    // H19: OrganizationService respects injected approvedRootsProvider
    // -------------------------------------------------------------------------
    [Fact]
    public void H19_OrganizationService_UsesApprovedRootsProvider_AndRejectsUnapprovedDestination()
    {
        var dbPath = Path.Combine(_workspace, $"org_h19_{Guid.NewGuid():N}.db");
        var connStr = $"Data Source={dbPath}";
        new DatabaseMigrator(connStr).Migrate();

        var approvedRoot = Path.Combine(_workspace, "approved_library");
        var approvedSubdir = Path.Combine(approvedRoot, "Organized");
        var unapprovedRoot = Path.Combine(_workspace, "unapproved_outside");
        Directory.CreateDirectory(approvedRoot);
        Directory.CreateDirectory(approvedSubdir);
        Directory.CreateDirectory(unapprovedRoot);

        var fileA = Path.Combine(approvedRoot, "FilmA.mkv");
        var fileB = Path.Combine(approvedRoot, "FilmB.mkv");
        File.WriteAllText(fileA, "movie-a-content");
        File.WriteAllText(fileB, "movie-b-content");

        using (var conn = TestDb.OpenForeignKeysOn(connStr))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO movies (id, title, year, created_at, updated_at, date_added)
                VALUES
                    (1, 'Film A', 2024, datetime('now'), datetime('now'), datetime('now')),
                    (2, 'Film B', 2024, datetime('now'), datetime('now'), datetime('now'));
                INSERT INTO media_files (id, movie_id, current_path, path_key, file_size, status, discovered_at, last_seen_at)
                VALUES
                    (10, 1, $p1, $k1, 15, 'PRESENT', datetime('now'), datetime('now')),
                    (11, 2, $p2, $k2, 15, 'PRESENT', datetime('now'), datetime('now'));
            ";
            cmd.Parameters.AddWithValue("$p1", fileA);
            cmd.Parameters.AddWithValue("$k1", fileA.ToUpperInvariant());
            cmd.Parameters.AddWithValue("$p2", fileB);
            cmd.Parameters.AddWithValue("$k2", fileB.ToUpperInvariant());
            cmd.ExecuteNonQuery();
        }

        var coordinator = new RecordingApprovedRootsCoordinator();
        using var repoConn = TestDb.OpenForeignKeysOn(connStr);
        var mediaFiles = new MediaFileRepository(repoConn);

        var restrictedOrg = new OrganizationService(
            mediaFiles,
            coordinator,
            approvedRootsProvider: () => new[] { approvedRoot });

        // Moving to an unapproved root must be rejected (approvedRoots must NOT self-approve destinationRoot)
        Assert.Throws<UnsafePathException>(() =>
            restrictedOrg.PrepareOrganization(10, unapprovedRoot, "FilmA.mkv"));
        Assert.NotNull(coordinator.LastApprovedRoots);
        Assert.DoesNotContain(
            coordinator.LastApprovedRoots!,
            r => string.Equals(Path.GetFullPath(r), Path.GetFullPath(unapprovedRoot), StringComparison.OrdinalIgnoreCase));

        // Moving within the approved root must succeed and pass only the approved root
        var allowedPreview = restrictedOrg.PrepareOrganization(10, approvedSubdir, "FilmA_Renamed.mkv");
        Assert.Equal(Path.Combine(approvedSubdir, "FilmA_Renamed.mkv"), allowedPreview.Plan.Destination);
        Assert.Single(coordinator.LastApprovedRoots!);
        Assert.Equal(Path.GetFullPath(approvedRoot), coordinator.LastApprovedRoots![0]);
        restrictedOrg.DiscardOrganizationPreview(allowedPreview.PreviewId);

        // Backward compatibility: null provider keeps existing behavior for fileB
        var defaultOrg = new OrganizationService(mediaFiles, coordinator);
        var fallbackPreview = defaultOrg.PrepareOrganization(11, unapprovedRoot, "FilmB.mkv");
        Assert.Equal(Path.Combine(unapprovedRoot, "FilmB.mkv"), fallbackPreview.Plan.Destination);
        Assert.Contains(
            coordinator.LastApprovedRoots!,
            r => string.Equals(Path.GetFullPath(r), Path.GetFullPath(unapprovedRoot), StringComparison.OrdinalIgnoreCase));
        defaultOrg.DiscardOrganizationPreview(fallbackPreview.PreviewId);
    }

    // -------------------------------------------------------------------------
    // H20: ReconciliationService canonicalizes ExpectedPath in ConfirmMediaRelink
    // -------------------------------------------------------------------------
    [Fact]
    public void H20_ReconciliationService_ConfirmMediaRelink_CanonicalizesExpectedPath()
    {
        var dbPath = Path.Combine(_workspace, $"reconcile_h20_{Guid.NewGuid():N}.db");
        var connStr = $"Data Source={dbPath}";
        new DatabaseMigrator(connStr).Migrate();

        var mediaDir = Path.Combine(_workspace, "relink_media");
        Directory.CreateDirectory(mediaDir);

        var candidateA = Path.Combine(mediaDir, "RecoveredA.mkv");
        var candidateB = Path.Combine(mediaDir, "RecoveredB.mkv");
        File.WriteAllBytes(candidateA, new byte[4096]);
        File.WriteAllBytes(candidateB, new byte[8192]);

        // Deliberately store a non-canonical path (contains "sub/..") in the catalog for file 1
        var nonCanonicalStoredPath = Path.Combine(mediaDir, "sub", "..", "MissingA.mkv");
        var canonicalStoredPathB = Path.Combine(mediaDir, "MissingB.mkv");

        using (var conn = TestDb.OpenForeignKeysOn(connStr))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO movies (id, title, year, created_at, updated_at, date_added)
                VALUES
                    (1, 'Missing Movie A', 2022, datetime('now'), datetime('now'), datetime('now')),
                    (2, 'Missing Movie B', 2023, datetime('now'), datetime('now'), datetime('now'));
                INSERT INTO media_files (id, movie_id, current_path, path_key, file_size, status, discovered_at, last_seen_at)
                VALUES
                    (100, 1, $p1, $k1, 4096, 'MISSING', datetime('now'), datetime('now')),
                    (101, 2, $p2, $k2, 8192, 'MISSING', datetime('now'), datetime('now'));
            ";
            cmd.Parameters.AddWithValue("$p1", nonCanonicalStoredPath);
            cmd.Parameters.AddWithValue("$k1", Path.GetFullPath(nonCanonicalStoredPath).ToUpperInvariant());
            cmd.Parameters.AddWithValue("$p2", canonicalStoredPathB);
            cmd.Parameters.AddWithValue("$k2", canonicalStoredPathB.ToUpperInvariant());
            cmd.ExecuteNonQuery();
        }

        using var repoConn = TestDb.OpenForeignKeysOn(connStr);
        var mediaFiles = new MediaFileRepository(repoConn);
        var reconciliation = new ReconciliationService(mediaFiles, new ManagedAvailabilityInspector());

        // Prepare & confirm relink for the non-canonical stored path: must succeed
        var previewA = reconciliation.PrepareMediaRelink(100, candidateA);
        var resultA = reconciliation.ConfirmMediaRelink(previewA.PreviewId);
        Assert.Equal(Path.GetFullPath(candidateA), resultA.MediaFile.CurrentPath);
        Assert.Equal(MediaFileStatus.Present, resultA.MediaFile.Status);

        // Discriminating negative check: if record genuinely changes between prepare and confirm, still throws
        var previewB = reconciliation.PrepareMediaRelink(101, candidateB);
        using (var conn = TestDb.OpenForeignKeysOn(connStr))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE media_files SET current_path = $newPath WHERE id = 101;";
            cmd.Parameters.AddWithValue("$newPath", Path.Combine(mediaDir, "ChangedElsewhere.mkv"));
            cmd.ExecuteNonQuery();
        }
        Assert.Throws<InvalidOperationException>(() => reconciliation.ConfirmMediaRelink(previewB.PreviewId));
    }

    // -------------------------------------------------------------------------
    // H22: TvBatchAnalysisService marks colliding duplicate episode files CanImport = false
    // -------------------------------------------------------------------------
    [Fact]
    public void H22_TvBatchAnalysisService_DuplicateEpisodeFiles_SetCanImportFalse_WhileUniqueEpisodesRemainImportable()
    {
        var tvRoot = Path.Combine(_workspace, "tv_h22");
        var seasonDir = Path.Combine(tvRoot, "Severance", "Season 01");
        Directory.CreateDirectory(seasonDir);

        var dup720 = Path.Combine(seasonDir, "Severance.S01E01.720p.mkv");
        var dup1080 = Path.Combine(seasonDir, "Severance.S01E01.1080p.mkv");
        var uniqueEp2 = Path.Combine(seasonDir, "Severance.S01E02.1080p.mkv");
        File.WriteAllText(dup720, "ep1-720");
        File.WriteAllText(dup1080, "ep1-1080");
        File.WriteAllText(uniqueEp2, "ep2-1080");

        var discovery = new MediaDiscoveryService();
        var analysis = new TvBatchAnalysisService();
        var discovered = discovery.Discover(tvRoot, recursive: true);
        var result = analysis.Analyze(tvRoot, discovered);

        Assert.Equal(3, result.AllFiles.Count);

        var ep1Files = result.AllFiles.Where(f => f.EpisodeNumber == 1).ToList();
        var ep2File = Assert.Single(result.AllFiles, f => f.EpisodeNumber == 2);

        Assert.Equal(2, ep1Files.Count);
        Assert.All(ep1Files, f =>
        {
            Assert.False(f.CanImport);
            Assert.True(f.RequiresReview);
            Assert.Contains(f.Warnings, w => w.Code == TvBatchWarningCode.DuplicateEpisodePosition);
        });

        Assert.True(ep2File.CanImport);
        Assert.False(ep2File.RequiresReview);
        Assert.DoesNotContain(ep2File.Warnings, w => w.Code == TvBatchWarningCode.DuplicateEpisodePosition);
    }

    // -------------------------------------------------------------------------
    // H23: SmartCleanupService skips reparse points (symlinks) during directory enumeration
    // -------------------------------------------------------------------------
    [Fact]
    public async Task H23_SmartCleanupService_FindOrphanedSubtitles_SkipsSymlinkReparsePoints()
    {
        var mediaRoot = Path.Combine(_workspace, "cleanup_h23");
        var externalDir = Path.Combine(_workspace, "external_secret");
        Directory.CreateDirectory(mediaRoot);
        Directory.CreateDirectory(externalDir);

        var realVideo = Path.Combine(mediaRoot, "Movie.mkv");
        var matchedSub = Path.Combine(mediaRoot, "Movie.en.srt");
        var realOrphan = Path.Combine(mediaRoot, "Orphan.srt");
        var externalTarget = Path.Combine(externalDir, "Outside.srt");
        var symlinkSub = Path.Combine(mediaRoot, "LinkedOrphan.srt");

        File.WriteAllText(realVideo, "video");
        File.WriteAllText(matchedSub, "matched subtitle");
        File.WriteAllText(realOrphan, "real orphan subtitle");
        File.WriteAllText(externalTarget, "external file");
        File.CreateSymbolicLink(symlinkSub, externalTarget);

        var orphans = await SmartCleanupService.FindOrphanedSubtitlesAsync(new[] { mediaRoot });

        var only = Assert.Single(orphans);
        Assert.Equal(Path.GetFullPath(realOrphan), Path.GetFullPath(only.FilePath));
        Assert.DoesNotContain(orphans, o => string.Equals(o.FileName, "LinkedOrphan.srt", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(orphans, o => string.Equals(o.FileName, "Movie.en.srt", StringComparison.OrdinalIgnoreCase));
    }

    // -------------------------------------------------------------------------
    // H24: StorageAnalysisService excludes SameExternalIdMovie IDs from MultiFileMovie
    // -------------------------------------------------------------------------
    [Fact]
    public void H24_StorageAnalysisService_ExcludesSameExternalIdMoviesFromMultiFileMovie_PreventingDoubleCount()
    {
        var rows = new[]
        {
            // MovieId 10 has 2 files AND shares (tmdb, 603) with MovieId 11 (1 file) -> ONLY SameExternalIdMovie!
            new MediaFileStorageRow(1, "/movies/Matrix.720p.mkv", "/MOVIES/MATRIX.720P.MKV", 2_000_000_000L, "720p", "h264", "BluRay", true, 10, "The Matrix", "tmdb", "603", null, null, null, null),
            new MediaFileStorageRow(2, "/movies/Matrix.1080p.mkv", "/MOVIES/MATRIX.1080P.MKV", 5_000_000_000L, "1080p", "h265", "BluRay", true, 10, "The Matrix", "tmdb", "603", null, null, null, null),
            new MediaFileStorageRow(3, "/movies/Matrix.4K.mkv", "/MOVIES/MATRIX.4K.MKV", 15_000_000_000L, "2160p", "h265", "Remux", true, 11, "The Matrix", "TMDB", "603", null, null, null, null),

            // MovieId 20 has 2 files and NO other MovieId shares its external ID -> MultiFileMovie
            new MediaFileStorageRow(4, "/movies/Dune.720p.mkv", "/MOVIES/DUNE.720P.MKV", 1_000_000_000L, "720p", "h264", "WEB-DL", true, 20, "Dune", "tmdb", "438631", null, null, null, null),
            new MediaFileStorageRow(5, "/movies/Dune.1080p.mkv", "/MOVIES/DUNE.1080P.MKV", 3_000_000_000L, "1080p", "h265", "WEB-DL", true, 20, "Dune", "tmdb", "438631", null, null, null, null),

            // MovieId 30 is unique -> no duplicate group
            new MediaFileStorageRow(6, "/movies/Solo.mkv", "/MOVIES/SOLO.MKV", 4_000_000_000L, "1080p", "h265", "BluRay", true, 30, "Solo", "tmdb", "999999", null, null, null, null)
        };

        var groups = StorageAnalysisService.FindLibraryDuplicates(rows);

        Assert.Equal(2, groups.Count);
        Assert.DoesNotContain(groups, g => g.Kind == DuplicateGroupKind.MultiFileMovie && g.PrimaryItemId == 10);

        var sameExtGroup = Assert.Single(groups, g => g.Kind == DuplicateGroupKind.SameExternalIdMovie);
        Assert.Equal(3, sameExtGroup.Files.Count);
        Assert.Equal(3, sameExtGroup.Files.Single(f => f.IsRecommendedToKeep).MediaFileId);
        Assert.Equal(7_000_000_000L, sameExtGroup.ReclaimableBytes);

        var multiFileGroup = Assert.Single(groups, g => g.Kind == DuplicateGroupKind.MultiFileMovie);
        Assert.Equal(20, multiFileGroup.PrimaryItemId);
        Assert.Equal(2, multiFileGroup.Files.Count);
        Assert.Equal(5, multiFileGroup.Files.Single(f => f.IsRecommendedToKeep).MediaFileId);
        Assert.Equal(1_000_000_000L, multiFileGroup.ReclaimableBytes);

        // No file appears in more than one group
        var allFileIds = groups.SelectMany(g => g.Files).Select(f => f.MediaFileId).ToList();
        Assert.Equal(allFileIds.Count, allFileIds.Distinct().Count());

        var summary = StorageAnalysisService.BuildStorageAnalysis(rows, groups);
        Assert.Equal(2, summary.DuplicateGroupCount);
        Assert.Equal(3, summary.DuplicateExtraFileCount);
        Assert.Equal(8_000_000_000L, summary.ReclaimableDuplicateBytes);
    }

    // -------------------------------------------------------------------------
    // Local test doubles for H17, H19, H20 (Linux-compatible, no Windows P/Invoke)
    // -------------------------------------------------------------------------
    private sealed class RecordingApprovedRootsCoordinator : IFileOperationCoordinator
    {
        public IReadOnlyList<string>? LastApprovedRoots { get; private set; }

        public (FileOperationPlan Plan, SourceIdentity SourceIdentity) Preview(
            OperationType operationType,
            string source,
            string destination,
            IReadOnlyList<string> approvedRoots,
            int? mediaFileId = null,
            string? reversesOperationId = null)
        {
            LastApprovedRoots = approvedRoots.ToArray();
            var fullDest = Path.GetFullPath(destination);
            var insideApprovedRoot = approvedRoots.Any(root =>
            {
                var rel = Path.GetRelativePath(Path.GetFullPath(root), fullDest);
                return rel == "." || (!rel.Equals("..", StringComparison.Ordinal) &&
                                      !rel.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                                      !Path.IsPathRooted(rel));
            });

            if (!insideApprovedRoot)
            {
                throw new UnsafePathException($"Destination '{fullDest}' is outside approved roots.");
            }

            var plan = new FileOperationPlan(
                Guid.NewGuid().ToString("D"),
                operationType,
                source,
                destination,
                mediaFileId,
                reversesOperationId);
            return (plan, new SourceIdentity(new FileInfo(source).Length, 1, 1, 1));
        }

        public (FileOperationPlan Plan, SourceIdentity SourceIdentity) Plan(
            OperationType operationType,
            string source,
            string destination,
            IReadOnlyList<string> approvedRoots,
            int? mediaFileId = null,
            string? reversesOperationId = null,
            SourceIdentity? expectedSourceIdentity = null) =>
            Preview(operationType, source, destination, approvedRoots, mediaFileId, reversesOperationId);

        public FileOperationRecord Execute(string operationId, IReadOnlyList<string> approvedRoots) =>
            throw new NotSupportedException();
        public RecoveryInspection InspectRecovery(string operationId, IReadOnlyList<string> approvedRoots) =>
            throw new NotSupportedException();
        public FileOperationRecord Recover(string operationId, IReadOnlyList<string> approvedRoots) =>
            throw new NotSupportedException();
        public IReadOnlyList<StaleTempFileInfo> DetectStaleTempFiles(IEnumerable<string> directoryRoots) =>
            Array.Empty<StaleTempFileInfo>();
    }

    private sealed class ManagedAvailabilityInspector : IAvailabilityInspector
    {
        public AvailabilityInspection Inspect(string path)
        {
            var full = Path.GetFullPath(path);
            if (!File.Exists(full))
            {
                return new AvailabilityInspection(full, AvailabilityInspectionStatus.Missing);
            }

            var info = new FileInfo(full);
            return new AvailabilityInspection(
                full,
                AvailabilityInspectionStatus.Present,
                new MediaFileIdentity(info.Length, info.LastWriteTimeUtc.Ticks, info.CreationTimeUtc.Ticks, 1, 1));
        }

        public bool IsStorageAvailable(string path) => true;
    }
    private sealed class ImmediateExitLauncher : IPlayerProcessLauncher
    {
        private readonly TaskCompletionSource? _waitForGate;

        public ImmediateExitLauncher(TaskCompletionSource? waitForGate)
        {
            _waitForGate = waitForGate;
        }

        public double SimulatedExitPosition { get; set; }
        public Task? ExitCallbackTask { get; private set; }

        public async Task<bool> LaunchAndTrackAsync(
            string filePath,
            double startPositionSeconds,
            double? totalDurationSeconds,
            MediaPlayerType playerType,
            string? customExecutablePath,
            string? customArgumentsTemplate,
            Func<double, double?, Task> onPlaybackExit,
            CancellationToken cancellationToken = default,
            Func<double, double?, bool, Task>? onProgressTick = null,
            string? subtitleFilePath = null)
        {
            if (_waitForGate is not null)
            {
                await _waitForGate.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }

            ExitCallbackTask = onPlaybackExit(SimulatedExitPosition, totalDurationSeconds);
            return true;
        }
    }

    private sealed class ConnectedTraktAuthService : ITraktAuthService
    {
        public TraktAuthState GetAuthState() => TraktAuthState.ConnectedState("phase4_user", DateTimeOffset.UtcNow.AddHours(1));
        public Task<string> GetAccessTokenAsync(bool forceRefresh = false, string? rejectedAccessToken = null, CancellationToken cancellationToken = default) => Task.FromResult("valid_token");
        public Task<TraktDeviceCode> BeginDeviceAuthAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<TraktAuthState> CompleteDeviceAuthAsync(TraktDeviceCode deviceCode, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RejectAccessTokenAsync(string rejectedAccessToken, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> RecordVerifiedAccountAsync(string accountId, string expectedAccessToken, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private sealed class BlockingStartTraktClient : ITraktDataClient
    {
        private readonly TaskCompletionSource _entered;
        private readonly TaskCompletionSource _release;

        public BlockingStartTraktClient(TaskCompletionSource entered, TaskCompletionSource release)
        {
            _entered = entered;
            _release = release;
        }

        public async Task<TraktScrobbleResult> ScrobbleStartAsync(TraktScrobblePayload payload, string clientId, string accessToken, CancellationToken cancellationToken = default)
        {
            _entered.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            return new TraktScrobbleResult(true, "start", payload.Progress);
        }

        public Task<TraktScrobbleResult> ScrobblePauseAsync(TraktScrobblePayload payload, string clientId, string accessToken, CancellationToken cancellationToken = default)
            => Task.FromResult(new TraktScrobbleResult(true, "pause", payload.Progress));
        public Task<TraktScrobbleResult> ScrobbleStopAsync(TraktScrobblePayload payload, string clientId, string accessToken, CancellationToken cancellationToken = default)
            => Task.FromResult(new TraktScrobbleResult(true, "stop", payload.Progress));
        public Task<JsonElement> GetAccountAsync(string clientId, string accessToken, CancellationToken cancellationToken = default) => Task.FromResult(default(JsonElement));
        public Task<JsonElement> GetResourceAsync(TraktResourceSpec resource, string clientId, string accessToken, CancellationToken cancellationToken = default) => Task.FromResult(default(JsonElement));
        public Task<JsonElement> AddHistoryAsync(TraktSyncHistoryPayload payload, string clientId, string accessToken, CancellationToken cancellationToken = default) => Task.FromResult(default(JsonElement));
        public Task<JsonElement> RemoveHistoryAsync(TraktSyncHistoryPayload payload, string clientId, string accessToken, CancellationToken cancellationToken = default) => Task.FromResult(default(JsonElement));
    }

    private sealed class FailingStopTraktClient : ITraktDataClient
    {
        public Task<TraktScrobbleResult> ScrobbleStartAsync(TraktScrobblePayload payload, string clientId, string accessToken, CancellationToken cancellationToken = default)
            => Task.FromResult(new TraktScrobbleResult(true, "start", payload.Progress));
        public Task<TraktScrobbleResult> ScrobblePauseAsync(TraktScrobblePayload payload, string clientId, string accessToken, CancellationToken cancellationToken = default)
            => Task.FromResult(new TraktScrobbleResult(true, "pause", payload.Progress));
        public Task<TraktScrobbleResult> ScrobbleStopAsync(TraktScrobblePayload payload, string clientId, string accessToken, CancellationToken cancellationToken = default)
            => Task.FromResult(new TraktScrobbleResult(false, "stop", payload.Progress, Error: "Timeout"));
        public Task<JsonElement> GetAccountAsync(string clientId, string accessToken, CancellationToken cancellationToken = default) => Task.FromResult(default(JsonElement));
        public Task<JsonElement> GetResourceAsync(TraktResourceSpec resource, string clientId, string accessToken, CancellationToken cancellationToken = default) => Task.FromResult(default(JsonElement));
        public Task<JsonElement> AddHistoryAsync(TraktSyncHistoryPayload payload, string clientId, string accessToken, CancellationToken cancellationToken = default) => Task.FromResult(default(JsonElement));
        public Task<JsonElement> RemoveHistoryAsync(TraktSyncHistoryPayload payload, string clientId, string accessToken, CancellationToken cancellationToken = default) => Task.FromResult(default(JsonElement));
    }
}
