using TBDMovies.Application.Diagnostics;

namespace TBDMovies.UI.Services;

/// <summary>Invalidates work handed off from a view when its record or visual lifetime changes.</summary>
public sealed class PostHandoffRequestLifetime : IDisposable
{
    private readonly object _gate = new();
    private CancellationTokenSource? _active;
    private long _generation;
    private bool _disposed;

    public Request Begin()
    {
        CancellationTokenSource? previous;
        Request request;
        lock (_gate)
        {
            ThrowIfDisposed();
            previous = _active;
            _active = new CancellationTokenSource();
            request = new Request(this, ++_generation, _active.Token);
        }
        // Cancel outside the lock: CancellationTokenSource.Cancel runs
        // registered callbacks synchronously, and a callback that re-enters
        // Begin/Cancel would otherwise corrupt _active (disposing the new
        // request's source) or deadlock against another thread.
        CancelAndDispose(previous);
        return request;
    }

    public void Cancel()
    {
        CancellationTokenSource? previous;
        lock (_gate)
        {
            if (_disposed) return;
            _generation++;
            previous = _active;
            _active = null;
        }
        CancelAndDispose(previous);
    }

    private static void CancelAndDispose(CancellationTokenSource? source)
    {
        if (source is null) return;
        // Audit 2026-12-31 C-S3: Cancel() runs registered callbacks
        // synchronously and rethrows their exceptions (AggregateException).
        // Letting that escape Begin() orphaned the new request (already
        // installed as _active, never handed to the caller) and made
        // Cancel()/Dispose() throw for someone else's callback bug. The
        // token is cancelled before callbacks run, so swallowing here
        // loses nothing but the callback's own failure, which is logged.
        try
        {
            source.Cancel();
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.RecordError("PostHandoffRequestLifetime", ex);
        }
        finally
        {
            source.Dispose();
        }
    }

    private bool IsCurrent(long generation, CancellationToken token)
    {
        lock (_gate)
        {
            return !_disposed && generation == _generation && _active?.Token == token && !token.IsCancellationRequested;
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(PostHandoffRequestLifetime));
    }

    public void Dispose()
    {
        CancellationTokenSource? previous;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            previous = _active;
            _active = null;
        }
        CancelAndDispose(previous);
    }

    public sealed class Request
    {
        private readonly PostHandoffRequestLifetime _owner;
        private readonly long _generation;
        private readonly CancellationToken _token;

        internal Request(PostHandoffRequestLifetime owner, long generation, CancellationToken token)
        {
            _owner = owner;
            _generation = generation;
            _token = token;
        }

        public CancellationToken Token => _token;
        public bool IsCurrent => _owner.IsCurrent(_generation, _token);
    }
}
