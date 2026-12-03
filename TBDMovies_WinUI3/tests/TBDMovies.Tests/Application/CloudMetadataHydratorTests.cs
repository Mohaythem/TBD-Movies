using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using TBDMovies.Application.Services;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class CloudMetadataHydratorTests
{
    [Fact]
    public async Task EnqueueAndDrain_DeduplicatesItems_SurvivesErrors_AndNotifiesOnce()
    {
        var hydratedMovies = new ConcurrentBag<int>();
        var hydratedShows = new ConcurrentBag<int>();
        var batchNotifications = 0;

        using var hydrator = new CloudMetadataHydrator(
            hydrateMovieAsync: (id, _) =>
            {
                if (id == 99) throw new InvalidOperationException("transient tmdb failure");
                hydratedMovies.Add(id);
                return Task.FromResult(true);
            },
            hydrateShowAsync: (id, _) =>
            {
                hydratedShows.Add(id);
                return Task.FromResult(true);
            },
            onBatchCompleted: () => Interlocked.Increment(ref batchNotifications),
            maxConcurrency: 2);

        hydrator.Enqueue(isShow: false, 0);
        hydrator.Enqueue(isShow: false, -1);
        hydrator.Enqueue(isShow: false, 10);
        hydrator.Enqueue(isShow: false, 10);
        hydrator.Enqueue(isShow: false, 99);
        hydrator.Enqueue(isShow: true, 20);
        hydrator.Enqueue(isShow: true, 20);

        Assert.Equal(3, hydrator.PendingCount);

        await hydrator.DrainAsync();

        Assert.Equal(0, hydrator.PendingCount);
        Assert.Single(hydratedMovies, 10);
        Assert.Single(hydratedShows, 20);
        Assert.Equal(1, batchNotifications);
    }

    [Fact]
    public async Task DrainAsync_EmptyOrAllFailed_DoesNotFireBatchCompleted()
    {
        var batchNotifications = 0;
        using var hydrator = new CloudMetadataHydrator(
            hydrateMovieAsync: (_, _) => Task.FromResult(false),
            hydrateShowAsync: (_, _) => Task.FromResult(false),
            onBatchCompleted: () => Interlocked.Increment(ref batchNotifications));

        await hydrator.DrainAsync();
        hydrator.Enqueue(isShow: false, 5);
        await hydrator.DrainAsync();

        Assert.Equal(0, batchNotifications);
    }

    [Fact]
    public async Task DrainAsync_Cancellation_StopsCleanlyWithoutThrowing()
    {
        using var cts = new CancellationTokenSource();
        var count = 0;
        using var hydrator = new CloudMetadataHydrator(
            hydrateMovieAsync: (id, ct) =>
            {
                Interlocked.Increment(ref count);
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(true);
            },
            hydrateShowAsync: (_, _) => Task.FromResult(true),
            maxConcurrency: 1);

        hydrator.Enqueue(isShow: false, 1);
        hydrator.Enqueue(isShow: false, 2);

        await hydrator.DrainAsync(cts.Token);
        Assert.Equal(1, count);
    }
}
