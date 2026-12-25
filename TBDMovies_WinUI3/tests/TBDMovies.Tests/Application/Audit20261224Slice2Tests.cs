using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Xunit;

namespace TBDMovies.Tests.Application;

/// <summary>
/// 2026-12-24 audit slice D fixes D3-D6 (+D9): sidecar ledger corruption,
/// verified sidecar moves, zero-size remap rejection, partial-remap folder config.
/// </summary>
public sealed class Audit20261224Slice2Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"tbdmovies_slice2_{Guid.NewGuid():N}");
    private readonly string _cs;
    private readonly DateTimeOffset _now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

    public Audit20261224Slice2Tests()
    {
        Directory.CreateDirectory(_dir);
        _cs = $"Data Source={Path.Combine(_dir, "library.db")}";
        new DatabaseMigrator(_cs).Migrate();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private CatalogUnitOfWorkFactory CreateUowFactory() => new(_cs);

    // ---- D3: corrupt ledger is preserved, never silently overwritten ----

    [Fact]
    public void D3_CorruptLedger_IsPreservedAside_AndNewEntryRecorded()
    {
        var ledgerDir = Path.Combine(_dir, "ledger");
        Directory.CreateDirectory(ledgerDir);
        var ledgerPath = Path.Combine(ledgerDir, "sidecar-subtitle-ledger.json");
        const string garbage = "{ this is not json ]]]";
        File.WriteAllText(ledgerPath, garbage);

        var move = new SidecarSubtitleMove(
            Path.Combine(_dir, "a", "Movie.srt"),
            Path.Combine(_dir, "b", "Movie.srt"));
        SidecarOperationLedger.RecordMoves(ledgerDir, "op-1", [move]);

        var preserved = Directory.GetFiles(ledgerDir, "sidecar-subtitle-ledger.corrupt-*.json");
        Assert.Single(preserved);
        Assert.Equal(garbage, File.ReadAllText(preserved[0]));

        var recorded = SidecarOperationLedger.GetMoves(ledgerDir, "op-1");
        Assert.Single(recorded);
        Assert.Equal(move.SourcePath, recorded[0].SourcePath);
        Assert.Equal(move.DestinationPath, recorded[0].DestinationPath);
    }

    [Fact]
    public void D3_ValidLedger_AccumulatesWithoutCorruptCopy()
    {
        var ledgerDir = Path.Combine(_dir, "ledger-valid");
        Directory.CreateDirectory(ledgerDir);

        SidecarOperationLedger.RecordMoves(ledgerDir, "op-1",
            [new SidecarSubtitleMove(Path.Combine(_dir, "a.srt"), Path.Combine(_dir, "b.srt"))]);
        SidecarOperationLedger.RecordMoves(ledgerDir, "op-2",
            [new SidecarSubtitleMove(Path.Combine(_dir, "c.srt"), Path.Combine(_dir, "d.srt"))]);

        Assert.Empty(Directory.GetFiles(ledgerDir, "sidecar-subtitle-ledger.corrupt-*.json"));
        Assert.Single(SidecarOperationLedger.GetMoves(ledgerDir, "op-1"));
        Assert.Single(SidecarOperationLedger.GetMoves(ledgerDir, "op-2"));
    }

    // ---- D4: verified sidecar move, no truncated/pre-existing destination harm ----

    [Fact]
    public void D4_ExecuteSidecarMoves_VerifiedCopy_SourceRemoved_NoTempLeft()
    {
        var sourceDir = Path.Combine(_dir, "src");
        var destDir = Path.Combine(_dir, "dst");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(destDir);
        var source = Path.Combine(sourceDir, "Movie.en.srt");
        var dest = Path.Combine(destDir, "Movie.en.srt");
        var content = new string('x', 200_000) + "END";
        File.WriteAllText(source, content);

        var moved = SidecarSubtitlePlanner.ExecuteSidecarMoves(
            [new SidecarSubtitleMove(source, dest)], [_dir]);

        Assert.Single(moved);
        Assert.False(File.Exists(source));
        Assert.Equal(content, File.ReadAllText(dest));
        Assert.Empty(Directory.GetFiles(destDir, "*.tbdmovies-partial-*"));
    }

    [Fact]
    public void D4_ExecuteSidecarMoves_PreExistingDestination_NeverTouched_SourceKept()
    {
        var sourceDir = Path.Combine(_dir, "src2");
        var destDir = Path.Combine(_dir, "dst2");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(destDir);
        var source = Path.Combine(sourceDir, "Movie.srt");
        var dest = Path.Combine(destDir, "Movie.srt");
        File.WriteAllText(source, "new subtitle");
        File.WriteAllText(dest, "pre-existing user file");

        var moved = SidecarSubtitlePlanner.ExecuteSidecarMoves(
            [new SidecarSubtitleMove(source, dest)], [_dir]);

        Assert.Empty(moved);
        Assert.Equal("new subtitle", File.ReadAllText(source));
        Assert.Equal("pre-existing user file", File.ReadAllText(dest));
        Assert.Empty(Directory.GetFiles(destDir, "*.tbdmovies-partial-*"));
    }

    // ---- D9: dotted sidecar belonging to another video is not stolen ----

    [Fact]
    public void D9_PlanSidecarMoves_DoesNotStealOtherVideosDottedSidecar()
    {
        var sourceDir = Path.Combine(_dir, "movies");
        var destDir = Path.Combine(_dir, "moved");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(destDir);
        File.WriteAllText(Path.Combine(sourceDir, "Movie.mkv"), "video");
        File.WriteAllText(Path.Combine(sourceDir, "Movie.en.mkv"), "other video");
        File.WriteAllText(Path.Combine(sourceDir, "Movie.srt"), "mine");
        File.WriteAllText(Path.Combine(sourceDir, "Movie.en.srt"), "other's");
        File.WriteAllText(Path.Combine(sourceDir, "Movie.en.forced.srt"), "other's forced");

        var planned = SidecarSubtitlePlanner.PlanSidecarMoves(
            Path.Combine(sourceDir, "Movie.mkv"),
            Path.Combine(destDir, "Movie.mkv"),
            [_dir]);

        Assert.Single(planned);
        Assert.EndsWith("Movie.srt", planned[0].SourcePath, StringComparison.OrdinalIgnoreCase);
    }

    // ---- D5: zero/unknown recorded size is unmatched ----

    [Fact]
    public void D5_PreviewRemap_ZeroRecordedSize_IsUnmatchedNotMatched()
    {
        var oldRoot = Path.Combine(_dir, "OldDisk");
        var newRoot = Path.Combine(_dir, "NewDisk");
        Directory.CreateDirectory(newRoot);
        File.WriteAllBytes(Path.Combine(newRoot, "Known.mkv"), new byte[400]);
        File.WriteAllBytes(Path.Combine(newRoot, "UnknownSize.mkv"), new byte[777]);

        var uowFactory = CreateUowFactory();
        using (var uow = uowFactory.Begin())
        {
            uow.MediaFiles.Add(new VerifiedMediaFileFacts(
                Path.Combine(oldRoot, "Known.mkv"), 400, ".mkv", null, null, null, _now));
            uow.MediaFiles.Add(new VerifiedMediaFileFacts(
                Path.Combine(oldRoot, "UnknownSize.mkv"), 0, ".mkv", null, null, null, _now));
            uow.Commit();
        }

        var preview = OfflineRootRemapService.PreviewRemap(oldRoot, newRoot, uowFactory);

        Assert.Equal(1, preview.MatchedCount);
        Assert.Equal(1, preview.UnmatchedCount);
        Assert.DoesNotContain(preview.MatchedItems,
            i => i.NewPath.EndsWith("UnknownSize.mkv", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(preview.UnremappedOldPaths,
            p => p.EndsWith("UnknownSize.mkv", StringComparison.OrdinalIgnoreCase));
    }

    // ---- D6: partial remap keeps blocked folder entries on the old root ----

    [Fact]
    public void D6_PartialRemap_KeepsFolderEntryCoveringUnmatched_MovesFullyMatchedEntry()
    {
        var oldRoot = Path.Combine(_dir, "OfflineDrive");
        var newRoot = Path.Combine(_dir, "RelocatedDrive");
        Directory.CreateDirectory(Path.Combine(newRoot, "Movies"));
        File.WriteAllBytes(Path.Combine(newRoot, "Movies", "Arrival.mkv"), new byte[1024]);
        // TV/Show.mkv deliberately absent on the new root -> unmatched.

        var uowFactory = CreateUowFactory();
        using (var uow = uowFactory.Begin())
        {
            uow.MediaFiles.Add(new VerifiedMediaFileFacts(
                Path.Combine(oldRoot, "Movies", "Arrival.mkv"), 1024, ".mkv", null, null, null, _now));
            uow.MediaFiles.Add(new VerifiedMediaFileFacts(
                Path.Combine(oldRoot, "TV", "Show.mkv"), 2048, ".mkv", null, null, null, _now));
            uow.Commit();
        }

        var settings = new FakeSettingsRepository();
        settings.Seed(
            OfflineRootRemapService.MediaFoldersSettingKey,
            MediaFolderConfigCodec.Serialize(
            [
                new MediaFolderEntry(oldRoot, MediaFolderKind.Mixed, Enabled: true),
                new MediaFolderEntry(Path.Combine(oldRoot, "Movies"), MediaFolderKind.Movies, Enabled: true),
            ]));

        var preview = OfflineRootRemapService.PreviewRemap(oldRoot, newRoot, uowFactory);
        Assert.Equal(1, preview.MatchedCount);
        Assert.Equal(1, preview.UnmatchedCount);

        var result = OfflineRootRemapService.ExecuteRemap(preview, uowFactory, settings, () => _now);

        Assert.Equal(1, result.RemappedCount);
        Assert.Equal(1, result.UpdatedFolderConfigCount); // only Movies entry moved
        Assert.NotNull(result.Warning);

        var folders = MediaFolderConfigCodec.Parse(settings.Get(OfflineRootRemapService.MediaFoldersSettingKey));
        Assert.Contains(folders, f => string.Equals(f.Path, oldRoot, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(folders, f => string.Equals(
            f.Path, Path.Combine(Path.GetFullPath(newRoot), "Movies"), StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void D6_SettingsWriteFailureAfterCatalogCommit_ReportsPartialSuccessNotThrow()
    {
        var oldRoot = Path.Combine(_dir, "OldDisk2");
        var newRoot = Path.Combine(_dir, "NewDisk2");
        Directory.CreateDirectory(newRoot);
        var newPath = Path.Combine(newRoot, "Arrival.mkv");
        File.WriteAllBytes(newPath, new byte[512]);

        var uowFactory = CreateUowFactory();
        int fileId;
        using (var uow = uowFactory.Begin())
        {
            fileId = uow.MediaFiles.Add(new VerifiedMediaFileFacts(
                Path.Combine(oldRoot, "Arrival.mkv"), 512, ".mkv", null, null, null, _now)).Id;
            uow.Commit();
        }

        var settings = new FakeSettingsRepository { ThrowOnSet = true };
        settings.Seed(
            OfflineRootRemapService.MediaFoldersSettingKey,
            MediaFolderConfigCodec.Serialize(
                [new MediaFolderEntry(oldRoot, MediaFolderKind.Movies, Enabled: true)]));

        var preview = OfflineRootRemapService.PreviewRemap(oldRoot, newRoot, uowFactory);
        var result = OfflineRootRemapService.ExecuteRemap(preview, uowFactory, settings, () => _now);

        Assert.Equal(1, result.RemappedCount);
        Assert.Equal(0, result.UpdatedFolderConfigCount);
        Assert.NotNull(result.Warning);
        Assert.Contains("failed", result.Warning, StringComparison.OrdinalIgnoreCase);

        using var read = uowFactory.BeginReadOnly();
        Assert.Equal(Path.GetFullPath(newPath), read.MediaFiles.GetById(fileId)!.CurrentPath);
    }

    private sealed class FakeSettingsRepository : ISettingsRepository
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

        public bool ThrowOnSet { get; init; }

        public void Seed(string key, string value) => _values[key] = value;

        public string? Get(string key) => _values.TryGetValue(key, out var value) ? value : null;

        public void Set(string key, string value, DateTimeOffset updatedAt)
        {
            if (ThrowOnSet)
            {
                throw new InvalidOperationException("settings store unavailable");
            }

            _values[key] = value;
        }

        public void Delete(string key) => _values.Remove(key);
    }
}
