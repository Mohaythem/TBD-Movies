using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TBDMovies.Application.Services;

namespace TBDMovies.FileSystem.Inspection;

/// <summary>Bounds synchronous filesystem calls against a network share.</summary>
public sealed class NetworkStorageUnavailableException : IOException
{
    public NetworkStorageUnavailableException(string path)
        : base($"Network storage is unavailable: {path}") { }
}

public sealed class NetworkReadGuard
{
    public static NetworkReadGuard Shared { get; } = new();

    private sealed class ShareState
    {
        public SemaphoreSlim Semaphore { get; }

        /// <summary>Reads that exceeded their execution deadline, mapped to the timestamp they were marked hung.</summary>
        public ConcurrentDictionary<Task, long> HungTasks { get; } = new();

        /// <summary>1 while a post-poison probe read is in flight; only one probe per share at a time.</summary>
        public int ProbeInFlight;

        /// <summary>Timestamp of the most recent probe attempt (0 = never).</summary>
        public long LastProbeTimestamp;

        public ShareState(int maxConcurrency)
        {
            Semaphore = new SemaphoreSlim(maxConcurrency, maxConcurrency);
        }
    }

    private readonly TimeSpan _timeout;
    private readonly int _maxConcurrencyPerShare;
    private readonly Func<char, DriveType>? _driveTypeProvider;
    private readonly ConcurrentDictionary<string, ShareState> _shares = new(StringComparer.OrdinalIgnoreCase);

    public NetworkReadGuard(
        TimeSpan? timeout = null,
        int maxConcurrencyPerShare = 4,
        Func<char, DriveType>? driveTypeProvider = null)
    {
        _timeout = timeout ?? TimeSpan.FromSeconds(2);
        if (_timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        if (maxConcurrencyPerShare <= 0) throw new ArgumentOutOfRangeException(nameof(maxConcurrencyPerShare));
        _maxConcurrencyPerShare = maxConcurrencyPerShare;
        _driveTypeProvider = driveTypeProvider;
    }

    public T Execute<T>(string path, Func<T> read, Func<T> unavailable, Func<bool>? isCancelled = null, TimeSpan? timeoutOverride = null)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(unavailable);
        if (isCancelled?.Invoke() == true) throw new OperationCanceledException();

        // NOTE: anything the classifier calls "local" runs inline and unbounded by design
        // (a local disk read must not be abandoned mid-flight). Classifier false negatives
        // (disconnected non-persistent mapped drive, junction to a UNC share, cloud
        // placeholder hydration) therefore still hang on the caller thread; that is a
        // classifier limitation, not something this guard can bound after the fact.
        if (!IsNetworkPath(path, _driveTypeProvider))
        {
            var local = read();
            if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
            return local;
        }

        var share = ShareKey(path);
        var shareState = _shares.GetOrAdd(share, _ => new ShareState(_maxConcurrencyPerShare));

        // A non-positive override is a caller bug; fall back to the guard timeout instead of
        // instantly reporting every share unavailable. Cap absurd values so the tick math
        // below cannot overflow.
        var effectiveTimeout = timeoutOverride is { } requested && requested > TimeSpan.Zero
            ? requested
            : _timeout;
        if (effectiveTimeout > TimeSpan.FromMinutes(10))
            effectiveTimeout = TimeSpan.FromMinutes(10);
        var timeoutTicks = (long)(effectiveTimeout.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);

        // Hung-poison with expiry: while a share has hung reads, fail fast to protect the
        // thread pool — but not forever. Once the oldest hung read is older than the probe
        // interval, let exactly one trial read through; if it succeeds the share has proven
        // itself alive (e.g. the NAS finished spinning up) and the poison is lifted even
        // though the original syscall is still outstanding. Without this, one slow read
        // blacklisted a healthy share until the hung syscall returned, which on a dead
        // share is the full SMB timeout or longer, with no way to discover recovery.
        var probeIntervalTicks = Math.Max(
            timeoutTicks * 4,
            (long)(TimeSpan.FromMilliseconds(250).TotalSeconds * System.Diagnostics.Stopwatch.Frequency));
        var isProbe = false;
        var hungTimestamps = shareState.HungTasks.Values.ToArray();
        if (hungTimestamps.Length > 0)
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            var oldestHung = hungTimestamps.Min();
            var lastProbe = Volatile.Read(ref shareState.LastProbeTimestamp);
            var probeDue = now - oldestHung >= probeIntervalTicks
                && (lastProbe == 0 || now - lastProbe >= probeIntervalTicks);
            if (!probeDue
                || Interlocked.CompareExchange(ref shareState.ProbeInFlight, 1, 0) != 0)
            {
                return unavailable();
            }

            // LastProbeTimestamp is stamped when the probe actually starts
            // executing (below), or when it gives up waiting for a slot
            // (audit 2026-12-31 A-M3): stamping at claim time would suppress
            // recovery for a full interval even if a slot freed immediately,
            // but never stamping a slot-starved probe made every following
            // caller a new probe that blocked for the full queue timeout
            // instead of failing fast.
            isProbe = true;
        }

