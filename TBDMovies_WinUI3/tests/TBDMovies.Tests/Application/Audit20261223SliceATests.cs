using System;
using TBDMovies.Domain.Playback;
using TBDMovies.FileSystem.Playback;
using Xunit;

namespace TBDMovies.Tests.Application;

/// <summary>
/// Slice A audit 2026-12-23: a corrupt (NaN/Infinity) saved playback position must never
/// reach the player argv or TimeSpan.FromSeconds.
/// </summary>
public sealed class Audit20261223SliceATests
{
    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(-5)]
    public void FormatHms_NonFiniteOrNegative_ReturnsZero(double seconds)
    {
        Assert.Equal("00:00:00", PlayerProcessLauncher.FormatHms(seconds));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void BuildArguments_NonFiniteStart_OmitsStartArgument(double seconds)
    {
        var vlc = PlayerProcessLauncher.BuildArguments(@"C:\Movies\film.mkv", seconds, MediaPlayerType.Vlc);
        var mpv = PlayerProcessLauncher.BuildArguments(@"C:\Movies\film.mkv", seconds, MediaPlayerType.Mpv);
        var mpc = PlayerProcessLauncher.BuildArguments(@"C:\Movies\film.mkv", seconds, MediaPlayerType.Mpc);

        Assert.DoesNotContain("NaN", vlc, StringComparison.Ordinal);
        Assert.DoesNotContain("Infinity", vlc, StringComparison.Ordinal);
        Assert.DoesNotContain("--start", mpv, StringComparison.Ordinal);
        Assert.DoesNotContain("/startpos", mpc, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void TrackingArguments_NonFiniteStart_OmitStartArgument(double seconds)
    {
        var vlc = PlayerProcessLauncher.BuildVlcTrackingArguments(@"C:\Movies\film.mkv", seconds, 12345, "secret");
        var mpv = PlayerProcessLauncher.BuildMpvTrackingArguments(@"C:\Movies\film.mkv", seconds, "tbd_mpv_test");

        Assert.DoesNotContain("--start-time", vlc, StringComparison.Ordinal);
        Assert.DoesNotContain("--start=", mpv, StringComparison.Ordinal);
    }
}
