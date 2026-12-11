using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using TBDMovies.Application.Services;
using TBDMovies.FileSystem.Safety;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class SmartCleanupRecycleBinTests : IDisposable
{
    private readonly string _tempRoot;

    public SmartCleanupRecycleBinTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"tbdmovies-recyclebin-{Guid.NewGuid():N}");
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

    [Theory]
    [InlineData(@"C:\Movies\Inception.mkv")]
    [InlineData(@"d:\Shows\S01E01.srt")]
    [InlineData(@"E:/Media/clip.mp4")]
    [InlineData(@"\\?\C:\Movies\Inception.mkv")]
    [InlineData(@"\\?\d:\Shows\S01E01.srt")]
    public void IsRecycleBinSupportedPath_returns_true_for_local_and_extended_local_drive_paths(string path)
    {
        Assert.True(RecycleBinFileDeleter.IsRecycleBinSupportedPath(path));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(@"\\server\share\movie.mkv")]
    [InlineData(@"\\?\UNC\server\share\movie.mkv")]
    [InlineData(@"\\?\unc\nas\media\movie.mkv")]
    [InlineData(@"//server/share/movie.mkv")]
    [InlineData(@"\\.\C:\Movies\movie.mkv")]
    [InlineData(@"\\?\Volume{01234567-89ab-cdef-0123-456789abcdef}\movie.mkv")]
    [InlineData(@"relative\movie.srt")]
    [InlineData(@"movie.srt")]
    [InlineData(@"C:relative.srt")]
    [InlineData(@"\rooted-without-drive\movie.srt")]
    [InlineData(@"/usr/local/movie.srt")]
    public void IsRecycleBinSupportedPath_returns_false_for_unc_blank_device_and_non_rooted_paths(string? path)
    {
        Assert.False(RecycleBinFileDeleter.IsRecycleBinSupportedPath(path!));
    }

    [Fact]
    public void RecycleFiles_returns_empty_result_for_empty_input()
    {
        var result = RecycleBinFileDeleter.RecycleFiles(Array.Empty<string>());

        Assert.Equal(0, result.DeletedCount);
        Assert.Empty(result.DeletedPaths);
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void RecycleFiles_rejects_unc_and_relative_paths_cleanly_in_errors()
    {
        var unsupported = new[]
        {
            @"\\server\share\orphan.srt",
            @"\\?\UNC\server\share\orphan2.srt",
            @"relative\orphan3.srt"
        };

        var result = RecycleBinFileDeleter.RecycleFiles(unsupported);

        Assert.Equal(0, result.DeletedCount);
        Assert.Empty(result.DeletedPaths);
        Assert.Equal(3, result.Errors.Count);
    }

    [Fact]
    public async Task DeleteFilesSafelyAsync_batches_validated_files_and_rejects_unsafe_paths_before_invoking_batchDeleter()
    {
        var approvedRoot = Path.Combine(_tempRoot, "Approved");
        var outsideRoot = Path.Combine(_tempRoot, "Outside");
        Directory.CreateDirectory(approvedRoot);
        Directory.CreateDirectory(outsideRoot);

        var validFile1 = Path.Combine(approvedRoot, "orphan1.en.srt");
        var validFile2 = Path.Combine(approvedRoot, "orphan2.ass");
        var outsideFile = Path.Combine(outsideRoot, "keep-outside.srt");
        var protectedDbFile = Path.Combine(approvedRoot, "library.db");
        var missingFile = Path.Combine(approvedRoot, "does-not-exist.srt");

        await File.WriteAllTextAsync(validFile1, "orphan 1");
        await File.WriteAllTextAsync(validFile2, "orphan 2");
        await File.WriteAllTextAsync(outsideFile, "outside");
        await File.WriteAllTextAsync(protectedDbFile, "db");

        var traversalPath = Path.Combine(approvedRoot, "..", "Outside", "keep-outside.srt");
        var adsPath = validFile1 + ":hidden";
        var dosDevicePath = Path.Combine(approvedRoot, "CON.srt");

        var invocationCount = 0;
        string[]? receivedBatch = null;

        var result = await SmartCleanupService.DeleteFilesSafelyAsync(
            new[]
            {
                validFile1,
                validFile2,
                validFile1, // duplicate should only be batched once
                outsideFile,
                traversalPath,
                protectedDbFile,
                adsPath,
                dosDevicePath,
                missingFile
            },
            new[] { approvedRoot },
            batch =>
            {
                invocationCount++;
                receivedBatch = batch.ToArray();
                return new SmartCleanupDeleteResult(batch.Count, batch.ToArray(), Array.Empty<string>());
            });

        Assert.Equal(1, invocationCount);
        Assert.NotNull(receivedBatch);
        Assert.Equal(2, receivedBatch!.Length);
        Assert.Contains(Path.GetFullPath(validFile1), receivedBatch);
        Assert.Contains(Path.GetFullPath(validFile2), receivedBatch);

        Assert.Equal(2, result.DeletedCount);
        Assert.Equal(2, result.DeletedPaths.Count);
        Assert.Equal(6, result.Errors.Count);

        // Files outside root and protected DB must remain untouched on disk.
        Assert.True(File.Exists(outsideFile));
        Assert.True(File.Exists(protectedDbFile));
    }

    [Fact]
    public async Task DeleteFilesSafelyAsync_never_invokes_batchDeleter_when_all_paths_fail_validation()
    {
        var approvedRoot = Path.Combine(_tempRoot, "ApprovedOnly");
        var outsideRoot = Path.Combine(_tempRoot, "OutsideOnly");
        Directory.CreateDirectory(approvedRoot);
        Directory.CreateDirectory(outsideRoot);

        var outsideFile = Path.Combine(outsideRoot, "outside.srt");
        var protectedDbFile = Path.Combine(approvedRoot, "library.db");
        await File.WriteAllTextAsync(outsideFile, "outside");
        await File.WriteAllTextAsync(protectedDbFile, "db");

        var adsPath = Path.Combine(approvedRoot, "video.mkv:Zone.Identifier");
        var dosDevicePath = Path.Combine(approvedRoot, "NUL");
        var missingFile = Path.Combine(approvedRoot, "missing.srt");

        var invocationCount = 0;

        var result = await SmartCleanupService.DeleteFilesSafelyAsync(
            new[] { outsideFile, protectedDbFile, adsPath, dosDevicePath, missingFile },
            new[] { approvedRoot },
            batch =>
            {
                invocationCount++;
                return new SmartCleanupDeleteResult(batch.Count, batch.ToArray(), Array.Empty<string>());
            });

        Assert.Equal(0, invocationCount);
        Assert.Equal(0, result.DeletedCount);
        Assert.Empty(result.DeletedPaths);
        Assert.Equal(5, result.Errors.Count);
    }

    [Fact]
    public async Task DeleteFilesSafelyAsync_rejects_symlinks_before_invoking_batchDeleter()
    {
        var approvedRoot = Path.Combine(_tempRoot, "SymlinkApproved");
        Directory.CreateDirectory(approvedRoot);

        var targetFile = Path.Combine(approvedRoot, "target.srt");
        var linkFile = Path.Combine(approvedRoot, "symlink.srt");
        await File.WriteAllTextAsync(targetFile, "real file");

        try
        {
            File.CreateSymbolicLink(linkFile, targetFile);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            // Some Windows environments disallow unprivileged symlink creation.
            return;
        }

        var invocationCount = 0;

        var result = await SmartCleanupService.DeleteFilesSafelyAsync(
            new[] { linkFile },
            new[] { approvedRoot },
            batch =>
            {
                invocationCount++;
                return new SmartCleanupDeleteResult(batch.Count, batch.ToArray(), Array.Empty<string>());
            });

        Assert.Equal(0, invocationCount);
        Assert.Equal(0, result.DeletedCount);
        Assert.Empty(result.DeletedPaths);
        Assert.Single(result.Errors);
        Assert.Contains("reparse", result.Errors[0], StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(targetFile));
    }

    [Fact]
    public async Task DeleteFilesSafelyAsync_surfaces_partial_errors_from_batchDeleter_alongside_validation_errors()
    {
        var approvedRoot = Path.Combine(_tempRoot, "PartialApproved");
        var outsideRoot = Path.Combine(_tempRoot, "PartialOutside");
        Directory.CreateDirectory(approvedRoot);
        Directory.CreateDirectory(outsideRoot);

        var okFile = Path.Combine(approvedRoot, "ok.srt");
        var lockedFile = Path.Combine(approvedRoot, "locked.srt");
        var outsideFile = Path.Combine(outsideRoot, "outside.srt");
        await File.WriteAllTextAsync(okFile, "ok");
        await File.WriteAllTextAsync(lockedFile, "locked");
        await File.WriteAllTextAsync(outsideFile, "outside");

        var canonicalOk = Path.GetFullPath(okFile);
        var canonicalLocked = Path.GetFullPath(lockedFile);

        var result = await SmartCleanupService.DeleteFilesSafelyAsync(
            new[] { okFile, lockedFile, outsideFile },
            new[] { approvedRoot },
            batch =>
            {
                Assert.Equal(2, batch.Count);
                return new SmartCleanupDeleteResult(
                    1,
                    new[] { canonicalOk },
                    new[] { $"{canonicalLocked}: Sharing violation" });
            });

        Assert.Equal(1, result.DeletedCount);
        Assert.Single(result.DeletedPaths);
        Assert.Equal(canonicalOk, result.DeletedPaths[0]);
        Assert.Equal(2, result.Errors.Count);
        Assert.Contains(result.Errors, e => e.Contains("outside approved roots", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Errors, e => e.Contains("Sharing violation", StringComparison.OrdinalIgnoreCase));
    }
}
