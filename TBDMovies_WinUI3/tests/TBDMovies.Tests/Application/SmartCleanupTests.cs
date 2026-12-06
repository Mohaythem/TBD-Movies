using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using TBDMovies.Application.Services;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class SmartCleanupTests : IDisposable
{
    private readonly string _tempRoot;

    public SmartCleanupTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"tbdmovies-smartcleanup-{Guid.NewGuid():N}");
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

    [Fact]
    public async Task FindOrphanedSubtitlesAsync_keeps_matched_subtitles_and_flags_orphans()
    {
        var mediaDir = Path.Combine(_tempRoot, "Movies", "Inception");
        Directory.CreateDirectory(mediaDir);

        await File.WriteAllTextAsync(Path.Combine(mediaDir, "movie.mkv"), "video");
        await File.WriteAllTextAsync(Path.Combine(mediaDir, "movie.en.srt"), "matched en");
        await File.WriteAllTextAsync(Path.Combine(mediaDir, "movie.srt"), "matched exact");
        await File.WriteAllTextAsync(Path.Combine(mediaDir, "movie.en.forced.ass"), "matched forced");

        var orphanSrt = Path.Combine(mediaDir, "orphan.en.srt");
        var orphanAss = Path.Combine(mediaDir, "orphan.ass");
        var orphanVtt = Path.Combine(mediaDir, "orphan.vtt");
        await File.WriteAllTextAsync(orphanSrt, "orphan 1");
        await File.WriteAllTextAsync(orphanAss, "orphan 2");
        await File.WriteAllTextAsync(orphanVtt, "orphan 3");

        var orphans = await SmartCleanupService.FindOrphanedSubtitlesAsync(new[] { _tempRoot });

        Assert.Equal(3, orphans.Count);
        Assert.Contains(orphans, o => string.Equals(o.FilePath, orphanSrt, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(orphans, o => string.Equals(o.FilePath, orphanAss, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(orphans, o => string.Equals(o.FilePath, orphanVtt, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(orphans, o => o.FileName.StartsWith("movie.", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DeleteFilesSafelyAsync_deletes_approved_files_and_rejects_outside_root_paths()
    {
        var approvedRoot = Path.Combine(_tempRoot, "Approved");
        var outsideRoot = Path.Combine(_tempRoot, "Outside");
        Directory.CreateDirectory(approvedRoot);
        Directory.CreateDirectory(outsideRoot);

        var approvedFile = Path.Combine(approvedRoot, "orphan.en.srt");
        var outsideFile = Path.Combine(outsideRoot, "keep-me.srt");
        var protectedDbFile = Path.Combine(approvedRoot, "library.db");
        await File.WriteAllTextAsync(approvedFile, "delete me");
        await File.WriteAllTextAsync(outsideFile, "do not delete");
        await File.WriteAllTextAsync(protectedDbFile, "protected db");

        var traversalPath = Path.Combine(approvedRoot, "..", "Outside", "keep-me.srt");

        var result = await SmartCleanupService.DeleteFilesSafelyAsync(
            new[] { approvedFile, outsideFile, traversalPath, protectedDbFile },
            new[] { approvedRoot });

        Assert.Equal(1, result.DeletedCount);
        Assert.Single(result.DeletedPaths);
        Assert.Equal(Path.GetFullPath(approvedFile), result.DeletedPaths[0]);
        Assert.Equal(3, result.Errors.Count);

        Assert.False(File.Exists(approvedFile));
        Assert.True(File.Exists(outsideFile));
        Assert.True(File.Exists(protectedDbFile));
    }

    [Fact]
    public void FindDuplicateMovies_returns_only_movies_with_multiple_files()
    {
        var movie1File1 = Path.Combine(_tempRoot, "movie1-1080p.mkv");
        var movie1File2 = Path.Combine(_tempRoot, "movie1-720p.mkv");
        var movie2File1 = Path.Combine(_tempRoot, "movie2.mkv");

        var filePaths = new Dictionary<int, IReadOnlyList<string>>
        {
            [1] = new[] { movie1File1, movie1File2 },
            [2] = new[] { movie2File1 },
        };
        var titles = new Dictionary<int, string>
        {
            [1] = "Inception",
            [2] = "Interstellar",
        };

        var duplicates = SmartCleanupService.FindDuplicateMovies(filePaths, titles);

        Assert.Single(duplicates);
        Assert.Equal("Movie", duplicates[0].Kind);
        Assert.Equal(1, duplicates[0].ItemId);
        Assert.Equal("Inception", duplicates[0].Title);
        Assert.Equal(2, duplicates[0].FilePaths.Count);
    }
}
