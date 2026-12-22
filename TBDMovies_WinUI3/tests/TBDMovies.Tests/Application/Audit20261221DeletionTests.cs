using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using TBDMovies.Application.Dto;
using TBDMovies.Application.External;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Library.Availability;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.FileSystem.Safety;
using Xunit;

namespace TBDMovies.Tests.Application;

/// <summary>
/// Deletion-path fixes from the 2026-12-21 audit (slice A): full-hash confirmation of
/// sampled-hash duplicate groups, SmartCleanup extension allowlist and orphan-subtitle
/// false positives, reconciliation prune gating on storage availability, and Recycle
/// Bin shell-path canonicalization.
/// </summary>
public sealed class Audit20261221DeletionTests : IDisposable
{
    private readonly string _tempRoot;

    public Audit20261221DeletionTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"tbdmovies-audit20261221-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best effort cleanup.
        }
    }

    // ---- 1. Sampled-hash collisions must be full-hash confirmed ----

    private string WriteVideo(string name, int sizeBytes, int? flipOffset = null)
    {
        var bytes = new byte[sizeBytes];
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)(i % 251);
        }

        if (flipOffset is int offset)
        {
            bytes[offset] ^= 0xFF;
        }

        var path = Path.Combine(_tempRoot, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Fact]
    public async Task ExactDuplicates_sampled_collision_differing_outside_sampled_windows_is_not_exact()
    {
        // 1 MB > 192 KB threshold: sampled windows are head 0-64K, middle ~480K-544K,
        // tail 960K-1M. Offset 200K is never sampled, so the sampled hashes collide
        // while the files differ. They must not be labelled ExactBinaryMatch.
        WriteVideo("a.mkv", 1024 * 1024);
        WriteVideo("b.mkv", 1024 * 1024, flipOffset: 200 * 1024);

        var groups = await StorageAnalysisService.FindExactBinaryDuplicatesAsync(new[] { _tempRoot });

        Assert.Empty(groups);
    }

    [Fact]
    public async Task ExactDuplicates_identical_large_files_are_confirmed_exact()
    {
        var first = WriteVideo("a.mkv", 1024 * 1024);
        var second = WriteVideo("b.mkv", 1024 * 1024);

        var groups = await StorageAnalysisService.FindExactBinaryDuplicatesAsync(new[] { _tempRoot });

        var group = Assert.Single(groups);
        Assert.Equal(DuplicateGroupKind.ExactBinaryMatch, group.Kind);
        Assert.Equal(
            new[] { first, second }.OrderBy(p => p, StringComparer.OrdinalIgnoreCase),
            group.Files.Select(f => f.FilePath).OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ExactDuplicates_sampled_collision_group_keeps_only_full_hash_matches()
    {
        var first = WriteVideo("a.mkv", 1024 * 1024);
        var second = WriteVideo("b.mkv", 1024 * 1024);
        var impostor = WriteVideo("c.mkv", 1024 * 1024, flipOffset: 200 * 1024);

        var groups = await StorageAnalysisService.FindExactBinaryDuplicatesAsync(new[] { _tempRoot });

        var group = Assert.Single(groups);
        Assert.Equal(2, group.Files.Count);
        Assert.Contains(group.Files, f => f.FilePath == first);
        Assert.Contains(group.Files, f => f.FilePath == second);
        Assert.DoesNotContain(group.Files, f => f.FilePath == impostor);
    }

    // ---- 2. SmartCleanup allowlist + orphan false positives ----

    [Fact]
    public async Task DeleteFilesSafelyAsync_refuses_non_media_extensions_under_approved_root()
    {
        var names = new[]
        {
            "notes.txt", "poster.jpg", "movie.nfo", "settings.json",
            "duplicate.mkv", "orphan.srt", "movie.mkv.tbdmovies-abc123.tmp", "random.tmp"
        };
        foreach (var name in names)
        {
            await File.WriteAllTextAsync(Path.Combine(_tempRoot, name), "x");
        }

        var result = await SmartCleanupService.DeleteFilesSafelyAsync(
            names.Select(n => Path.Combine(_tempRoot, n)).ToArray(),
            new[] { _tempRoot });

        Assert.Equal(3, result.DeletedCount);
        foreach (var kept in new[] { "notes.txt", "poster.jpg", "movie.nfo", "settings.json", "random.tmp" })
        {
            Assert.True(File.Exists(Path.Combine(_tempRoot, kept)), $"{kept} must not be deleted");
        }

        foreach (var deleted in new[] { "duplicate.mkv", "orphan.srt", "movie.mkv.tbdmovies-abc123.tmp" })
        {
            Assert.False(File.Exists(Path.Combine(_tempRoot, deleted)), $"{deleted} should be deleted");
        }

        Assert.Equal(5, result.Errors.Count);
        Assert.All(result.Errors, e => Assert.Contains("not allowed for cleanup deletion", e));
    }

    [Fact]
    public async Task OrphanScan_standalone_language_subtitle_beside_video_is_not_orphan()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "Movie.mkv"), "x");
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "ar.srt"), "x");
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "English.srt"), "x");

        var orphans = await SmartCleanupService.FindOrphanedSubtitlesAsync(new[] { _tempRoot });

        Assert.Empty(orphans);
    }

    [Fact]
    public async Task OrphanScan_standalone_language_subtitle_without_any_video_is_still_orphan()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "ar.srt"), "x");

        var orphans = await SmartCleanupService.FindOrphanedSubtitlesAsync(new[] { _tempRoot });

        Assert.Single(orphans);
    }

    [Theory]
    [InlineData("movie.forced.en.srt")]
    [InlineData("movie.en.forced.srt")]
    [InlineData("movie.forced.srt")]
    [InlineData("movie.2.ar.srt")]
    [InlineData("movie.ar.2.srt")]
    public async Task OrphanScan_qualifier_and_language_in_any_order_matches_video(string subtitleName)
    {
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "movie.mkv"), "x");
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, subtitleName), "x");

        var orphans = await SmartCleanupService.FindOrphanedSubtitlesAsync(new[] { _tempRoot });

        Assert.Empty(orphans);
    }

    [Fact]
    public async Task OrphanScan_1x01_episode_marker_matches_sxxexx_video()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "Show.S01E01.mkv"), "x");
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "Show.1x01.ar.srt"), "x");

        var orphans = await SmartCleanupService.FindOrphanedSubtitlesAsync(new[] { _tempRoot });

        Assert.Empty(orphans);
    }

    [Fact]
    public async Task OrphanScan_1x01_video_matches_sxxexx_subtitle_in_subs_folder()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "Show 1x02.mkv"), "x");
        var subsDir = Path.Combine(_tempRoot, "Subs");
        Directory.CreateDirectory(subsDir);
        await File.WriteAllTextAsync(Path.Combine(subsDir, "S01E02.ar.srt"), "x");

        var orphans = await SmartCleanupService.FindOrphanedSubtitlesAsync(new[] { _tempRoot });

        Assert.Empty(orphans);
    }

    [Fact]
    public async Task OrphanScan_resolution_is_not_an_episode_marker()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "Movie.1920x1080.mkv"), "x");
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "1920x1080.ar.srt"), "x");

        var orphans = await SmartCleanupService.FindOrphanedSubtitlesAsync(new[] { _tempRoot });

        Assert.Single(orphans);
    }

    // ---- 3. Reconciliation prune gating ----

    private MediaFile SeedFile(int id, int movieId, string path, MediaFileStatus status) =>
        new(id, movieId, path, 2048, ".mkv", null, null, null, status,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

    [Fact]
    public void Prune_missing_file_on_unavailable_storage_is_not_pruned_despite_present_sibling()
    {
        var missingPath = Path.Combine(_tempRoot, "offline", "movie.mkv");
        var presentPath = Path.Combine(_tempRoot, "local", "movie.mkv");
        var repo = new FakeMediaFileRepository(new[]
        {
            SeedFile(1, 10, missingPath, MediaFileStatus.Missing),
            SeedFile(2, 10, presentPath, MediaFileStatus.Present)
        });
        var inspector = new FakeInspector(unavailableMarker: "offline");
        var reconciliation = new ReconciliationService(repo, inspector);

        var pruned = reconciliation.PruneDeadMissingFiles();

        Assert.Equal(0, pruned);
        Assert.NotNull(repo.GetById(1));
    }

    [Fact]
    public void Prune_missing_file_on_available_storage_is_still_pruned()
    {
        var missingPath = Path.Combine(_tempRoot, "local", "gone.mkv");
        var presentPath = Path.Combine(_tempRoot, "local", "movie.mkv");
        var repo = new FakeMediaFileRepository(new[]
        {
            SeedFile(1, 10, missingPath, MediaFileStatus.Missing),
            SeedFile(2, 10, presentPath, MediaFileStatus.Present)
        });
        var reconciliation = new ReconciliationService(repo, new FakeInspector());

        var pruned = reconciliation.PruneDeadMissingFiles();

        Assert.Equal(1, pruned);
        Assert.Null(repo.GetById(1));
        Assert.NotNull(repo.GetById(2));
    }

    [Fact]
    public void Reconcile_errored_inspection_is_not_pruned_in_same_pass()
    {
        var missingPath = Path.Combine(_tempRoot, "local", "locked.mkv");
        var presentPath = Path.Combine(_tempRoot, "local", "movie.mkv");
        var repo = new FakeMediaFileRepository(new[]
        {
            SeedFile(1, 10, missingPath, MediaFileStatus.Missing),
            SeedFile(2, 10, presentPath, MediaFileStatus.Present)
        });
        var inspector = new FakeInspector(errorPaths: new[] { missingPath });
        var reconciliation = new ReconciliationService(repo, inspector);

        reconciliation.ReconcileLibraryFiles();

        Assert.NotNull(repo.GetById(1));
    }

    [Fact]
    public void Reconcile_unavailable_storage_is_not_pruned_in_same_pass()
    {
        var missingPath = Path.Combine(_tempRoot, "offline", "movie.mkv");
        var presentPath = Path.Combine(_tempRoot, "local", "movie.mkv");
        var repo = new FakeMediaFileRepository(new[]
        {
            SeedFile(1, 10, missingPath, MediaFileStatus.Missing),
            SeedFile(2, 10, presentPath, MediaFileStatus.Present)
        });
        var inspector = new FakeInspector(unavailableMarker: "offline");
        var reconciliation = new ReconciliationService(repo, inspector);

        reconciliation.ReconcileLibraryFiles();

        Assert.NotNull(repo.GetById(1));
    }

    // ---- 4. Recycle Bin shell-path canonicalization ----

    [Theory]
    [InlineData(@"C:\Movies\movie.mkv ")]
    [InlineData(@"C:\Movies\movie.mkv.")]
    [InlineData(@"C:\Movies \movie.mkv")]
    [InlineData(@"C:\Movies\movie.mkv:ads")]
    [InlineData(@"\\?\C:\Movies\movie.mkv ")]
    public void IsRecycleBinSupportedPath_rejects_shell_redirecting_segments(string path)
    {
        Assert.False(RecycleBinFileDeleter.IsRecycleBinSupportedPath(path));
        Assert.Null(RecycleBinFileDeleter.NormalizeForShell(path));
    }

    [Theory]
    [InlineData(@"C:\Movies\..\secret.mkv")]
    [InlineData(@"\\?\C:\Movies\..\secret.mkv")]
    [InlineData(@"C:\Movies\.\movie.mkv")]
    public void IsRecycleBinSupportedPath_accepts_navigation_segments_for_canonicalization(string path)
    {
        Assert.True(RecycleBinFileDeleter.IsRecycleBinSupportedPath(path));
    }

    [Fact]
    public void NormalizeForShell_canonicalizes_dotdot_so_shell_cannot_redirect()
    {
        if (!OperatingSystem.IsWindows())
        {
            // Canonicalization semantics for drive paths are Windows-only; off Windows
            // NormalizeForShell fails closed (null) and is never called in production.
            Assert.Null(RecycleBinFileDeleter.NormalizeForShell(@"C:\Movies\..\secret.mkv"));
            return;
        }

        Assert.Equal(@"C:\secret.mkv",
            RecycleBinFileDeleter.NormalizeForShell(@"\\?\C:\Movies\..\secret.mkv"));
        Assert.Equal(@"C:\secret.mkv",
            RecycleBinFileDeleter.NormalizeForShell(@"C:\Movies\Sub\..\..\secret.mkv"));
        Assert.Equal(@"C:\Movies\movie.mkv",
            RecycleBinFileDeleter.NormalizeForShell(@"\\?\C:\Movies\.\movie.mkv"));
        Assert.Null(RecycleBinFileDeleter.NormalizeForShell(@"\\server\share\movie.mkv"));
    }

    [Fact]
    public void RecycleFiles_rejects_trailing_space_path_in_errors()
    {
        var result = RecycleBinFileDeleter.RecycleFiles(new[] { @"C:\Movies\movie.mkv " });

        Assert.Equal(0, result.DeletedCount);
        Assert.Single(result.Errors);
    }

    // ---- Fakes ----

    private sealed class FakeInspector : IAvailabilityInspector
    {
        private readonly string? _unavailableMarker;
        private readonly HashSet<string> _errorPaths;

        public FakeInspector(string? unavailableMarker = null, IEnumerable<string>? errorPaths = null)
        {
            _unavailableMarker = unavailableMarker;
            _errorPaths = new HashSet<string>(errorPaths ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        }

        public bool IsStorageAvailable(string path) =>
            _unavailableMarker is null ||
            !path.Contains(_unavailableMarker, StringComparison.OrdinalIgnoreCase);

        public AvailabilityInspection Inspect(string path)
        {
            if (!IsStorageAvailable(path))
            {
                return new AvailabilityInspection(path, AvailabilityInspectionStatus.StorageUnavailable);
            }

            if (_errorPaths.Contains(path))
            {
                return new AvailabilityInspection(path, AvailabilityInspectionStatus.Error, ErrorCode: "IOException");
            }

            return new AvailabilityInspection(
                path, AvailabilityInspectionStatus.Present, new MediaFileIdentity(2048, 0, 0, 0, 0));
        }
    }

    private sealed class FakeMediaFileRepository : IMediaFileRepository
    {
        private readonly List<MediaFile> _files;

        public FakeMediaFileRepository(IEnumerable<MediaFile> files) => _files = files.ToList();

        public MediaFile? GetById(int id) => _files.FirstOrDefault(f => f.Id == id);

        public MediaFile? GetByPath(string path) =>
            _files.FirstOrDefault(f => string.Equals(f.CurrentPath, path, StringComparison.OrdinalIgnoreCase));

        public IReadOnlyList<MediaFile> GetByMovieId(int movieId) =>
            _files.Where(f => f.MovieId == movieId).ToArray();

        public IReadOnlyList<MediaFile> ListAll() => _files.ToArray();

        public IReadOnlyList<MediaFile> ListMissing() =>
            _files.Where(f => f.Status == MediaFileStatus.Missing).ToArray();

        public IReadOnlySet<int> ListMovieIdsWithPresentFile() =>
            _files.Where(f => f.Status == MediaFileStatus.Present && f.MovieId.HasValue)
                .Select(f => f.MovieId!.Value).ToHashSet();

        public IReadOnlyDictionary<int, int> CountFilesByMovie() =>
            _files.Where(f => f.MovieId.HasValue)
                .GroupBy(f => f.MovieId!.Value)
                .ToDictionary(g => g.Key, g => g.Count());

        public MediaFile Add(VerifiedMediaFileFacts facts, int? movieId = null) =>
            throw new NotSupportedException();

        public MediaFile LinkToMovie(int id, int movieId) => throw new NotSupportedException();

        public MediaFile RefreshVerifiedFacts(int id, VerifiedMediaFileFacts facts) => GetById(id)!;

        public MediaFile MarkMissing(int id, DateTimeOffset observedAt)
        {
            var index = _files.FindIndex(f => f.Id == id);
            var file = _files[index];
            var updated = new MediaFile(file.Id, file.MovieId, file.CurrentPath, file.FileSize,
                file.Extension, file.Resolution, file.Codec, file.Source,
                MediaFileStatus.Missing, file.DiscoveredAt, file.LastSeenAt);
            _files[index] = updated;
            return updated;
        }

        public MediaFile Relink(int id, string expectedPath, VerifiedMediaFileFacts facts) =>
            throw new NotSupportedException();

        public void Delete(int id) => _files.RemoveAll(f => f.Id == id);
    }
}
