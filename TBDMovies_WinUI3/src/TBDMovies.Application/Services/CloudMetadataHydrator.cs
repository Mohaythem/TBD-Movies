using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TBDMovies.Application.Services;

/// <summary>
/// Bounded-concurrency background hydrator for pending cloud-only movies and TV shows
/// materialized during Trakt sync.
/// </summary>
public sealed class CloudMetadataHydrator : IDisposable
{
    private readonly Func<int, CancellationToken, Task<bool>> _hydrateMovieAsync;
    private readonly Func<int, CancellationToken, Task<bool>> _hydrateShowAsync;
    private readonly Action? _onBatchCompleted;
    private readonly int _maxConcurrency;
    private readonly bool _autoDrainOnEnqueue;
    private readonly Func<CancellationToken>? _drainTokenProvider;
    private readonly Func<bool>? _autoDrainGate;

    private readonly object _gate = new();
    private readonly Queue<(bool IsShow, int Id)> _queue = new();
    private readonly HashSet<(bool IsShow, int Id)> _queued = new();
    private readonly HashSet<(bool IsShow, int Id)> _active = new();
    private bool _isDraining;
    private bool _disposed;

    public CloudMetadataHydrator(
        Func<int, CancellationToken, Task<bool>> hydrateMovieAsync,
        Func<int, CancellationToken, Task<bool>> hydrateShowAsync,
        Action? onBatchCompleted = null,
        int maxConcurrency = 2,
        bool autoDrainOnEnqueue = false,
        Func<CancellationToken>? drainTokenProvider = null,
        Func<bool>? autoDrainGate = null)
    {
        _hydrateMovieAsync = hydrateMovieAsync ?? throw new ArgumentNullException(nameof(hydrateMovieAsync));
        _hydrateShowAsync = hydrateShowAsync ?? throw new ArgumentNullException(nameof(hydrateShowAsync));
        _onBatchCompleted = onBatchCompleted;
        _maxConcurrency = Math.Clamp(maxConcurrency, 1, 8);
        // Audit 2026-12-26 C-M3: items enqueued on view were never drained until
        // the next Trakt sync. Opt-in (default off, preserving the explicit
        // DrainAsync trigger model and its tests): when enabled, Enqueue itself
        // schedules a drain with the owner's lifetime token. Wiring note for
        // AppServices (not owned by this slice): pass autoDrainOnEnqueue: true
        // and drainTokenProvider: () => _cloudHydrationCts?.Token ?? default,
        // or call TriggerCloudHydration() after each Enqueue in Ensure*.
        _autoDrainOnEnqueue = autoDrainOnEnqueue;
        _drainTokenProvider = drainTokenProvider;
        // Review 2026-12-26: auto-drain must respect the same precondition as
        // the explicit trigger (TMDB configured); draining without it consumes
        // the queued item on a NotConfigured failure with no requeue.
        _autoDrainGate = autoDrainGate;
    }

    public int PendingCount
    {
        get
        {
            lock (_gate)
            {
                return _queue.Count;
            }
        }
    }

    public void Enqueue(bool isShow, int id)
    {
        if (id <= 0)
        {
            return;
        }

        var key = (isShow, id);
        lock (_gate)
        {
            if (_disposed || _active.Contains(key) || !_queued.Add(key))
            {
                return;
            }

            _queue.Enqueue(key);
        }

        if (_autoDrainOnEnqueue && (_autoDrainGate is null || _autoDrainGate()))
        {
            // Fire-and-forget, but observed: DrainAsync swallows per-item
            // failures itself; this guard only keeps a scheduling fault from
            // becoming an unobserved task exception.
            var token = _drainTokenProvider?.Invoke() ?? CancellationToken.None;
            _ = Task.Run(async () =>
            {
                try { await DrainAsync(token).ConfigureAwait(false); }
                catch { /* best-effort background hydration */ }
            });
        }
    }

    public async Task DrainAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_disposed || _isDraining || _queue.Count == 0 || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            _isDraining = true;
        }

        // Written by concurrent workers: Interlocked, not a bare bool (C-L2).
        var hydratedAny = 0;
        // Only this call may clear _isDraining, and only while it still owns it:
        // after the atomic exit below a new drain may already have started.
        var ownsDrain = true;
        try
        {
            while (true)
            {
                lock (_gate)
                {
                    if (_disposed || _queue.Count == 0 || cancellationToken.IsCancellationRequested)
                    {
                        // Atomic with the queue check (C-L2 stranded-enqueue
                        // race): an Enqueue landing after this lock either saw
                        // a non-empty queue above (loop continues) or arrives
                        // after _isDraining is false, so the next DrainAsync /
                        // auto-drain can acquire ownership. Previously the flag
                        // cleared later in finally, stranding such items.
                        _isDraining = false;
                        ownsDrain = false;
                        break;
                    }
                }

                var workers = new Task[_maxConcurrency];
                for (var i = 0; i < workers.Length; i++)
                {
                    workers[i] = Task.Run(async () =>
                    {
                        while (!cancellationToken.IsCancellationRequested)
                        {
                            (bool IsShow, int Id) item;
                            lock (_gate)
                            {
                                if (_disposed || _queue.Count == 0)
                                {
                                    return;
                                }

                                item = _queue.Dequeue();
                                _queued.Remove(item);
                                _active.Add(item);
                            }

                            try
                            {
                                var hydrated = item.IsShow
                                    ? await _hydrateShowAsync(item.Id, cancellationToken).ConfigureAwait(false)
                                    : await _hydrateMovieAsync(item.Id, cancellationToken).ConfigureAwait(false);
                                if (hydrated)
                                {
                                    Interlocked.Exchange(ref hydratedAny, 1);
                                }
                            }
                            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                            {
                                // C-L2: a cancelled in-flight item was dequeued
                                // and lost. Requeue it (unless disposed) so a
                                // later drain with a live token can retry it.
                                lock (_gate)
                                {
                                    if (!_disposed && _queued.Add(item))
                                    {
                                        _queue.Enqueue(item);
                                    }
                                }
                                throw;
                            }
                            catch
                            {
                                // Best-effort background hydration; continue with remaining items.
                            }
                            finally
                            {
                                lock (_gate)
                                {
                                    _active.Remove(item);
                                }
                            }
                        }
                    }, cancellationToken);
                }

                await Task.WhenAll(workers).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Cancelled during shutdown/disposal.
        }
        finally
        {
            bool shouldNotify;
            lock (_gate)
            {
                if (ownsDrain)
                {
                    _isDraining = false;
                    ownsDrain = false;
                }
                shouldNotify = hydratedAny != 0 && !cancellationToken.IsCancellationRequested && !_disposed;
            }

            if (shouldNotify)
            {
                try
                {
                    _onBatchCompleted?.Invoke();
                }
                catch
                {
                    // Never allow UI notification listeners to fault background drain.
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _queue.Clear();
            _queued.Clear();
        }
    }
}