        try
        {
            // Queue wait and execution get separate deadlines: time spent waiting for a
            // concurrency slot must not burn the read's own timeout, or parallel checks
            // over a healthy share report spurious StorageUnavailable without ever
            // starting I/O. Worst case a call now waits up to 2x the timeout in total.
            var queueStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            var acquired = false;
            while (!acquired)
            {
                if (!isProbe && !shareState.HungTasks.IsEmpty)
                {
                    return unavailable();
                }

                var elapsed = System.Diagnostics.Stopwatch.GetTimestamp() - queueStarted;
                if (elapsed >= timeoutTicks)
                {
                    // Audit 2026-12-31 A-M3: a probe that never got a slot
                    // (all slots held by hung reads) still counts as the
                    // probe attempt for this interval. Stamp the give-up
                    // moment so following callers fail fast until the next
                    // probe is due — at most one interval later, so recovery
                    // is never suppressed beyond that.
                    if (isProbe)
                    {
                        Volatile.Write(
                            ref shareState.LastProbeTimestamp,
                            System.Diagnostics.Stopwatch.GetTimestamp());
                    }

                    return unavailable();
                }

                if (isCancelled?.Invoke() == true) throw new OperationCanceledException();

                var remainingMs = Math.Max(1, (int)((timeoutTicks - elapsed) * 1000L / System.Diagnostics.Stopwatch.Frequency));
                var sliceMs = Math.Min(50, remainingMs);

                acquired = shareState.Semaphore.Wait(sliceMs);
            }

            var slotReleased = false;
            Task<T>? task = null;
            try
            {
                if (isCancelled?.Invoke() == true) throw new OperationCanceledException();

                var executionStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                if (isProbe)
                {
                    Volatile.Write(ref shareState.LastProbeTimestamp, executionStarted);
                }

                task = Task.Run(read);

                while (!task.IsCompleted)
                {
                    var elapsed = System.Diagnostics.Stopwatch.GetTimestamp() - executionStarted;
                    if (elapsed >= timeoutTicks)
                    {
                        MarkHung(shareState, task);
                        slotReleased = true;
                        return unavailable();
                    }

                    if (isCancelled?.Invoke() == true)
                    {
                        MarkHung(shareState, task);
                        slotReleased = true;
                        throw new OperationCanceledException();
                    }

                    var remainingMs = Math.Max(1, Math.Min(50, (int)((timeoutTicks - elapsed) * 1000L / System.Diagnostics.Stopwatch.Frequency)));
                    try
                    {
                        task.Wait(remainingMs);
                    }
                    catch (AggregateException) when (task.IsCompleted)
                    {
                        break;
                    }
                }

                if (isProbe && !task.IsCanceled)
                {
                    // The share answered a real read — success OR an ordinary fault
                    // (file deleted, access denied) both prove it is responding, so
                    // lift the poison either way. Only a probe timeout (handled in
                    // the loop above) or cancellation keeps it. The still-hung
                    // reads keep holding their semaphore slots until they return, so
                    // concurrency stays bounded; their continuations simply find
                    // nothing left to remove.
                    shareState.HungTasks.Clear();
                }

                if (isCancelled?.Invoke() == true)
                {
                    if (task.IsFaulted) _ = task.Exception;
                    throw new OperationCanceledException();
                }

                return task.GetAwaiter().GetResult();
            }
            finally
            {
                if (!slotReleased)
                {
                    shareState.Semaphore.Release();
                }
            }
        }
        finally
        {
            if (isProbe)
            {
                Interlocked.Exchange(ref shareState.ProbeInFlight, 0);
            }
        }
    }

    private static void MarkHung(ShareState shareState, Task task)
    {
        shareState.HungTasks[task] = System.Diagnostics.Stopwatch.GetTimestamp();

        _ = task.ContinueWith(t =>
        {
            _ = t.Exception;
            shareState.HungTasks.TryRemove(t, out _);
            shareState.Semaphore.Release();
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    public bool CheckNetworkPath(string path) => IsNetworkPath(path, _driveTypeProvider);

    public static bool IsNetworkPath(string path) => NetworkPathClassifier.IsNetworkPath(path);

    public static bool IsNetworkPath(string path, Func<char, DriveType>? driveTypeProvider) =>
        NetworkPathClassifier.IsNetworkPath(path, driveTypeProvider);

    public static bool TryExtractDriveLetter(string path, out char driveLetter) =>
        NetworkPathClassifier.TryExtractDriveLetter(path, out driveLetter);

    public static string ShareKey(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;

        if (TryExtractDriveLetter(path, out var driveLetter))
        {
            return $"{char.ToUpperInvariant(driveLetter)}:\\";
        }

        var normalized = path.Trim().Replace('/', '\\');
        if (normalized.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith(@"\\.\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            normalized = @"\\" + normalized[8..];
        }

        var parts = normalized.TrimStart('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? $@"\\{parts[0]}\{parts[1]}".ToUpperInvariant() : normalized.ToUpperInvariant();
    }
}
