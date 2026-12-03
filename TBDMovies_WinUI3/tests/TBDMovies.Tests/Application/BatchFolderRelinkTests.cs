using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TBDMovies.Application.External;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Library.Availability;
using TBDMovies.Domain.Library.Movies;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class BatchFolderRelinkTests : IDisposable
{
    private readonly string _root;

    public BatchFolderRelinkTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"tbd_batch_relink_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch { }
    }

    [Fact]
    public void PrepareAndConfirmBatchFolderRelink_MatchesByExactSize_DisambiguatesName_AndSkipsOwnedOrAmbiguous()
    {
        var newRoot = Path.Combine(_root, "MovedDrive");
        var nestedDir = Path.Combine(newRoot, "Shows", "Season 1");
        Directory.CreateDirectory(nestedDir);

        var movedMoviePath = Path.Combine(newRoot, "Gladiator (2000).mkv");
        var movedEp1Path = Path.Combine(nestedDir, "S01E01.mp4");
        var movedEp2Path = Path.Combine(nestedDir, "S01E02.mp4");
        var alreadyOwnedPath = Path.Combine(newRoot, "Owned.mkv");
        var ambigA = Path.Combine(newRoot, "OtherA.mkv");
        var ambigB = Path.Combine(newRoot, "OtherB.mkv");

        File.WriteAllBytes(movedMoviePath, new byte[101]);
        File.WriteAllBytes(movedEp1Path, new byte[202]);
        File.WriteAllBytes(movedEp2Path, new byte[202]); // same size as Ep1, disambiguated by filename
        File.WriteAllBytes(alreadyOwnedPath, new byte[303]);
        File.WriteAllBytes(ambigA, new byte[404]);
        File.WriteAllBytes(ambigB, new byte[404]); // same size, neither matches MissingAmbiguous.mkv

        var now = DateTimeOffset.UtcNow;
        var repo = new InMemoryMediaFileRepo(
        [
            new MediaFile(1, 10, Path.Combine(_root, "Old", "Gladiator (2000).mkv"), 101, ".mkv", null, null, null, MediaFileStatus.Missing, now, now),
            new MediaFile(2, null, Path.Combine(_root, "Old", "S01E01.mp4"), 202, ".mp4", null, null, null, MediaFileStatus.Missing, now, now),
            new MediaFile(3, null, Path.Combine(_root, "Old", "S01E02.mp4"), 202, ".mp4", null, null, null, MediaFileStatus.Missing, now, now),
            new MediaFile(4, 11, Path.Combine(_root, "Old", "OwnedCopy.mkv"), 303, ".mkv", null, null, null, MediaFileStatus.Missing, now, now),
            new MediaFile(5, 12, Path.Combine(_root, "Old", "MissingAmbiguous.mkv"), 404, ".mkv", null, null, null, MediaFileStatus.Missing, now, now),
            new MediaFile(6, 13, alreadyOwnedPath, 303, ".mkv", null, null, null, MediaFileStatus.Present, now, now),
        ]);

        var service = new ReconciliationService(repo, new RealDiskInspector(), clock: () => now);
        var preview = service.PrepareBatchFolderRelink(newRoot);

        Assert.False(string.IsNullOrWhiteSpace(preview.PreviewId));
        Assert.Equal(3, preview.Matches.Count);
        Assert.Equal(1, preview.UnmatchedMissingCount); // file 4 couldn't match because 303 is owned by file 6
        Assert.Equal(1, preview.SkippedAmbiguousCount); // file 5 had two 404-byte candidates with different names

        var result = service.ConfirmBatchFolderRelink(preview.PreviewId);
        Assert.Equal(3, result.RelinkedCount);
        Assert.Equal(0, result.FailedCount);

        Assert.Equal(MediaFileStatus.Present, repo.GetById(1)!.Status);
        Assert.Equal(movedMoviePath, repo.GetById(1)!.CurrentPath);
        Assert.Equal(movedEp1Path, repo.GetById(2)!.CurrentPath);
        Assert.Equal(movedEp2Path, repo.GetById(3)!.CurrentPath);
        Assert.Equal(MediaFileStatus.Missing, repo.GetById(4)!.Status);
        Assert.Equal(MediaFileStatus.Missing, repo.GetById(5)!.Status);
    }

    [Fact]
    public void DiscardBatchFolderRelinkPreview_InvalidatesPreview()
    {
        var newRoot = Path.Combine(_root, "DiscardRoot");
        Directory.CreateDirectory(newRoot);
        var targetPath = Path.Combine(newRoot, "Film.mkv");
        File.WriteAllBytes(targetPath, new byte[512]);

        var now = DateTimeOffset.UtcNow;
        var repo = new InMemoryMediaFileRepo(
        [
            new MediaFile(1, 10, Path.Combine(_root, "Old", "Film.mkv"), 512, ".mkv", null, null, null, MediaFileStatus.Missing, now, now)
        ]);

        var service = new ReconciliationService(repo, new RealDiskInspector(), clock: () => now);
        var preview = service.PrepareBatchFolderRelink(newRoot);
        Assert.Single(preview.Matches);

        service.DiscardBatchFolderRelinkPreview(preview.PreviewId);
        Assert.Throws<KeyNotFoundException>(() => service.ConfirmBatchFolderRelink(preview.PreviewId));
        Assert.Equal(MediaFileStatus.Missing, repo.GetById(1)!.Status);
    }

    private sealed class RealDiskInspector : IAvailabilityInspector
    {
        public bool IsStorageAvailable(string path) => true;
        public AvailabilityInspection Inspect(string path)
        {
            if (!File.Exists(path)) return new AvailabilityInspection(path, AvailabilityInspectionStatus.Missing, null);
            var info = new FileInfo(path);
            return new AvailabilityInspection(path, AvailabilityInspectionStatus.Present, new MediaFileIdentity(info.Length, 0, 0, 0, 0));
        }
    }

    private sealed class InMemoryMediaFileRepo(IEnumerable<MediaFile> seed) : IMediaFileRepository
    {
        private readonly Dictionary<int, MediaFile> _items = seed.ToDictionary(x => x.Id);

        public MediaFile? GetById(int id) => _items.GetValueOrDefault(id);
        public MediaFile? GetByPath(string path) =>
            _items.Values.FirstOrDefault(x => string.Equals(Path.GetFullPath(x.CurrentPath), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase));
        public IReadOnlyList<MediaFile> GetByMovieId(int movieId) => _items.Values.Where(x => x.MovieId == movieId).ToList();
        public IReadOnlyList<MediaFile> ListAll() => _items.Values.ToList();
        public IReadOnlyList<MediaFile> ListMissing() => _items.Values.Where(x => x.Status == MediaFileStatus.Missing).ToList();
        public IReadOnlySet<int> ListMovieIdsWithPresentFile() => new HashSet<int>();
        public IReadOnlyDictionary<int, int> CountFilesByMovie() => new Dictionary<int, int>();
        public MediaFile Add(VerifiedMediaFileFacts facts, int? movieId = null) => throw new NotSupportedException();
        public MediaFile LinkToMovie(int id, int movieId) => throw new NotSupportedException();
        public MediaFile RefreshVerifiedFacts(int id, VerifiedMediaFileFacts facts) => throw new NotSupportedException();
        public MediaFile MarkMissing(int id, DateTimeOffset observedAt) => throw new NotSupportedException();
        public MediaFile Relink(int id, string expectedPath, VerifiedMediaFileFacts facts)
        {
            var existing = _items[id];
            var updated = new MediaFile(
                existing.Id, existing.MovieId, facts.CurrentPath, facts.FileSize,
                facts.Extension, facts.Resolution, facts.Codec, facts.Source,
                MediaFileStatus.Present, existing.DiscoveredAt, existing.LastSeenAt);
            _items[id] = updated;
            return updated;
        }
        public void Delete(int id) => _items.Remove(id);
    }
}
