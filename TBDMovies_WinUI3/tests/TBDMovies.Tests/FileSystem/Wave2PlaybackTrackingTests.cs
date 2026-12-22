using System;
using System.Globalization;
using System.IO;
using System.Linq;
using TBDMovies.Domain.Playback;
using TBDMovies.FileSystem.Playback;
using Xunit;

namespace TBDMovies.Tests.FileSystem;

public sealed class Wave2PlaybackTrackingTests
{
    [Theory]
    [InlineData("vlc", MediaPlayerType.Vlc)]
    [InlineData("VLC.EXE", MediaPlayerType.Vlc)]
    [InlineData(@"C:\Program Files\VideoLAN\VLC\vlc.exe", MediaPlayerType.Vlc)]
    [InlineData(@"""C:\Program Files\VideoLAN\VLC\vlc.exe""", MediaPlayerType.Vlc)]
    [InlineData("mpv", MediaPlayerType.Mpv)]
    [InlineData(@"C:\Users\alice\scoop\shims\mpv.exe", MediaPlayerType.Mpv)]
    [InlineData("/usr/bin/mpv", MediaPlayerType.Mpv)]
    [InlineData("mpc-hc", MediaPlayerType.Mpc)]
    [InlineData("mpc-hc64.exe", MediaPlayerType.Mpc)]
    [InlineData(@"C:\Program Files (x86)\K-Lite Codec Pack\MPC-HC64\mpc-hc64.exe", MediaPlayerType.Mpc)]
    [InlineData(@"C:\Program Files\MPC-BE x64\MPC-BE64.EXE", MediaPlayerType.Mpc)]
    [InlineData("mpc-be", MediaPlayerType.Mpc)]
    public void DetectKnownPlayerType_RecognizesKnownPlayerExecutables(string executablePath, MediaPlayerType expected)
    {
        var detected = PlayerProcessLauncher.DetectKnownPlayerType(executablePath);

        Assert.Equal(expected, detected);
    }

    [Theory]
    [InlineData(@"C:\Program Files\DAUM\PotPlayer\PotPlayerMini64.exe")]
    [InlineData(@"C:\Program Files\Windows Media Player\wmplayer.exe")]
    [InlineData(@"C:\Tools\my-custom-player.exe")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void DetectKnownPlayerType_ReturnsNullForUnknownOrEmptyExecutables(string? executablePath)
    {
        Assert.Null(PlayerProcessLauncher.DetectKnownPlayerType(executablePath));
    }

    [Theory]
    [InlineData(@"""C:\Program Files\VideoLAN\VLC\vlc.exe"" --started-from-file ""%1""", @"C:\Program Files\VideoLAN\VLC\vlc.exe", MediaPlayerType.Vlc)]
    [InlineData(@"""C:\Program Files (x86)\K-Lite Codec Pack\MPC-HC64\mpc-hc64.exe"" ""%1""", @"C:\Program Files (x86)\K-Lite Codec Pack\MPC-HC64\mpc-hc64.exe", MediaPlayerType.Mpc)]
    [InlineData(@"C:\Tools\mpv\mpv.exe ""%1""", @"C:\Tools\mpv\mpv.exe", MediaPlayerType.Mpv)]
    [InlineData(@"C:\Program Files\mpv\mpv.exe %1", @"C:\Program Files\mpv\mpv.exe", MediaPlayerType.Mpv)]
    public void ExtractExecutableFromShellCommand_ExtractsPathAndDetectsKnownPlayer(
        string shellCommand,
        string expectedExe,
        MediaPlayerType expectedPlayerType)
    {
        var extracted = PlayerProcessLauncher.ExtractExecutableFromShellCommand(shellCommand);

        Assert.Equal(expectedExe, extracted);
        Assert.Equal(expectedPlayerType, PlayerProcessLauncher.DetectKnownPlayerType(extracted));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\"\"")]
    [InlineData("\"unterminated")]
    public void ExtractExecutableFromShellCommand_ReturnsNullForInvalidCommands(string? shellCommand)
    {
        Assert.Null(PlayerProcessLauncher.ExtractExecutableFromShellCommand(shellCommand));
    }

