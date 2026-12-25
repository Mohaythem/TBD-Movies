using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Personal;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class Wave3OfflineRootRemapTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"tbdmovies_remap_{Guid.NewGuid():N}");
    private readonly string _cs;
    private readonly LibraryRevisionTracker _tracker = new();
    private readonly DateTimeOffset _now = new(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);

    public Wave3OfflineRootRemapTests()
    {
        Directory.CreateDirectory(_dir);
        _cs = $"Data Source={Path.Combine(_dir, "library.db")}";
        new DatabaseMigrator(_cs).Migrate();
        Exec("PRAGMA foreign_keys = ON;");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private CatalogUnitOfWorkFactory CreateUowFactory() => new(_cs, tracker: _tracker);
    private SettingsRepository CreateSettingsRepo() => new(_cs);
    private PersonalLibraryRepository CreatePersonalRepo() => new(_cs, tracker: _tracker);

    [Fact]
    public void PreviewAndExecuteRemap_RelocatesFilesAtomically_PreservesIdsHistoryRatingsAndUpdatesMediaFolders()
    {
        var oldRoot = Path.Combine(_dir, "OfflineDrive");
        var newRoot = Path.Combine(_dir, "RelocatedDrive");
        var otherRoot = Path.Combine(_dir, "OnlineDrive");

        Directory.CreateDirectory(Path.Combine(newRoot, "Movies"));
        Directory.CreateDirectory(Path.Combine(newRoot, "TV", "Severance", "Season 1"));
        Directory.CreateDirectory(Path.Combine(otherRoot, "Movies"));

        var oldMoviePath = Path.Combine(oldRoot, "Movies", "Arrival (2016).mkv");
        var newMoviePath = Path.Combine(newRoot, "Movies", "Arrival (2016).mkv");
        var oldEpPath = Path.Combine(oldRoot, "TV", "Severance", "Season 1", "S01E01.mkv");
        var newEpPath = Path.Combine(newRoot, "TV", "Severance", "Season 1", "S01E01.mkv");
        var otherMoviePath = Path.Combine(otherRoot, "Movies", "Dune (2021).mkv");

        File.WriteAllBytes(newMoviePath, new byte[1024]);
        File.WriteAllBytes(newEpPath, new byte[2048]);
        File.WriteAllBytes(otherMoviePath, new byte[512]);

        var uowFactory = CreateUowFactory();
        var settings = CreateSettingsRepo();
        var personal = CreatePersonalRepo();

        int movieFileId;
        int epFileId;
        int otherFileId;
        int movieId = 10;
        int otherMovieId = 11;
        int episodeId = 1001;

        SeedMovie(movieId, "Arrival", 2016);
        SeedMovie(otherMovieId, "Dune", 2021);
        SeedShowAndEpisode(20, 200, episodeId, "Severance", 2022, 1, 1, "Good News About Hell");

        using (var uow = uowFactory.Begin())
        {
            var mf1 = uow.MediaFiles.Add(
                new VerifiedMediaFileFacts(oldMoviePath, 1024, ".mkv", "1080p", "H264", "BluRay", _now),
                movieId);
            uow.MediaFiles.MarkMissing(mf1.Id, _now);
            movieFileId = mf1.Id;

            // Leave episode file as PRESENT (simulates offline drive where status was never downgraded to MISSING).
            var mf2 = uow.MediaFiles.Add(
                new VerifiedMediaFileFacts(oldEpPath, 2048, ".mkv", "2160p", "HEVC", "WEB-DL", _now),
                movieId: null);
            epFileId = mf2.Id;

            var mf3 = uow.MediaFiles.Add(
                new VerifiedMediaFileFacts(otherMoviePath, 512, ".mkv", "1080p", "H264", "WEB-DL", _now),
                otherMovieId);
            otherFileId = mf3.Id;

            uow.TvEpisodes.LinkMediaFile(episodeId, epFileId, _now);
            uow.Commit();
        }

        // Attach watch history and personal preference to prove they survive remap intact.
        personal.AddWatchEvent(movieId, _now.AddDays(-3), _now);
        personal.SetPreference(movieId, PersonalPreference.Liked, _now);
        personal.AddEpisodeWatchEvent(episodeId, _now.AddDays(-1), _now);

        // Configure ui_media_folders with exact oldRoot, subfolder under oldRoot, and unrelated online root.
        var initialFolders = new[]
        {
            new MediaFolderEntry(oldRoot, MediaFolderKind.Mixed, Enabled: true),
            new MediaFolderEntry(Path.Combine(oldRoot, "Movies"), MediaFolderKind.Movies, Enabled: false),
            new MediaFolderEntry(otherRoot, MediaFolderKind.Movies, Enabled: true),
        };
        settings.Set(
            OfflineRootRemapService.MediaFoldersSettingKey,
            MediaFolderConfigCodec.Serialize(initialFolders),
            _now);

        var revBefore = _tracker.CatalogRevision;
        var preview = OfflineRootRemapService.PreviewRemap(oldRoot, newRoot, uowFactory);

        Assert.Equal(2, preview.TotalUnderOldRoot);
        Assert.Equal(2, preview.MatchedCount);
        Assert.Equal(0, preview.UnmatchedCount);
        Assert.Equal(0, preview.ConflictCount);
        Assert.Equal(2, preview.SamplePairs.Count);
        Assert.DoesNotContain(preview.MatchedItems, item => item.MediaFileId == otherFileId);

        var result = OfflineRootRemapService.ExecuteRemap(preview, uowFactory, settings, () => _now.AddMinutes(5));

        Assert.Equal(2, result.RemappedCount);
        Assert.Equal(2, result.UpdatedFolderConfigCount);
        Assert.Contains(movieFileId, result.RemappedMediaFileIds);
        Assert.Contains(epFileId, result.RemappedMediaFileIds);
        Assert.True(_tracker.CatalogRevision > revBefore);

        using (var uow = uowFactory.BeginReadOnly())
        {
            var remappedMovie = uow.MediaFiles.GetById(movieFileId)!;
            Assert.Equal(movieFileId, remappedMovie.Id);
            Assert.Equal(movieId, remappedMovie.MovieId);
            Assert.Equal(Path.GetFullPath(newMoviePath), remappedMovie.CurrentPath);
            Assert.Equal(MediaFileStatus.Present, remappedMovie.Status);
            Assert.Equal("1080p", remappedMovie.Resolution);
            Assert.Equal("H264", remappedMovie.Codec);

            var remappedEp = uow.MediaFiles.GetById(epFileId)!;
            Assert.Equal(epFileId, remappedEp.Id);
            Assert.Equal(Path.GetFullPath(newEpPath), remappedEp.CurrentPath);
            Assert.Equal(MediaFileStatus.Present, remappedEp.Status);

            var untouchedOther = uow.MediaFiles.GetById(otherFileId)!;
            Assert.Equal(Path.GetFullPath(otherMoviePath), untouchedOther.CurrentPath);

            var linkedEpisode = uow.TvEpisodes.GetEpisodeIdForMediaFile(epFileId);
            Assert.Equal(episodeId, linkedEpisode);
        }

        // Watch history and personal preference remain intact.
        Assert.Equal(PersonalPreference.Liked, personal.GetState(movieId).Preference);
        Assert.Single(personal.GetWatchEvents(movieId));

        // ui_media_folders updated accurately, preserving Kind and Enabled.
        var updatedFolders = MediaFolderConfigCodec.Parse(settings.Get(OfflineRootRemapService.MediaFoldersSettingKey));
        Assert.Equal(3, updatedFolders.Count);
        Assert.Contains(updatedFolders, f =>
            string.Equals(f.Path, Path.GetFullPath(newRoot), StringComparison.OrdinalIgnoreCase)
            && f.Kind == MediaFolderKind.Mixed
            && f.Enabled);
        Assert.Contains(updatedFolders, f =>
            string.Equals(f.Path, Path.Combine(Path.GetFullPath(newRoot), "Movies"), StringComparison.OrdinalIgnoreCase)
            && f.Kind == MediaFolderKind.Movies
            && !f.Enabled);
        Assert.Contains(updatedFolders, f =>
            string.Equals(f.Path, otherRoot, StringComparison.OrdinalIgnoreCase)
            && f.Kind == MediaFolderKind.Movies
            && f.Enabled);
    }

    [Fact]
    public void PreviewRemap_RejectsSizeMismatch_MissingDestination_OwnershipConflict_AndZeroSize()
    {
        var oldRoot = Path.Combine(_dir, "OldDisk");
        var newRoot = Path.Combine(_dir, "NewDisk");
        Directory.CreateDirectory(newRoot);

        var matchPath = Path.Combine(newRoot, "ExactMatch.mkv");
        var zeroSizePath = Path.Combine(newRoot, "ZeroSizeRecorded.mkv");
        var wrongSizePath = Path.Combine(newRoot, "WrongSize.mkv");
        var conflictPath = Path.Combine(newRoot, "AlreadyOwned.mkv");

        File.WriteAllBytes(matchPath, new byte[400]);
        File.WriteAllBytes(zeroSizePath, new byte[777]);
        File.WriteAllBytes(wrongSizePath, new byte[999]);
        File.WriteAllBytes(conflictPath, new byte[300]);

        var uowFactory = CreateUowFactory();
        using (var uow = uowFactory.Begin())
        {
            uow.MediaFiles.Add(new VerifiedMediaFileFacts(Path.Combine(oldRoot, "ExactMatch.mkv"), 400, ".mkv", null, null, null, _now));
            uow.MediaFiles.Add(new VerifiedMediaFileFacts(Path.Combine(oldRoot, "ZeroSizeRecorded.mkv"), 0, ".mkv", null, null, null, _now));
            uow.MediaFiles.Add(new VerifiedMediaFileFacts(Path.Combine(oldRoot, "WrongSize.mkv"), 500, ".mkv", null, null, null, _now));
            uow.MediaFiles.Add(new VerifiedMediaFileFacts(Path.Combine(oldRoot, "NotOnNewDisk.mkv"), 250, ".mkv", null, null, null, _now));
            uow.MediaFiles.Add(new VerifiedMediaFileFacts(Path.Combine(oldRoot, "AlreadyOwned.mkv"), 300, ".mkv", null, null, null, _now));

            // Another MediaFile already owns conflictPath on NewDisk.
            uow.MediaFiles.Add(new VerifiedMediaFileFacts(conflictPath, 300, ".mkv", null, null, null, _now));
            uow.Commit();
        }

        var preview = OfflineRootRemapService.PreviewRemap(oldRoot, newRoot, uowFactory);

        Assert.Equal(5, preview.TotalUnderOldRoot);
        Assert.Equal(1, preview.MatchedCount);
        // D5 (2026-12-24): recorded size 0/unknown is not identity evidence, so
        // ZeroSizeRecorded is unmatched too (was previously allowed).
        Assert.Equal(3, preview.UnmatchedCount); // ZeroSizeRecorded + WrongSize + NotOnNewDisk
        Assert.Equal(1, preview.ConflictCount);  // AlreadyOwned
        Assert.Contains(preview.MatchedItems, i => i.NewPath.EndsWith("ExactMatch.mkv", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(preview.MatchedItems, i => i.NewPath.EndsWith("ZeroSizeRecorded.mkv", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void PreviewRemap_RejectsSymlinksAndReparsePoints()
    {
        var oldRoot = Path.Combine(_dir, "OldSymlinkRoot");
        var newRoot = Path.Combine(_dir, "NewSymlinkRoot");
        var outsideDir = Path.Combine(_dir, "Outside");
        var linkedDirTarget = Path.Combine(_dir, "OutsideSub");
        Directory.CreateDirectory(newRoot);
        Directory.CreateDirectory(outsideDir);
        Directory.CreateDirectory(linkedDirTarget);

        var outsideFile = Path.Combine(outsideDir, "RealFile.mkv");
        File.WriteAllBytes(outsideFile, new byte[128]);
        var symlinkFile = Path.Combine(newRoot, "LinkedFile.mkv");
        File.CreateSymbolicLink(symlinkFile, outsideFile);

        var outsideNestedFile = Path.Combine(linkedDirTarget, "Nested.mkv");
        File.WriteAllBytes(outsideNestedFile, new byte[128]);
        var symlinkSubDir = Path.Combine(newRoot, "SubLink");
        Directory.CreateSymbolicLink(symlinkSubDir, linkedDirTarget);

        var symlinkNewRoot = Path.Combine(_dir, "RootIsSymlink");
        Directory.CreateSymbolicLink(symlinkNewRoot, newRoot);

        var uowFactory = CreateUowFactory();
        using (var uow = uowFactory.Begin())
        {
            uow.MediaFiles.Add(new VerifiedMediaFileFacts(Path.Combine(oldRoot, "LinkedFile.mkv"), 128, ".mkv", null, null, null, _now));
            uow.MediaFiles.Add(new VerifiedMediaFileFacts(Path.Combine(oldRoot, "SubLink", "Nested.mkv"), 128, ".mkv", null, null, null, _now));
            uow.Commit();
        }

        var preview = OfflineRootRemapService.PreviewRemap(oldRoot, newRoot, uowFactory);
        Assert.Equal(2, preview.TotalUnderOldRoot);
        Assert.Equal(0, preview.MatchedCount);
        Assert.Equal(2, preview.UnmatchedCount);

        Assert.Throws<InvalidOperationException>(() =>
            OfflineRootRemapService.PreviewRemap(oldRoot, symlinkNewRoot, uowFactory));
    }

    [Fact]
    public void LexicalPrefixMatching_HandlesWindowsDriveLettersUncSlashesBoundariesAndTraversal()
    {
        // Bare Windows drive root (case-insensitive)
        Assert.True(OfflineRootRemapService.TryExtractRelativeSegments(
            @"D:\Movies\SciFi\Arrival.mkv", @"d:\", out var segs1, out var unsafe1));
        Assert.False(unsafe1);
        Assert.Equal(new[] { "Movies", "SciFi", "Arrival.mkv" }, segs1);

        // Mixed forward/back slashes
        Assert.True(OfflineRootRemapService.TryExtractRelativeSegments(
            "D:/Movies/Arrival.mkv", @"D:\Movies\", out var segs2, out var unsafe2));
        Assert.False(unsafe2);
        Assert.Equal(new[] { "Arrival.mkv" }, segs2);

        // Prefix boundary: D:\Movies must NOT match D:\Movies2\Film.mkv
        Assert.False(OfflineRootRemapService.TryExtractRelativeSegments(
            @"D:\Movies2\Film.mkv", @"D:\Movies", out _, out _));

        // UNC share root + boundary safety
        Assert.True(OfflineRootRemapService.TryExtractRelativeSegments(
            @"\\nas\media\Shows\S01E01.mkv", @"\\NAS\Media\", out var segs3, out var unsafe3));
        Assert.False(unsafe3);
        Assert.Equal(new[] { "Shows", "S01E01.mkv" }, segs3);
        Assert.False(OfflineRootRemapService.TryExtractRelativeSegments(
            @"\\nas\media2\Shows\S01E01.mkv", @"\\NAS\Media", out _, out _));

        // Path traversal rejected
        Assert.True(OfflineRootRemapService.TryExtractRelativeSegments(
            @"D:\Movies\..\Secret\Film.mkv", @"D:\Movies", out _, out var unsafe4));
        Assert.True(unsafe4);

        // Directory remapping for ui_media_folders
        Assert.True(OfflineRootRemapService.TryRemapDirectoryPath(
            @"D:\Movies", @"d:\", @"E:\", out var remappedDir));
        Assert.Equal(Path.Combine(@"E:\", "Movies"), remappedDir);
    }

    [Fact]
    public void ExecuteRemap_RollsBackAtomicallyIfAnyRecordChangesBeforeExecution()
    {
        var oldRoot = Path.Combine(_dir, "AtomicOld");
        var newRoot = Path.Combine(_dir, "AtomicNew");
        Directory.CreateDirectory(newRoot);

        var file1New = Path.Combine(newRoot, "One.mkv");
        var file2New = Path.Combine(newRoot, "Two.mkv");
        File.WriteAllBytes(file1New, new byte[100]);
        File.WriteAllBytes(file2New, new byte[200]);

        var uowFactory = CreateUowFactory();
        var settings = CreateSettingsRepo();
        int id1;
        int id2;
        var file1Old = Path.Combine(oldRoot, "One.mkv");
        var file2Old = Path.Combine(oldRoot, "Two.mkv");

        using (var uow = uowFactory.Begin())
        {
            id1 = uow.MediaFiles.Add(new VerifiedMediaFileFacts(file1Old, 100, ".mkv", null, null, null, _now)).Id;
            id2 = uow.MediaFiles.Add(new VerifiedMediaFileFacts(file2Old, 200, ".mkv", null, null, null, _now)).Id;
            uow.Commit();
        }

        settings.Set(
            OfflineRootRemapService.MediaFoldersSettingKey,
            MediaFolderConfigCodec.Serialize([new MediaFolderEntry(oldRoot, MediaFolderKind.Movies, true)]),
            _now);

        var preview = OfflineRootRemapService.PreviewRemap(oldRoot, newRoot, uowFactory);
        Assert.Equal(2, preview.MatchedCount);

        // Mutate file 2's path in DB after preview was taken so ExecuteRemap fails mid-transaction.
        var driftedPath = Path.Combine(_dir, "Drifted", "Two.mkv");
        using (var uow = uowFactory.Begin())
        {
            uow.MediaFiles.MarkMissing(id2, _now);
            uow.MediaFiles.Relink(id2, file2Old, new VerifiedMediaFileFacts(driftedPath, 200, ".mkv", null, null, null, _now));
            uow.Commit();
        }

        Assert.Throws<InvalidOperationException>(() =>
            OfflineRootRemapService.ExecuteRemap(preview, uowFactory, settings, () => _now));

        // File 1 must have been rolled back to its original path, and ui_media_folders must remain unchanged.
        using (var uow = uowFactory.BeginReadOnly())
        {
            Assert.Equal(Path.GetFullPath(file1Old), uow.MediaFiles.GetById(id1)!.CurrentPath);
        }

        var folders = MediaFolderConfigCodec.Parse(settings.Get(OfflineRootRemapService.MediaFoldersSettingKey));
        Assert.Single(folders);
        Assert.Equal(oldRoot, folders[0].Path);
    }

    private void SeedMovie(int id, string title, int year)
    {
        Exec("""
            INSERT INTO movies (
                id, provider, external_id, title, original_title, year, overview,
                date_added, created_at, updated_at, metadata_status
            ) VALUES (
                $id, 'tmdb', $ext, $title, $title, $year, '',
                $now, $now, $now, 'READY'
            );
            """,
            ("$id", id),
            ("$ext", id.ToString(CultureInfo.InvariantCulture)),
            ("$title", title),
            ("$year", year),
            ("$now", _now.ToString("O", CultureInfo.InvariantCulture)));
    }

    private void SeedShowAndEpisode(
        int showId,
        int seasonId,
        int episodeId,
        string showTitle,
        int year,
        int seasonNumber,
        int episodeNumber,
        string episodeTitle)
    {
        Exec("""
            INSERT INTO tv_shows (
                id, provider, external_id, title, sort_title, year, overview,
                date_added, created_at, updated_at, metadata_status
            ) VALUES (
                $id, 'tmdb', $ext, $title, $title, $year, '',
                $now, $now, $now, 'READY'
            );
            """,
            ("$id", showId),
            ("$ext", showId.ToString(CultureInfo.InvariantCulture)),
            ("$title", showTitle),
            ("$year", year),
            ("$now", _now.ToString("O", CultureInfo.InvariantCulture)));

        Exec("""
            INSERT INTO tv_seasons (id, show_id, season_number, title, overview, created_at, updated_at)
            VALUES ($id, $showId, $num, $title, '', $now, $now);
            """,
            ("$id", seasonId),
            ("$showId", showId),
            ("$num", seasonNumber),
            ("$title", string.Create(CultureInfo.InvariantCulture, $"Season {seasonNumber}")),
            ("$now", _now.ToString("O", CultureInfo.InvariantCulture)));

        Exec("""
            INSERT INTO tv_episodes (id, season_id, episode_number, title, overview, created_at, updated_at)
            VALUES ($id, $seasonId, $num, $title, '', $now, $now);
            """,
            ("$id", episodeId),
            ("$seasonId", seasonId),
            ("$num", episodeNumber),
            ("$title", episodeTitle),
            ("$now", _now.ToString("O", CultureInfo.InvariantCulture)));
    }

    private void Exec(string sql, params (string Name, object Value)[] parameters)
    {
        using var conn = new SqliteConnection(_cs);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value);
        }
        cmd.ExecuteNonQuery();
    }
}
