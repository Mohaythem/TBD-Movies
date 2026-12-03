using System.Collections.Concurrent;
using System.ComponentModel;
using TBDMovies.Application.External;
using TBDMovies.Domain.Library.Availability;
using TBDMovies.Domain.Media.Discovery;
using TBDMovies.FileSystem.Discovery;
using TBDMovies.FileSystem.Inspection;
using Xunit;

namespace TBDMovies.Tests.FileSystem;

public sealed class NetworkHardeningTests
{
    [Fact]
    public void Guard_times_out_a_hung_network_read_and_does_not_start_a_second_read_on_same_share()
    {
        using var release = new ManualResetEventSlim(false);
        var guard = new NetworkReadGuard(TimeSpan.FromMilliseconds(80));
        var started = 0;

        var result = guard.Execute(
            @"\\server\share\movie.mkv",
            () => { Interlocked.Increment(ref started); release.Wait(); return true; },
            () => false);

        Assert.False(result);
        Assert.Equal(1, started);

        var second = guard.Execute(
            @"\\server\share\other.mkv",
            () => { Interlocked.Increment(ref started); return true; },
            () => false);

        Assert.False(second);
        Assert.Equal(1, started);
        release.Set();
    }

    [Fact]
    public async Task Guard_uses_one_busy_slot_for_canonical_and_extended_unc_spellings()
    {
        using var release = new ManualResetEventSlim(false);
        var guard = new NetworkReadGuard(TimeSpan.FromMilliseconds(80), maxConcurrencyPerShare: 1);
        var started = 0;
        var first = Task.Run(() => guard.Execute(
            @"\\server\share\movie.mkv",
            () => { Interlocked.Increment(ref started); release.Wait(); return true; },
            () => false));

        SpinWait.SpinUntil(() => Volatile.Read(ref started) == 1, TimeSpan.FromSeconds(1));
        var second = guard.Execute(
            @"\\?\UNC\server\share\other.mkv",
            () => { Interlocked.Increment(ref started); return true; },
            () => false);

        Assert.False(second);
        Assert.Equal(1, started);
        release.Set();
        await first.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void Guard_does_not_apply_network_timeout_to_local_paths_and_preserves_read_exception()
    {
        var guard = new NetworkReadGuard(TimeSpan.FromMilliseconds(20));
        var ran = false;
        Assert.Equal(42, guard.Execute(@"C:\media\movie.mkv", () => { ran = true; return 42; }, () => 0));
        Assert.True(ran);

        var expected = new InvalidOperationException("probe");
        var actual = Assert.Throws<InvalidOperationException>(() => guard.Execute(
            @"\\server\share\movie.mkv", () => throw expected, () => 0));
        Assert.Same(expected, actual);
    }

    [Fact]
    public async Task Guard_recovers_after_timed_out_read_and_allows_sequential_reads()
    {
        using var release = new ManualResetEventSlim(false);
        var guard = new NetworkReadGuard(TimeSpan.FromMilliseconds(40));
        var holder = Task.Run(() => guard.Execute(@"\\server\share\hung.mkv", () => { release.Wait(); return true; }, () => false));
        Assert.False(await holder);
        release.Set();

        Assert.True(SpinWait.SpinUntil(() => guard.Execute(@"\\server\share\ok.mkv", () => true, () => false), TimeSpan.FromSeconds(1)));
        for (var i = 0; i < 4; i++)
            Assert.True(guard.Execute(@"\\server\share\ok.mkv", () => true, () => false));
    }

    [Fact]
    public void Availability_inspector_classifies_present_missing_and_unavailable_without_network_io()
    {
        var root = @"\\server\share\";
        var existing = root + "present.mkv";
        var absent = root + "absent.mkv";
        var attrs = new ConcurrentDictionary<string, FileAttributes>(StringComparer.OrdinalIgnoreCase)
        {
            [root] = FileAttributes.Directory,
            [root.TrimEnd('\\')] = FileAttributes.Directory,
            [existing] = FileAttributes.Normal
        };
        var inspector = new AvailabilityInspector(
            new NetworkReadGuard(TimeSpan.FromMilliseconds(100)),
            path => attrs.TryGetValue(path, out var value) ? value : throw new FileNotFoundException(path),
            _ => new MediaFileIdentity(100, 1, 1, 0, 0),
            _ => { });

        Assert.Equal(AvailabilityInspectionStatus.Present, inspector.Inspect(existing).Status);
        Assert.Equal(AvailabilityInspectionStatus.Missing, inspector.Inspect(absent).Status);

        var offlineInspector = new AvailabilityInspector(
            new NetworkReadGuard(TimeSpan.FromMilliseconds(100)),
            _ => throw new IOException("share offline"),
            _ => throw new InvalidOperationException(),
            _ => { });
        Assert.Equal(AvailabilityInspectionStatus.StorageUnavailable, offlineInspector.Inspect(existing).Status);
    }

    [Fact]
    public void Availability_inspector_preserves_a_present_share_as_error_when_identity_probe_fails()
    {
        var root = @"\\server\share\";
        var path = root + "present.mkv";
        var inspector = new AvailabilityInspector(
            new NetworkReadGuard(TimeSpan.FromMilliseconds(100)),
            candidate => candidate.EndsWith(@"share\", StringComparison.OrdinalIgnoreCase)
                || candidate.EndsWith(@"share", StringComparison.OrdinalIgnoreCase)
                ? FileAttributes.Directory
                : FileAttributes.Normal,
            _ => throw new Win32Exception(5),
            _ => { });

        var inspection = inspector.Inspect(path);

        Assert.Equal(AvailabilityInspectionStatus.Error, inspection.Status);
        Assert.Equal(nameof(Win32Exception), inspection.ErrorCode);
    }

    [Fact]
    public void Availability_inspector_treats_native_share_probe_failure_as_storage_unavailable()
    {
        var path = @"\\server\share\movie.mkv";
        var inspector = new AvailabilityInspector(
            new NetworkReadGuard(TimeSpan.FromMilliseconds(100)),
            _ => throw new Win32Exception(53),
            _ => throw new InvalidOperationException(),
            _ => { });

        Assert.Equal(AvailabilityInspectionStatus.StorageUnavailable, inspector.Inspect(path).Status);
        Assert.False(inspector.IsStorageAvailable(path));
    }

    [Fact]
    public async Task Media_file_actions_do_not_launch_for_missing_or_unavailable_storage()
    {
        var launched = 0;
        var inspector = new FakeInspector
        {
            Status = AvailabilityInspectionStatus.Missing
        };
        var actions = new MediaFileActions(inspector, (_, _) => Interlocked.Increment(ref launched));
        var path = @"\\server\share\movie.mkv";

        var missing = await actions.OpenFileAsync(path);
        Assert.Equal(AvailabilityInspectionStatus.Missing, missing.Status);

        inspector.Status = AvailabilityInspectionStatus.StorageUnavailable;
        var unavailable = await actions.OpenContainingFolderAsync(path);
        Assert.Equal(AvailabilityInspectionStatus.StorageUnavailable, unavailable.Status);
        Assert.Equal(0, launched);
    }

    [Fact]
    public async Task Media_file_actions_honor_cancellation_before_launch()
    {
        var launched = 0;
        var tokenSource = new CancellationTokenSource();
        tokenSource.Cancel();
        var actions = new MediaFileActions(new FakeInspector { Status = AvailabilityInspectionStatus.Present },
            (_, _) => Interlocked.Increment(ref launched));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => actions.OpenFileAsync(
            @"\\server\share\movie.mkv", tokenSource.Token));
        Assert.Equal(0, launched);
    }

    [Fact]
    public async Task Media_file_actions_classify_shell_failure_without_launching_again()
    {
        var attempts = 0;
        var actions = new MediaFileActions(new FakeInspector { Status = AvailabilityInspectionStatus.Present },
            (_, _) => { attempts++; throw new Win32Exception(5); });

        var result = await actions.OpenFileAsync(@"\\server\share\movie.mkv");

        Assert.Equal(AvailabilityInspectionStatus.Error, result.Status);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task Media_file_actions_cancel_during_inspection_before_launch()
    {
        using var cancellation = new CancellationTokenSource();
        var launched = 0;
        var inspector = new FakeInspector { Status = AvailabilityInspectionStatus.Present };
        inspector.BeforeReturn = () => cancellation.Cancel();
        var actions = new MediaFileActions(inspector, (_, _) => Interlocked.Increment(ref launched));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => actions.OpenFileAsync(
            @"\\server\share\movie.mkv", cancellation.Token));
        Assert.Equal(0, launched);
    }

    [Fact]
    public void Local_discovery_keeps_healthy_sibling_when_one_child_disappears()
    {
        var root = Path.Combine(Path.GetTempPath(), "tbdmovies-discovery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var healthy = Path.Combine(root, "Healthy Movie.mkv");
        File.WriteAllBytes(healthy, new byte[7]);
        var vanished = Path.Combine(root, "Vanished Movie.mkv");
        try
        {
            var service = new MediaDiscoveryService(
                new NetworkReadGuard(TimeSpan.FromMilliseconds(100)),
                _ => new[] { vanished, healthy },
                path => path == root ? FileAttributes.Directory :
                    path == vanished ? throw new FileNotFoundException(path) : FileAttributes.Normal);

            var results = service.Discover(root, recursive: false);

            Assert.Contains(results, item => item.Path == healthy && item.Classification == DiscoveryClassification.MovieCandidate);
            Assert.Contains(results, item => item.Path == vanished && item.Classification == DiscoveryClassification.Error
                && item.Issue?.Code == DiscoveryErrorCode.Disappeared);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Busy_unc_share_returns_storage_unavailable_without_starting_discovery_io()
    {
        using var release = new ManualResetEventSlim(false);
        var guard = new NetworkReadGuard(TimeSpan.FromMilliseconds(100), maxConcurrencyPerShare: 1);
        var started = 0;
        var holder = Task.Run(() => guard.Execute(
            @"\\server\share\held.mkv",
            () => { Interlocked.Increment(ref started); release.Wait(); return true; },
            () => false));
        SpinWait.SpinUntil(() => Volatile.Read(ref started) == 1, TimeSpan.FromSeconds(1));
        var enumerateCalled = false;
        var service = new MediaDiscoveryService(guard,
            _ => { enumerateCalled = true; return []; },
            _ => throw new InvalidOperationException("network I/O must not run while share is busy"));

        var result = service.Discover(@"\\server\share\", recursive: true);

        Assert.Contains(result, item => item.Classification == DiscoveryClassification.Error
            && item.Issue?.Code == DiscoveryErrorCode.StorageUnavailable);
        Assert.False(enumerateCalled);
        release.Set();
        await holder.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Guard_Allows_Concurrent_Reads_Up_To_Max_On_Healthy_Share()
    {
        ThreadPool.SetMinThreads(16, 16);
        var guard = new NetworkReadGuard(TimeSpan.FromSeconds(10), maxConcurrencyPerShare: 4);
        var inFlight = 0;
        var maxObservedConcurrency = 0;
        using var barrier = new Barrier(4);

        var tasks = Enumerable.Range(1, 4).Select(i => Task.Run(() =>
        {
            return guard.Execute(
                $@"\\server\share\file{i}.mkv",
                () =>
                {
                    var current = Interlocked.Increment(ref inFlight);
                    lock (barrier)
                    {
                        if (current > maxObservedConcurrency)
                            maxObservedConcurrency = current;
                    }
                    barrier.SignalAndWait(TimeSpan.FromSeconds(5));
                    Interlocked.Decrement(ref inFlight);
                    return i;
                },
                () => -1);
        })).ToArray();

        var results = await Task.WhenAll(tasks);

        Assert.All(results, r => Assert.True(r > 0));
        Assert.Equal(4, maxObservedConcurrency);
    }

    [Fact]
    public async Task Guard_Blocks_Fifth_Concurrent_Read_When_All_Slots_Are_Busy()
    {
        ThreadPool.SetMinThreads(16, 16);
        using var release = new ManualResetEventSlim(false);
        using var allStarted = new CountdownEvent(4);
        var guard = new NetworkReadGuard(TimeSpan.FromSeconds(10), maxConcurrencyPerShare: 4);

        var tasks = Enumerable.Range(1, 4).Select(i => Task.Run(() =>
        {
            return guard.Execute(
                $@"\\server\share\held{i}.mkv",
                () =>
                {
                    allStarted.Signal();
                    release.Wait();
                    return true;
                },
                () => false);
        })).ToArray();

        Assert.True(allStarted.Wait(TimeSpan.FromSeconds(10)), "Expected all 4 slots to be acquired within 10 seconds.");

        var fifth = guard.Execute(
            @"\\server\share\overflow.mkv",
            () => true,
            () => false,
            timeoutOverride: TimeSpan.FromMilliseconds(50));

        Assert.False(fifth);

        release.Set();
        var results = await Task.WhenAll(tasks);
        Assert.All(results, Assert.True);
    }

    [Fact]
    public void Guard_Detects_Mapped_Network_Drives_Via_DriveTypeProvider()
    {
        var guard = new NetworkReadGuard(
            TimeSpan.FromMilliseconds(50),
            maxConcurrencyPerShare: 4,
            driveTypeProvider: letter => letter == 'Z' ? DriveType.Network : DriveType.Fixed);

        Assert.True(guard.CheckNetworkPath(@"Z:\Movies\file.mkv"));
        Assert.True(guard.CheckNetworkPath(@"\\?\Z:\Movies\file.mkv"));
        Assert.False(guard.CheckNetworkPath(@"C:\Movies\file.mkv"));
        Assert.False(guard.CheckNetworkPath(@"D:\Media\file.mkv"));

        using var release = new ManualResetEventSlim(false);
        var started = 0;
        var timedOut = guard.Execute(
            @"Z:\Movies\hung.mkv",
            () => { Interlocked.Increment(ref started); release.Wait(); return true; },
            () => false);

        Assert.False(timedOut);
        Assert.Equal(1, started);
        release.Set();
    }

    [Fact]
    public async Task Guard_Hung_Tasks_Tracked_Independently_Without_Race_Condition()
    {
        using var release1 = new ManualResetEventSlim(false);
        using var release2 = new ManualResetEventSlim(false);
        var guard = new NetworkReadGuard(TimeSpan.FromMilliseconds(50), maxConcurrencyPerShare: 4);

        var task1 = Task.Run(() => guard.Execute(
            @"\\server\share\task1.mkv",
            () => { release1.Wait(); return 1; },
            () => -1));

        var task2 = Task.Run(() => guard.Execute(
            @"\\server\share\task2.mkv",
            () => { release2.Wait(); return 2; },
            () => -2));

        Assert.Equal(-1, await task1);
        Assert.Equal(-2, await task2);

        // Task 1 completes in background, but Task 2 is still hung
        release1.Set();
        Thread.Sleep(30);

        // Share must STILL be considered hung because Task 2 is not completed
        var thirdCall = guard.Execute(@"\\server\share\task3.mkv", () => 3, () => -3);
        Assert.Equal(-3, thirdCall);

        // Now Task 2 completes in background
        release2.Set();
        Assert.True(SpinWait.SpinUntil(() => guard.Execute(@"\\server\share\task4.mkv", () => 4, () => -4) == 4, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task Guard_Cancelled_While_Read_In_Flight_Holds_Hung_Task_Until_Completion()
    {
        using var started = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var cancelled = false;
        var guard = new NetworkReadGuard(TimeSpan.FromSeconds(5), maxConcurrencyPerShare: 1);

        var runTask = Task.Run(() => guard.Execute(
            @"\\server\share\cancel_hung.mkv",
            () =>
            {
                started.Set();
                release.Wait();
                return 1;
            },
            () => -1,
            isCancelled: () => Volatile.Read(ref cancelled)));

        Assert.True(started.Wait(TimeSpan.FromSeconds(2)));
        Volatile.Write(ref cancelled, true);

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await runTask);

        // Background read is still in flight; share must fail fast instead of oversubscribing semaphore.
        var concurrentCall = guard.Execute(@"\\server\share\other.mkv", () => 2, () => -2);
        Assert.Equal(-2, concurrentCall);

        release.Set();
        Assert.True(SpinWait.SpinUntil(
            () => guard.Execute(@"\\server\share\after.mkv", () => 3, () => -3) == 3,
            TimeSpan.FromSeconds(2)));
    }

    [Theory]
    [InlineData(@"\\server\share\file.mkv", @"\\SERVER\SHARE")]
    [InlineData(@"\\?\UNC\server\share\sub\file.mkv", @"\\SERVER\SHARE")]
    [InlineData("//server/share/file.mkv", @"\\SERVER\SHARE")]
    [InlineData("//?/UNC/server/share/sub/file.mkv", @"\\SERVER\SHARE")]
    [InlineData(@"Z:\Videos\file.mkv", @"Z:\")]
    [InlineData(@"\\?\Z:\Videos\file.mkv", @"Z:\")]
    [InlineData("//?/Z:/Videos/file.mkv", @"Z:\")]
    public void ShareKey_normalizes_slashes_and_unc_spellings(string path, string expectedKey)
    {
        Assert.Equal(expectedKey, NetworkReadGuard.ShareKey(path));
    }

    private sealed class FakeInspector : IAvailabilityInspector
    {
        public AvailabilityInspectionStatus Status { get; set; }
        public Action? BeforeReturn { get; set; }
        public AvailabilityInspection Inspect(string path)
        {
            BeforeReturn?.Invoke();
            return new(path, Status, Status == AvailabilityInspectionStatus.Present
                ? new MediaFileIdentity(1, 1, 1, 0, 0) : null);
        }
        public bool IsStorageAvailable(string path) => Status != AvailabilityInspectionStatus.StorageUnavailable;
    }
}
