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
        int maxConcurrency = 2)
    {
        _hydrateMovieAsync = hydrateMovieAsync ?? throw new ArgumentNullException(nameof(hydrateMovieAsync));
        _hydrateShowAsync = hydrateShowAsync ?? throw new ArgumentNullException(nameof(hydrateShowAsync));
        _onBatchCompleted = onBatchCompleted;
        _maxConcurrency = Math.Clamp(maxConcurrency, 1, 8);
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

        var hydratedAny = false;
        try
        {
            while (true)
            {
                lock (_gate)
                {
                    if (_disposed || _queue.Count == 0 || cancellationToken.IsCancellationRequested)
                    {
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
                                    hydratedAny = true;
                                }
                            }
                            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                            {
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
                _isDraining = false;
                shouldNotify = hydratedAny && !cancellationToken.IsCancellationRequested && !_disposed;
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
