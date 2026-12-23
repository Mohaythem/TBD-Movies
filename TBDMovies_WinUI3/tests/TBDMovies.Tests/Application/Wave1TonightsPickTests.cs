using System;
using System.Collections.Generic;
using System.Linq;
using TBDMovies.Application.Services;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class Wave1TonightsPickTests
{
    private sealed record FakeMediaItem(int Id, string Title, bool HasLocalFile, bool Watched);

    [Fact]
    public void RandomPickSession_EmptyList_ReturnsDefaultAndDisablesReroll()
    {
        var session = new RandomPickSession<string>(Array.Empty<string>());

        Assert.False(session.HasCandidates);
        Assert.False(session.CanReroll);
        Assert.Equal(0, session.TotalCount);
        Assert.Equal(0, session.ShownCount);
        Assert.Equal(0, session.RemainingCount);
        Assert.Null(session.Current);
        Assert.Null(session.Next());
        Assert.Equal(0, session.CycleCount);
    }

    [Fact]
    public void RandomPickSession_SingleCandidate_ReturnsItemAndDisablesReroll()
    {
        var session = new RandomPickSession<string>(new[] { "Dune" });

        Assert.True(session.HasCandidates);
        Assert.False(session.CanReroll);
        Assert.Equal(1, session.TotalCount);

        var first = session.Next();
        Assert.Equal("Dune", first);
        Assert.Equal("Dune", session.Current);
        Assert.Equal(1, session.ShownCount);
        Assert.Equal(0, session.RemainingCount);
        Assert.Equal(1, session.CycleCount);

        var second = session.Next();
        Assert.Equal("Dune", second);
        Assert.Equal(2, session.CycleCount);
    }

    [Fact]
    public void RandomPickSession_ExhaustsAllCandidatesWithoutRepeatingBeforeReset()
    {
        var items = new[] { "A", "B", "C", "D", "E" };
        var rng = new Random(42);
        var session = new RandomPickSession<string>(items, count => rng.Next(count));

        Assert.True(session.CanReroll);

        var cycle1 = new List<string>();
        for (var i = 0; i < items.Length; i++)
        {
            var picked = session.Next();
            Assert.NotNull(picked);
            cycle1.Add(picked!);
            Assert.Equal(i + 1, session.ShownCount);
            Assert.Equal(items.Length - (i + 1), session.RemainingCount);
            Assert.Equal(1, session.CycleCount);
        }

        Assert.Equal(items.Length, cycle1.Distinct().Count());
        Assert.Equal(items.OrderBy(x => x), cycle1.OrderBy(x => x));

        // Cycle 2 resets cleanly, avoids immediate back-to-back repeat, and visits all items again.
        var lastOfCycle1 = cycle1[^1];
        var cycle2 = new List<string>();
        for (var i = 0; i < items.Length; i++)
        {
            var picked = session.Next();
            Assert.NotNull(picked);
            cycle2.Add(picked!);
            Assert.Equal(2, session.CycleCount);
        }

        Assert.NotEqual(lastOfCycle1, cycle2[0]);
        Assert.Equal(items.Length, cycle2.Distinct().Count());
        Assert.Equal(items.OrderBy(x => x), cycle2.OrderBy(x => x));
    }

    [Fact]
    public void RandomPickSession_TwoCandidates_NeverRepeatsBackToBackAcrossCycleBoundary()
    {
        var items = new[] { "Alpha", "Beta" };
        // Always choose index 0 deterministically; session must still avoid back-to-back repeat on reset.
        var session = new RandomPickSession<string>(items, _ => 0);

        var first = session.Next();
        var second = session.Next();
        var third = session.Next();
        var fourth = session.Next();

        Assert.Equal("Alpha", first);
        Assert.Equal("Beta", second);
        Assert.Equal("Alpha", third);
        Assert.Equal("Beta", fourth);
        Assert.Equal(2, session.CycleCount);
    }

    [Fact]
    public void RandomPickSession_Reset_ClearsProgressAndRestartsFromCycleZero()
    {
        var session = new RandomPickSession<string>(new[] { "One", "Two", "Three" }, _ => 0);

        Assert.Equal("One", session.Next());
        Assert.Equal("Two", session.Next());
        Assert.Equal(2, session.ShownCount);
        Assert.Equal(1, session.RemainingCount);

        session.Reset();

        Assert.Null(session.Current);
        Assert.Equal(0, session.CycleCount);
        Assert.Equal(0, session.RemainingCount);
        Assert.Equal("One", session.Next());
        Assert.Equal(1, session.CycleCount);
        Assert.Equal(1, session.ShownCount);
    }

    [Fact]
    public void RandomPickSession_SnapshotsInputList_ExternalMutationsDoNotAffectSession()
    {
        var mutable = new List<string> { "First", "Second" };
        var session = new RandomPickSession<string>(mutable, _ => 0);

        mutable.Clear();
        mutable.Add("Mutated");

        Assert.Equal(2, session.TotalCount);
        Assert.Equal("First", session.Next());
        Assert.Equal("Second", session.Next());
    }

    [Fact]
    public void RandomPickCandidates_SelectForLibrary_PrefersUnwatchedLocalOverWatchedAndCloud()
    {
        var displayed = new[]
        {
            new FakeMediaItem(1, "Watched Local", HasLocalFile: true, Watched: true),
            new FakeMediaItem(2, "Unwatched Cloud", HasLocalFile: false, Watched: false),
            new FakeMediaItem(3, "Unwatched Local", HasLocalFile: true, Watched: false),
            new FakeMediaItem(4, "Watched Cloud", HasLocalFile: false, Watched: true),
        };

        var result = RandomPickCandidates.SelectForLibrary(displayed, x => x.HasLocalFile, x => x.Watched);

        Assert.Single(result);
        Assert.Equal(3, result[0].Id);
    }

    [Fact]
    public void RandomPickCandidates_SelectForLibrary_FallsBackToWatchedLocalWhenNoUnwatchedLocal()
    {
        var displayed = new[]
        {
            new FakeMediaItem(1, "Watched Local 1", HasLocalFile: true, Watched: true),
            new FakeMediaItem(2, "Unwatched Cloud", HasLocalFile: false, Watched: false),
            new FakeMediaItem(3, "Watched Local 2", HasLocalFile: true, Watched: true),
        };

        var result = RandomPickCandidates.SelectForLibrary(displayed, x => x.HasLocalFile, x => x.Watched);

        Assert.Equal(new[] { 1, 3 }, result.Select(x => x.Id).ToArray());
    }

    [Fact]
    public void RandomPickCandidates_SelectForLibrary_FallsBackToUnwatchedCloudWhenNoLocalFiles()
    {
        var displayed = new[]
        {
            new FakeMediaItem(1, "Watched Cloud", HasLocalFile: false, Watched: true),
            new FakeMediaItem(2, "Unwatched Cloud 1", HasLocalFile: false, Watched: false),
            new FakeMediaItem(3, "Unwatched Cloud 2", HasLocalFile: false, Watched: false),
        };

        var result = RandomPickCandidates.SelectForLibrary(displayed, x => x.HasLocalFile, x => x.Watched);

        Assert.Equal(new[] { 2, 3 }, result.Select(x => x.Id).ToArray());
    }

    [Fact]
    public void RandomPickCandidates_SelectForList_FiltersOutWatchedItems()
    {
        var items = new[]
        {
            new FakeMediaItem(1, "Watched Movie", HasLocalFile: true, Watched: true),
            new FakeMediaItem(2, "Unwatched Cloud", HasLocalFile: false, Watched: false),
            new FakeMediaItem(3, "Unwatched Local", HasLocalFile: true, Watched: false),
        };

        var result = RandomPickCandidates.SelectForList(items, x => x.Watched);

        Assert.Equal(new[] { 2, 3 }, result.Select(x => x.Id).ToArray());
    }
}
