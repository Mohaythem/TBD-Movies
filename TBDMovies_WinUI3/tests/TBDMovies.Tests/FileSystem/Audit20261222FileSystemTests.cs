using TBDMovies.Domain.Core.Operations;
using TBDMovies.Domain.Media.Parser;
using TBDMovies.FileSystem.Discovery;
using TBDMovies.FileSystem.Engine;
using TBDMovies.FileSystem.Operations;
using TBDMovies.FileSystem.Safety;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Microsoft.Data.Sqlite;
using Xunit;

namespace TBDMovies.Tests.FileSystem;

/// <summary>
/// 2026-12-22 audit slice A: SafeTransferEngine identity binding (copy/verify through held
/// handles, destination pinned between Prepare and Finalize), identity-gated cleanup, temp-name
/// sanitization, recovery-inspection failure handling, and Arabic-Indic digit parsing.
/// </summary>
public sealed class Audit20261222FileSystemTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), $"tbdmovies_audit20261222_{Guid.NewGuid():N}");
    private readonly string _connectionString;

    public Audit20261222FileSystemTests()
    {
        Directory.CreateDirectory(_directory);
        _connectionString = $"Data Source={Path.Combine(_directory, "journal.db")}";
        new DatabaseMigrator(_connectionString).Migrate();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    [Fact]
    public void ForcedCopy_DestinationIsPinnedBetweenPrepareAndFinalize()
    {
        var source = Create("source.mkv", "hello world");
        var destination = Path.Combine(_directory, "destination.mkv");
        var expected = WindowsNative.Identity(source);
        using var engine = new SafeTransferEngine(forceCopy: true);

        var prepared = engine.Prepare(source, destination, expected, "op-pin-test");
        try
        {
            // The held destination handle (share-read only) must refuse delete/rename, so the
            // verified copy cannot be swapped out before the source is removed.
            var deleteError = Record.Exception(() => File.Delete(destination));
            Assert.True(
                deleteError is IOException or UnauthorizedAccessException,
                $"Expected a sharing violation deleting the pinned destination, got: {deleteError}");
            var moveError = Record.Exception(
                () => File.Move(destination, Path.Combine(_directory, "moved.mkv")));
            Assert.True(
                moveError is IOException or UnauthorizedAccessException,
                $"Expected a sharing violation moving the pinned destination, got: {moveError}");
            Assert.Equal("hello world", File.ReadAllText(destination));
        }
        finally
        {
            engine.FinalizeSourceRemoval(source, destination, expected, prepared, "op-pin-test");
        }

        Assert.False(File.Exists(source));
        Assert.Equal("hello world", File.ReadAllText(destination));
    }

    [Fact]
    public void ForcedCopy_OperationIdCannotEscapeIntoTempPath()
    {
        var source = Create("source.mkv", "hello world");
        var destination = Path.Combine(_directory, "destination.mkv");
        var expected = WindowsNative.Identity(source);
        using var engine = new SafeTransferEngine(forceCopy: true);

        // A crafted journal operation ID must not place the temp file outside the destination
        // directory or into an alternate data stream.
        var prepared = engine.Prepare(source, destination, expected, @"..\..\evil:ads");
        engine.FinalizeSourceRemoval(source, destination, expected, prepared, @"..\..\evil:ads");

        Assert.False(File.Exists(source));
        Assert.Equal("hello world", File.ReadAllText(destination));
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Fact]
    public void HardlinkTransfer_StillCommitsWithDestinationHold()
    {
        var source = Create("source.mkv", "hello world");
        var destination = Path.Combine(_directory, "destination.mkv");
        var expected = WindowsNative.Identity(source);
        using var engine = new SafeTransferEngine(forceCopy: false);

        var prepared = engine.Prepare(source, destination, expected, "op-hardlink-test");
        engine.FinalizeSourceRemoval(source, destination, expected, prepared, "op-hardlink-test");

        Assert.False(File.Exists(source));
        Assert.Equal("hello world", File.ReadAllText(destination));
    }

    [Fact]
    public void InspectRecovery_MalformedJournalHashIsUnsafeDestinationNotThrow()
    {
        var source = Create("source.mkv", "source");
        var destination = Path.Combine(_directory, "destination.mkv");
        using var store = new FileOperationStore(_connectionString);
        using var coordinator = new FileOperationCoordinator(store);
        var plan = coordinator.Plan(OperationType.Move, source, destination, [_directory]).Plan;
        store.Transition(plan.OperationId, OperationState.Executing);
        File.Move(source, destination);
        var identity = PathPolicy.Identity(destination);
        store.Transition(
            plan.OperationId,
            OperationState.FsVerified,
            new OperationUpdate(
                DestinationSize: identity.Size,
                DestinationMTimeNs: identity.MTimeNs,
                DestinationDev: identity.Dev,
                DestinationIno: identity.Ino,
                DestinationSha256: "not-valid-hex!",
                Strategy: "copy-sha256-flush-finalize-unlink"));

        var inspection = coordinator.InspectRecovery(plan.OperationId, [_directory]);

        Assert.Equal(RecoverySituation.DestinationUnsafeOrChanged, inspection.Situation);
        Assert.False(inspection.CanReconcile);
        Assert.Equal("source", File.ReadAllText(destination));
    }

    [Fact]
    public void Discovery_ArabicIndicYearDoesNotCrashScan()
    {
        var item = DiscoverOne("Movie 20\u0662\u0664.mkv");

        Assert.Equal(MediaType.Movie, item.ParsedMedia!.MediaType);
        Assert.Equal(2024, item.ParsedMedia.Year);
    }

    [Fact]
    public void Discovery_ArabicIndicEpisodeMarkerParses()
    {
        var item = DiscoverOne("Show S\u0660\u0661E\u0660\u0662.mkv");

        Assert.Equal(MediaType.TvEpisode, item.ParsedMedia!.MediaType);
        Assert.Equal(1, item.ParsedMedia.SeasonNumber);
        Assert.Equal(2, item.ParsedMedia.EpisodeNumber);
    }

    private string Create(string name, string content)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path, content);
        return path;
    }

    private TBDMovies.Domain.Media.Discovery.DiscoveredMedia DiscoverOne(string fileName)
    {
        var directory = Path.Combine(_directory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, fileName), "payload");
        return new MediaDiscoveryService().Discover(directory, recursive: false).Single();
    }
}
