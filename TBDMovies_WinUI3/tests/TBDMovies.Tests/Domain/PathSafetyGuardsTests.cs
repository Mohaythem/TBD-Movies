using System;
using System.IO;
using TBDMovies.Application.Trakt;
using TBDMovies.Domain.Core.Safety;
using Xunit;

namespace TBDMovies.Tests.Domain;

public sealed class PathSafetyGuardsTests
{
    [Theory]
    [InlineData(@"C:\Movies\movie.mkv", false)]
    [InlineData(@"D:\Videos\film.mp4", false)]
    [InlineData(@"\\?\C:\Movies\movie.mkv", false)]
    [InlineData(@"\\server\share\movie.mkv", false)]
    [InlineData("", false)]
    [InlineData(@"C:\Movies\movie.mkv:Zone.Identifier", true)]
    [InlineData(@"C:\Movies\movie.mkv:hidden.exe", true)]
    [InlineData(@"\\?\C:\Movies\movie.mkv:stream.ps1", true)]
    [InlineData(@"\\server\share\movie.mkv:ads", true)]
    public void HasAlternateDataStream_detects_ads_colons_while_allowing_drive_letters(string path, bool expected)
    {
        Assert.Equal(expected, PathSafetyGuards.HasAlternateDataStream(path));
    }

    [Fact]
    public void IsReparsePoint_returns_false_for_blank_missing_and_regular_paths()
    {
        var tempDir = Directory.CreateTempSubdirectory("tbd_reparse_test_");
        try
        {
            var regularFile = Path.Combine(tempDir.FullName, "sample.txt");
            File.WriteAllText(regularFile, "hello");

            Assert.False(PathSafetyGuards.IsReparsePoint(string.Empty));
            Assert.False(PathSafetyGuards.IsReparsePoint("   "));
            Assert.False(PathSafetyGuards.IsReparsePoint(Path.Combine(tempDir.FullName, "nonexistent.mkv")));
            Assert.False(PathSafetyGuards.IsReparsePoint(tempDir.FullName));
            Assert.False(PathSafetyGuards.IsReparsePoint(regularFile));
            Assert.False(PathSafetyGuards.IsReparsePoint(tempDir));
            Assert.False(PathSafetyGuards.IsReparsePoint(new FileInfo(regularFile)));
            Assert.False(PathSafetyGuards.IsReparsePoint((FileSystemInfo)null!));
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void IsReparsePoint_detects_symbolic_link_when_supported()
    {
        var tempDir = Directory.CreateTempSubdirectory("tbd_symlink_test_");
        try
        {
            var targetFile = Path.Combine(tempDir.FullName, "target.txt");
            var linkFile = Path.Combine(tempDir.FullName, "link.txt");
            File.WriteAllText(targetFile, "data");

            try
            {
                File.CreateSymbolicLink(linkFile, targetFile);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            {
                // Some Windows environments disallow unprivileged symlink creation.
                return;
            }

            Assert.True(PathSafetyGuards.IsReparsePoint(linkFile));
            Assert.True(PathSafetyGuards.IsReparsePoint(new FileInfo(linkFile)));
            Assert.False(PathSafetyGuards.IsReparsePoint(targetFile));
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("tt0133093", true)]
    [InlineData("TT12345678", true)]
    [InlineData("  tt0111161  ", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("tt0000000", false)]
    [InlineData("tt12345", false)]
    [InlineData("nm0133093", false)]
    [InlineData("tt013309a", false)]
    public void IsValidImdbId_validates_format_and_non_zero_digits(string? value, bool expected)
    {
        Assert.Equal(expected, TraktIdentity.IsValidImdbId(value));
    }
}