    [Fact]
    public void StartPositionFormatting_UsesInvariantCulture_EvenUnderArabicCulture()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ar-SA");

            var media = @"C:\Movies\Film.mkv";
            var vlcArgs = PlayerProcessLauncher.BuildArguments(media, 1234.9, MediaPlayerType.Vlc);
            var mpvArgs = PlayerProcessLauncher.BuildArguments(media, 1234.9, MediaPlayerType.Mpv);
            var mpcArgs = PlayerProcessLauncher.BuildArguments(media, 1234.9, MediaPlayerType.Mpc);
            var vlcTrackArgs = PlayerProcessLauncher.BuildVlcTrackingArguments(media, 1234.9, 14589, "pw");
            var mpvTrackArgs = PlayerProcessLauncher.BuildMpvTrackingArguments(media, 1234.9, "pipe_1");

            Assert.Contains("--start-time=1234", vlcArgs, StringComparison.Ordinal);
            Assert.Contains("--start=1234", mpvArgs, StringComparison.Ordinal);
            Assert.Contains("/startpos 00:20:34", mpcArgs, StringComparison.Ordinal);
            Assert.Contains("--start-time=1234", vlcTrackArgs, StringComparison.Ordinal);
            Assert.Contains("--http-port=14589", vlcTrackArgs, StringComparison.Ordinal);
            Assert.Contains("--start=1234", mpvTrackArgs, StringComparison.Ordinal);

            foreach (var argLine in new[] { vlcArgs, mpvArgs, mpcArgs, vlcTrackArgs, mpvTrackArgs })
            {
                Assert.DoesNotContain(argLine, ch => ch >= '\u0660' && ch <= '\u0669');
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    [Fact]
    public void GetMpcCandidatePaths_IncludesKLiteCodecPackAndStandardPaths()
    {
        var candidates = PlayerProcessLauncher.GetMpcCandidatePaths(
            programFiles: @"C:\Program Files",
            programFilesX86: @"C:\Program Files (x86)")
            .Select(p => p.Replace('/', '\\'))
            .ToArray();

        Assert.Contains(@"C:\Program Files (x86)\K-Lite Codec Pack\MPC-HC64\mpc-hc64.exe", candidates);
        Assert.Contains(@"C:\Program Files (x86)\K-Lite Codec Pack\MPC-HC\mpc-hc.exe", candidates);
        Assert.Contains(@"C:\Program Files\K-Lite Codec Pack\MPC-HC64\mpc-hc64.exe", candidates);
        Assert.Contains(@"C:\Program Files\MPC-BE x64\mpc-be64.exe", candidates);
        Assert.Contains(@"C:\Program Files\MPC-HC\mpc-hc64.exe", candidates);
    }

    [Fact]
    public void GetMpvCandidatePaths_IncludesScoopChocolateyLocalProgramsAndPathEntries()
    {
        var pathEnv = @"D:\Portable\mpv;C:\Tools\bin";
        var candidates = PlayerProcessLauncher.GetMpvCandidatePaths(
            programFiles: @"C:\Program Files",
            localAppData: @"C:\Users\alice\AppData\Local",
            userProfile: @"C:\Users\alice",
            programData: @"C:\ProgramData",
            pathEnv: pathEnv,
            pathSeparator: ';')
            .Select(p => p.Replace('/', '\\'))
            .ToArray();

        Assert.Contains(@"C:\Users\alice\scoop\shims\mpv.exe", candidates);
        Assert.Contains(@"C:\ProgramData\chocolatey\bin\mpv.exe", candidates);
        Assert.Contains(@"C:\Users\alice\AppData\Local\Programs\mpv\mpv.exe", candidates);
        Assert.Contains(@"D:\Portable\mpv\mpv.exe", candidates);
        Assert.Contains(@"C:\Tools\bin\mpv.exe", candidates);
    }
}
