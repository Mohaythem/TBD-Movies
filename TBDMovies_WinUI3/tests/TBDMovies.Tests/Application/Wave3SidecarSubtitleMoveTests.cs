using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Dto;
using TBDMovies.Application.External;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Core.Operations;
using TBDMovies.Domain.Core.Safety;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Media.Discovery;
using TBDMovies.Domain.Media.Parser;
using TBDMovies.Domain.Metadata.Contracts;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class Wave3SidecarSubtitleMoveTests : IDisposable
{
    private readonly string _dbPath;
    private readonly string _connectionString;
    private readonly string _workspace;
    private readonly string _ledgerDir;
    private readonly CatalogUnitOfWorkFactory _factory;

    public Wave3SidecarSubtitleMoveTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"tbdmovies_w3_sidecar_{Guid.NewGuid():N}.db");
        _connectionString = $"Data Source={_dbPath}";
        new DatabaseMigrator(_connectionString).Migrate();

        using (var conn = new SqliteConnection(_connectionString))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA foreign_keys = ON;";
            cmd.ExecuteNonQuery();
        }

        _factory = new CatalogUnitOfWorkFactory(_connectionString);
        _workspace = Path.Combine(Path.GetTempPath(), $"tbdmovies_w3_sidecar_{Guid.NewGuid():N}");
        _ledgerDir = Path.Combine(_workspace, "_ledger");
        Directory.CreateDirectory(_workspace);
        Directory.CreateDirectory(_ledgerDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();

        if (File.Exists(_dbPath))
        {
            File.Delete(_dbPath);
        }

        if (Directory.Exists(_workspace))
        {
            Directory.Delete(_workspace, recursive: true);
        }
    }

    [Fact]
    public void Planner_discovers_all_supported_sidecar_extensions_and_preserves_suffixes_while_ignoring_unrelated_files()
    {
        var sourceDir = Path.Combine(_workspace, "source");
        var destDir = Path.Combine(_workspace, "dest");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(destDir);

        var sourceVideo = WriteFile(sourceDir, "Inception.2010.1080p.mkv", "VIDEO");
        var destVideo = Path.Combine(destDir, "Inception (2010).mkv");

        // Matching sidecar files covering all 6 supported extensions and suffix forms
        WriteFile(sourceDir, "Inception.2010.1080p.srt", "srt");
        WriteFile(sourceDir, "Inception.2010.1080p.ar.srt", "ar");
        WriteFile(sourceDir, "Inception.2010.1080p.en.forced.srt", "en-forced");
        WriteFile(sourceDir, "Inception.2010.1080p.2.srt", "ord-2");
        WriteFile(sourceDir, "Inception.2010.1080p.ass", "ass");
        WriteFile(sourceDir, "Inception.2010.1080p.ssa", "ssa");
        WriteFile(sourceDir, "Inception.2010.1080p.vtt", "vtt");
        WriteFile(sourceDir, "Inception.2010.1080p.sub", "sub");
        WriteFile(sourceDir, "Inception.2010.1080p.idx", "idx");

        // Unrelated files in the same directory that must NEVER be matched
        WriteFile(sourceDir, "Inception.2010.1080p2.srt", "wrong-stem-digit");
        WriteFile(sourceDir, "Inception.2010.1080p_commentary.srt", "wrong-separator");
        WriteFile(sourceDir, "OtherMovie.ar.srt", "other-movie");
        WriteFile(sourceDir, "Inception.2010.1080p.nfo", "nfo");
        WriteFile(sourceDir, "Inception.2010.1080p.jpg", "jpg");

        var planned = SidecarSubtitlePlanner.PlanSidecarMoves(sourceVideo, destVideo, new[] { _workspace });

        Assert.Equal(9, planned.Count);
        var plannedDestNames = planned
            .Select(m => Path.GetFileName(m.DestinationPath))
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            new[]
            {
                "Inception (2010).2.srt",
                "Inception (2010).ar.srt",
                "Inception (2010).ass",
                "Inception (2010).en.forced.srt",
                "Inception (2010).idx",
                "Inception (2010).srt",
                "Inception (2010).ssa",
                "Inception (2010).sub",
                "Inception (2010).vtt",
            },
            plannedDestNames);
    }

    [Fact]
    public void Planner_skips_reparse_point_sidecar_subtitles()
    {
        var sourceDir = Path.Combine(_workspace, "sym_source");
        var externalDir = Path.Combine(_workspace, "sym_external");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(externalDir);

        var sourceVideo = WriteFile(sourceDir, "Dune.mkv", "VIDEO");
        var destVideo = Path.Combine(sourceDir, "Dune (2021).mkv");
        var realSub = WriteFile(sourceDir, "Dune.en.srt", "REAL_EN");
        var targetSub = WriteFile(externalDir, "secret.srt", "TARGET");
        var symlinkPath = Path.Combine(sourceDir, "Dune.ar.srt");

        File.CreateSymbolicLink(symlinkPath, targetSub);

        var planned = SidecarSubtitlePlanner.PlanSidecarMoves(sourceVideo, destVideo, new[] { _workspace });

        Assert.Single(planned);
        Assert.Equal(Path.GetFullPath(realSub), planned[0].SourcePath);
        Assert.DoesNotContain(planned, m => string.Equals(Path.GetFileName(m.SourcePath), "Dune.ar.srt", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Rename_moves_and_renames_companion_subtitles_and_undo_restores_them_across_service_instances()
    {
        var folder = Path.Combine(_workspace, "movies");
        Directory.CreateDirectory(folder);

        var sourceVideo = WriteMedia(folder, "matrix.1999.mkv");
        var arSub = WriteFile(folder, "matrix.1999.ar.srt", "AR_CONTENT");
        var enForcedSub = WriteFile(folder, "matrix.1999.en.forced.srt", "EN_FORCED_CONTENT");
        var unrelatedSub = WriteFile(folder, "other.ar.srt", "OTHER_CONTENT");

        var registered = NewImportService().RegisterMovieImport(Command(sourceVideo));
        using var store = new FileOperationStore(_connectionString);
        var coordinator = new CrossPlatformFileOperationCoordinator(store);
        var organization = new OrganizationService(
            MediaFiles(),
            coordinator,
            approvedRootsProvider: () => new[] { _workspace },
            sidecarLedgerDirectory: _ledgerDir);

        var preview = organization.PrepareOrganization(registered.MediaFile.Id, folder, "The Matrix (1999).mkv");

        Assert.NotNull(preview.SidecarSubtitles);
        Assert.Equal(2, preview.SidecarSubtitles!.Count);

        var result = organization.ConfirmOrganization(preview.PreviewId);
        Assert.Equal(OperationState.Committed, result.Record.State);
        Assert.NotNull(result.MovedSidecarSubtitles);
        Assert.Equal(2, result.MovedSidecarSubtitles!.Count);

        var renamedAr = Path.Combine(folder, "The Matrix (1999).ar.srt");
        var renamedEn = Path.Combine(folder, "The Matrix (1999).en.forced.srt");
        Assert.False(File.Exists(arSub));
        Assert.False(File.Exists(enForcedSub));
        Assert.True(File.Exists(renamedAr));
        Assert.True(File.Exists(renamedEn));
        Assert.Equal("AR_CONTENT", File.ReadAllText(renamedAr));
        Assert.Equal("EN_FORCED_CONTENT", File.ReadAllText(renamedEn));
        Assert.True(File.Exists(unrelatedSub));

        // Fresh OperationHistoryService instance (simulating app restart) reads the JSON sidecar ledger
        var history = new OperationHistoryService(
            store,
            coordinator,
            MediaFiles(),
            Movies(),
            approvedRootsProvider: () => new[] { _workspace },
            sidecarLedgerDirectory: _ledgerDir);

        var undoPreview = history.PrepareUndo(result.Record.Id);
        Assert.NotNull(undoPreview.SidecarSubtitles);
        Assert.Equal(2, undoPreview.SidecarSubtitles!.Count);

        var undoResult = history.ConfirmUndo(undoPreview.PreviewId);
        Assert.Equal(OperationState.Committed, undoResult.Record.State);
        Assert.NotNull(undoResult.RestoredSidecarSubtitles);
        Assert.Equal(2, undoResult.RestoredSidecarSubtitles!.Count);

        Assert.True(File.Exists(sourceVideo));
        Assert.True(File.Exists(arSub));
        Assert.True(File.Exists(enForcedSub));
        Assert.False(File.Exists(renamedAr));
        Assert.False(File.Exists(renamedEn));
        Assert.Equal("AR_CONTENT", File.ReadAllText(arSub));
        Assert.Equal("EN_FORCED_CONTENT", File.ReadAllText(enForcedSub));
        Assert.True(File.Exists(unrelatedSub));
    }

    [Fact]
    public void Move_to_new_folder_moves_companion_subtitles_and_undo_restores_them()
    {
        var sourceDir = Path.Combine(_workspace, "downloads");
        var destDir = Path.Combine(_workspace, "library");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(destDir);

        var sourceVideo = WriteMedia(sourceDir, "arrival.2016.mkv");
        var subDefault = WriteFile(sourceDir, "arrival.2016.srt", "DEFAULT");
        var subOrd = WriteFile(sourceDir, "arrival.2016.2.srt", "SECOND");
        var subIdx = WriteFile(sourceDir, "arrival.2016.idx", "IDX");
        var subBin = WriteFile(sourceDir, "arrival.2016.sub", "SUB");

        var registered = NewImportService().RegisterMovieImport(Command(sourceVideo));
        using var store = new FileOperationStore(_connectionString);
        var coordinator = new CrossPlatformFileOperationCoordinator(store);
        var organization = new OrganizationService(
            MediaFiles(),
            coordinator,
            approvedRootsProvider: () => new[] { _workspace },
            sidecarLedgerDirectory: _ledgerDir);

        var preview = organization.PrepareOrganization(registered.MediaFile.Id, destDir, "Arrival (2016).mkv");
        Assert.Equal(4, preview.SidecarSubtitles!.Count);

        var orgResult = organization.ConfirmOrganization(preview.PreviewId);
        Assert.Equal(OperationState.Committed, orgResult.Record.State);
        Assert.Equal(4, orgResult.MovedSidecarSubtitles!.Count);
        Assert.True(File.Exists(Path.Combine(destDir, "Arrival (2016).srt")));
        Assert.True(File.Exists(Path.Combine(destDir, "Arrival (2016).2.srt")));
        Assert.True(File.Exists(Path.Combine(destDir, "Arrival (2016).idx")));
        Assert.True(File.Exists(Path.Combine(destDir, "Arrival (2016).sub")));
        Assert.False(File.Exists(subDefault));
        Assert.False(File.Exists(subOrd));

        var history = new OperationHistoryService(
            store,
            coordinator,
            MediaFiles(),
            Movies(),
            approvedRootsProvider: () => new[] { _workspace },
            sidecarLedgerDirectory: _ledgerDir);

        var undoPreview = history.PrepareUndo(orgResult.Record.Id);
        Assert.Equal(4, undoPreview.SidecarSubtitles!.Count);

        var undoResult = history.ConfirmUndo(undoPreview.PreviewId);
        Assert.Equal(OperationState.Committed, undoResult.Record.State);
        Assert.Equal(4, undoResult.RestoredSidecarSubtitles!.Count);
        Assert.True(File.Exists(subDefault));
        Assert.True(File.Exists(subOrd));
        Assert.True(File.Exists(subIdx));
        Assert.True(File.Exists(subBin));
        Assert.False(File.Exists(Path.Combine(destDir, "Arrival (2016).srt")));
    }

    [Fact]
    public void ConfirmOrganization_skips_existing_destination_sidecar_without_overwriting_and_still_commits_video()
    {
        var sourceDir = Path.Combine(_workspace, "src_collision");
        var destDir = Path.Combine(_workspace, "dst_collision");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(destDir);

        var sourceVideo = WriteMedia(sourceDir, "interstellar.mkv");
        var srcAr = WriteFile(sourceDir, "interstellar.ar.srt", "SOURCE_AR");
        var srcEn = WriteFile(sourceDir, "interstellar.en.srt", "SOURCE_EN");
        var srcVtt = WriteFile(sourceDir, "interstellar.fr.vtt", "SOURCE_FR");

        // Pre-existing destination sidecar before PrepareOrganization
        var existingDstAr = WriteFile(destDir, "Interstellar (2014).ar.srt", "EXISTING_AR_DO_NOT_OVERWRITE");

        var registered = NewImportService().RegisterMovieImport(Command(sourceVideo));
        using var store = new FileOperationStore(_connectionString);
        var coordinator = new CrossPlatformFileOperationCoordinator(store);
        var organization = new OrganizationService(
            MediaFiles(),
            coordinator,
            approvedRootsProvider: () => new[] { _workspace },
            sidecarLedgerDirectory: _ledgerDir);

        var preview = organization.PrepareOrganization(registered.MediaFile.Id, destDir, "Interstellar (2014).mkv");
        // .ar.srt already exists at destination so only .en.srt and .fr.vtt are planned
        Assert.Equal(2, preview.SidecarSubtitles!.Count);

        // Simulate race: .en.srt appears at destination AFTER preview and BEFORE confirm
        var raceDstEn = WriteFile(destDir, "Interstellar (2014).en.srt", "RACE_EN_DO_NOT_OVERWRITE");

        var result = organization.ConfirmOrganization(preview.PreviewId);
        Assert.Equal(OperationState.Committed, result.Record.State);
        Assert.True(File.Exists(Path.Combine(destDir, "Interstellar (2014).mkv")));

        // Only .fr.vtt actually moved; neither existing destination file was overwritten
        Assert.Single(result.MovedSidecarSubtitles!);
        Assert.True(File.Exists(Path.Combine(destDir, "Interstellar (2014).fr.vtt")));
        Assert.False(File.Exists(srcVtt));
        Assert.Equal("EXISTING_AR_DO_NOT_OVERWRITE", File.ReadAllText(existingDstAr));
        Assert.Equal("RACE_EN_DO_NOT_OVERWRITE", File.ReadAllText(raceDstEn));
        Assert.True(File.Exists(srcAr));
        Assert.True(File.Exists(srcEn));
    }

    [Fact]
    public void ConfirmUndo_never_overwrites_existing_file_at_original_path_and_respects_approved_roots()
    {
        var sourceDir = Path.Combine(_workspace, "undo_src");
        var destDir = Path.Combine(_workspace, "undo_dst");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(destDir);

        var sourceVideo = WriteMedia(sourceDir, "dune2.mkv");
        var origAr = WriteFile(sourceDir, "dune2.ar.srt", "ORIG_AR");
        var origEn = WriteFile(sourceDir, "dune2.en.srt", "ORIG_EN");

        var registered = NewImportService().RegisterMovieImport(Command(sourceVideo));
        using var store = new FileOperationStore(_connectionString);
        var coordinator = new CrossPlatformFileOperationCoordinator(store);
        var organization = new OrganizationService(
            MediaFiles(),
            coordinator,
            approvedRootsProvider: () => new[] { _workspace },
            sidecarLedgerDirectory: _ledgerDir);

        var preview = organization.PrepareOrganization(registered.MediaFile.Id, destDir, "Dune Part Two (2024).mkv");
        var orgResult = organization.ConfirmOrganization(preview.PreviewId);
        Assert.Equal(2, orgResult.MovedSidecarSubtitles!.Count);

        var movedAr = Path.Combine(destDir, "Dune Part Two (2024).ar.srt");
        var movedEn = Path.Combine(destDir, "Dune Part Two (2024).en.srt");

        // Approved roots enforcement check: when approved roots exclude sourceDir, PlanUndoMoves returns empty
        var deniedUndoPlans = SidecarSubtitlePlanner.PlanUndoMoves(orgResult.MovedSidecarSubtitles!, new[] { destDir });
        Assert.Empty(deniedUndoPlans);

        // Create a conflicting file at the original .ar.srt location before Undo
        WriteFile(sourceDir, "dune2.ar.srt", "NEW_FILE_AT_ORIGINAL_AR");

        var history = new OperationHistoryService(
            store,
            coordinator,
            MediaFiles(),
            Movies(),
            approvedRootsProvider: () => new[] { _workspace },
            sidecarLedgerDirectory: _ledgerDir);

        var undoPreview = history.PrepareUndo(orgResult.Record.Id);
        // Only .en.srt is safe to restore without overwriting
        Assert.Single(undoPreview.SidecarSubtitles!);

        var undoResult = history.ConfirmUndo(undoPreview.PreviewId);
        Assert.Equal(OperationState.Committed, undoResult.Record.State);
        Assert.Single(undoResult.RestoredSidecarSubtitles!);

        Assert.True(File.Exists(sourceVideo));
        Assert.True(File.Exists(origEn));
        Assert.Equal("ORIG_EN", File.ReadAllText(origEn));
        Assert.False(File.Exists(movedEn));
        // Conflicting original .ar.srt was NOT overwritten, and moved .ar.srt remains safely at destination
        Assert.Equal("NEW_FILE_AT_ORIGINAL_AR", File.ReadAllText(origAr));
        Assert.True(File.Exists(movedAr));
    }

    [Fact]
    public void Backward_compatible_dto_constructors_still_compile_with_two_arguments()
    {
        var plan = new FileOperationPlan(
            "op-1",
            OperationType.Rename,
            Path.Combine(_workspace, "a.mkv"),
            Path.Combine(_workspace, "b.mkv"),
            mediaFileId: 1);

        var orgPreview = new OrganizationPreview("prev-1", plan);
        var undoPreview = new UndoPreview("undo-1", plan);

        Assert.Null(orgPreview.SidecarSubtitles);
        Assert.Null(undoPreview.SidecarSubtitles);
    }

    private ImportService NewImportService() =>
        new(_factory, new NoMetadataProvider(), new TBDMovies.FileSystem.Discovery.MediaDiscoveryService());

    private IMediaFileRepository MediaFiles() => new PerCallMediaFileRepository(_factory);

    private IMovieRepository Movies() => new PerCallMovieRepository(_factory);

    private static ConfirmMovieImportCommand Command(string path) => new(
        path,
        new FileInfo(path).Length,
        new ParsedMedia(
            Path.GetFileName(path),
            MediaType.Movie,
            Path.GetFileNameWithoutExtension(path),
            2024,
            "1080p",
            null,
            "x265",
            Path.GetExtension(path)),
        DateTimeOffset.UtcNow);

    private static string WriteMedia(string directory, string fileName)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, fileName);
        File.WriteAllBytes(path, new byte[2048]);
        return path;
    }

    private static string WriteFile(string directory, string fileName, string content)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, fileName);
        File.WriteAllText(path, content);
        return path;
    }

    private sealed class NoMetadataProvider : IMetadataProvider
    {
        public string ProviderName => "none";

        public IReadOnlyList<MovieCandidate> Search(MovieSearchQuery query) => Array.Empty<MovieCandidate>();

        public MovieMetadata? GetMovie(string externalId) => null;
    }

    /// <summary>
    /// Cross-platform IFileOperationCoordinator backed by the real SQLite FileOperationStore and
    /// real filesystem moves so end-to-end OrganizationService + OperationHistoryService tests run
    /// identically on both Linux headless CI and Windows CI without P/Invoking kernel32.dll.
    /// </summary>
    private sealed class CrossPlatformFileOperationCoordinator(IFileOperationStore store) : IFileOperationCoordinator
    {
        private readonly IFileOperationStore _store = store;

        public (FileOperationPlan Plan, SourceIdentity SourceIdentity) Preview(
            OperationType operationType,
            string source,
            string destination,
            IReadOnlyList<string> approvedRoots,
            int? mediaFileId = null,
            string? reversesOperationId = null)
        {
            var identity = ReadIdentity(source);
            var plan = new FileOperationPlan(
                $"preview-{Guid.NewGuid():D}",
                operationType,
                Path.GetFullPath(source),
                Path.GetFullPath(destination),
                mediaFileId,
                reversesOperationId);
            return (plan, identity);
        }

        public (FileOperationPlan Plan, SourceIdentity SourceIdentity) Plan(
            OperationType operationType,
            string source,
            string destination,
            IReadOnlyList<string> approvedRoots,
            int? mediaFileId = null,
            string? reversesOperationId = null,
            SourceIdentity? expectedSourceIdentity = null)
        {
            var identity = ReadIdentity(source);
            if (expectedSourceIdentity is not null && expectedSourceIdentity != identity)
            {
                throw new InvalidOperationException("Source identity changed after preview.");
            }

            var plan = new FileOperationPlan(
                Guid.NewGuid().ToString("D"),
                operationType,
                Path.GetFullPath(source),
                Path.GetFullPath(destination),
                mediaFileId,
                reversesOperationId);
            _store.Create(plan, DateTimeOffset.UtcNow);
            _store.Transition(
                plan.OperationId,
                OperationState.Validated,
                new OperationUpdate(
                    SourceSize: identity.Size,
                    SourceMTimeNs: identity.MTimeNs,
                    SourceDev: identity.Dev,
                    SourceIno: identity.Ino));
            return (plan, identity);
        }

        public FileOperationRecord Execute(string operationId, IReadOnlyList<string> approvedRoots)
        {
            var record = _store.GetById(operationId) ?? throw new KeyNotFoundException(operationId);
            _store.Transition(record.Id, OperationState.Executing);
            File.Move(record.Source, record.Destination, overwrite: false);
            var destIdentity = ReadIdentity(record.Destination);
            _store.Transition(
                record.Id,
                OperationState.FsVerified,
                new OperationUpdate(
                    DestinationSize: destIdentity.Size,
                    DestinationMTimeNs: destIdentity.MTimeNs,
                    DestinationDev: destIdentity.Dev,
                    DestinationIno: destIdentity.Ino,
                    Strategy: "move"));
            return _store.CommitVerified(record.Id);
        }

        public RecoveryInspection InspectRecovery(string operationId, IReadOnlyList<string> approvedRoots) =>
            throw new NotSupportedException();

        public FileOperationRecord Recover(string operationId, IReadOnlyList<string> approvedRoots) =>
            throw new NotSupportedException();

        public IReadOnlyList<StaleTempFileInfo> DetectStaleTempFiles(IEnumerable<string> directoryRoots) =>
            Array.Empty<StaleTempFileInfo>();

        private static SourceIdentity ReadIdentity(string path)
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                throw new FileNotFoundException("Source file not found.", path);
            }

            return new SourceIdentity(info.Length, info.LastWriteTimeUtc.Ticks * 100L, 1UL, (ulong)Math.Abs(StringComparer.OrdinalIgnoreCase.GetHashCode(info.FullName)));
        }
    }
}
