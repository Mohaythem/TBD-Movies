using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using TBDMovies.Domain.Core.Safety;
using TBDMovies.Domain.Media;
using TBDMovies.Domain.Media.Matcher;
using TBDMovies.Domain.Metadata.Contracts;
using TBDMovies.FileSystem.Discovery;
using TBDMovies.FileSystem.Engine;
using TBDMovies.FileSystem.Inspection;
using TBDMovies.FileSystem.Playback.Trackers;
using TBDMovies.FileSystem.Safety;
using TBDMovies.FileSystem.Subtitles;
using Xunit;

namespace TBDMovies.Tests.FileSystem;

/// <summary>Audit 2026-12-29 slice D: FileSystem + Domain second pass, CI/installer.</summary>
public sealed class Audit20261229SliceDTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "tbdmovies-audit-d-" + Guid.NewGuid().ToString("N"));

    public Audit20261229SliceDTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Best effort cleanup.
        }
    }

    [Fact]
    public void SubtitleArchive_UnderscoreEpisodeMarker_IsParsedAndWrongEpisodeExcluded()
    {
        var (season, episodes) = SubtitleDownloadService.ParseSeasonEpisodes("Show_S01E05.srt");
        Assert.Equal(1, season);
        Assert.Equal(new[] { 5 }, episodes);

        // The wrong-episode entry must be excluded, not scored as plausible.
        Assert.Null(SubtitleDownloadService.ScoreArchiveEntry("Show_S01E06.ar.srt", "ar", 1, 5));
        Assert.NotNull(SubtitleDownloadService.ScoreArchiveEntry("Show_S01E05.ar.srt", "ar", 1, 5));
    }

    [Fact]
    public void MpcPort_OutOfRange_FallsBackToDefault()
    {
        Assert.Equal(13579, MpcWebTimelineTracker.ResolveTargetPort(true, 99999, 0));
        Assert.Equal(13579, MpcWebTimelineTracker.ResolveTargetPort(false, 0, 70000));
        Assert.Equal(13579, MpcWebTimelineTracker.ResolveTargetPort(true, -1, 0));
        Assert.Equal(14000, MpcWebTimelineTracker.ResolveTargetPort(true, 14000, 0));
        Assert.Equal(14000, MpcWebTimelineTracker.ResolveTargetPort(false, 0, 14000));
    }

    [Fact]
    public void MpcIni_Utf16AndAnsiBytes_RoundTripUnchanged()
    {
        var text = "[Settings]\r\nRecent=D:\\أفلام\\movie.mkv\r\n";
        var utf16 = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
        var utf16Bytes = utf16.GetPreamble().Concat(utf16.GetBytes(text)).ToArray();
        var (decoded16, encoding16) = MpcWebTimelineTracker.DecodeIniBytes(utf16Bytes);
        Assert.Equal(text, decoded16);
        Assert.Equal(utf16Bytes, encoding16.GetPreamble().Concat(encoding16.GetBytes(decoded16)).ToArray());

        // 0xE9 alone is invalid UTF-8 (ANSI é): must survive byte-for-byte.
        var ansiBytes = Encoding.Latin1.GetBytes("[Settings]\r\nName=Café\r\n");
        var (decodedAnsi, encodingAnsi) = MpcWebTimelineTracker.DecodeIniBytes(ansiBytes);
        Assert.Equal(ansiBytes, encodingAnsi.GetPreamble().Concat(encodingAnsi.GetBytes(decodedAnsi)).ToArray());
    }

    [Fact]
    public void MediaFormatPolicy_WhitelistCannotBeMutatedThroughCast()
    {
        Assert.IsNotType<HashSet<string>>(MediaFormatPolicy.SupportedVideoExtensions);
        Assert.True(MediaFormatPolicy.IsSupportedVideoExtension(".mkv"));
        Assert.False(MediaFormatPolicy.IsSupportedVideoExtension(".exe"));
    }

    [Fact]
    public void ImportValidator_ZeroBytePlaceholder_IsRefused()
    {
        File.WriteAllBytes(Path.Combine(_root, "Movie.2024.mkv"), []);
        var item = Assert.Single(new MediaDiscoveryService().Discover(_root, recursive: false));
        Assert.Throws<IOException>(() => new ImportFileValidator().Validate(item));
    }

    [Fact]
    public void MetadataContracts_DefaultImmutableArrays_NormalizeToEmpty()
    {
        var movie = new MovieMetadata("tmdb", "1", "Title", null, 2024, null,
            default, null, null, null);
        Assert.False(movie.Genres.IsDefault);
        Assert.Empty(movie.Genres);

        var show = new TvShowMetadata("tmdb", "2", "Show", null, 2024, null,
            default, null, null, null, default);
        Assert.False(show.Genres.IsDefault);
        Assert.False(show.Seasons.IsDefault);

        var season = new TvSeasonMetadata(1, null, null, null, null, default);
        Assert.False(season.Episodes.IsDefault);

        var collection = new MovieCollectionMetadata(3, "Collection", null, default);
        Assert.False(collection.Parts.IsDefault);
    }

    [Fact]
    public void MetadataScorer_ExtremeYears_DoNotOverflow()
    {
        var candidate = new MovieCandidate("tmdb", "1", "Dune", null, int.MaxValue, null, null, null);
        var decision = MetadataScorer.Score("Dune", int.MinValue, [candidate]);
        Assert.NotNull(decision);
    }

    [Fact]
    public void IsReparsePoint_NonexistentPath_IsFalse_InvalidPath_FailsClosedOnWindows()
    {
        Assert.False(PathSafetyGuards.IsReparsePoint(Path.Combine(_root, "does-not-exist.mkv")));
        if (OperatingSystem.IsWindows())
            Assert.True(PathSafetyGuards.IsReparsePoint(@"C:\bad|name\movie.mkv"));
    }

    [Fact]
    public void SubtitleDiscovery_UnpaddedEpisodeCode_MatchesOnlyThatEpisode()
    {
        var media = Path.Combine(_root, "Show.S01E05.mkv");
        File.WriteAllBytes(media, [1]);
        File.WriteAllText(Path.Combine(_root, "Other.S1E5.ar.srt"), "1\n00:00:01,000 --> 00:00:02,000\nx\n");
        File.WriteAllText(Path.Combine(_root, "Other.S1E50.en.srt"), "1\n00:00:01,000 --> 00:00:02,000\ny\n");

        var detected = new SubtitleDiscoveryService().DetectSubtitles(media, 1, 5);

        Assert.Contains(detected, s => s.LanguageCode == "AR");
        Assert.DoesNotContain(detected, s => s.FileName.Contains("S1E50"));
    }

    [Fact]
    public void SafeTransfer_ReadOnlySource_FinalizesAndCopyPreservesMtime()
    {
        if (!OperatingSystem.IsWindows()) return;

        var source = Path.Combine(_root, "readonly-source.mkv");
        var destination = Path.Combine(_root, "readonly-destination.mkv");
        File.WriteAllText(source, "hello readonly");
        var mtime = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(source, mtime);
        File.SetAttributes(source, FileAttributes.ReadOnly);

        using var engine = new SafeTransferEngine(forceCopy: true);
        var identity = PathPolicy.Identity(source);
        var prepared = engine.Prepare(source, destination, identity, "audit-d-readonly");
        engine.FinalizeSourceRemoval(source, destination, identity, prepared, "audit-d-readonly");

        Assert.False(File.Exists(source));
        Assert.Equal("hello readonly", File.ReadAllText(destination));
        Assert.Equal(mtime, File.GetLastWriteTimeUtc(destination));
    }
}
