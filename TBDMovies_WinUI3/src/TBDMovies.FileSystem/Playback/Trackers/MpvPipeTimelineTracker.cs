using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TBDMovies.FileSystem.Playback.Trackers;

public sealed class MpvPipeTimelineTracker : IPlayerTimelineTracker
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private const int MaxSkippedLinesPerQuery = 64;

    private readonly Func<CancellationToken, Task<Stream>> _connectAsync;
    private Stream? _pipe;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private int _nextRequestId;
    private bool _disposed;

    public MpvPipeTimelineTracker(string pipeName)
        : this(ct => ConnectNamedPipeAsync(pipeName, ct))
    {
    }

    internal MpvPipeTimelineTracker(Func<CancellationToken, Task<Stream>> connectAsync)
    {
        _connectAsync = connectAsync ?? throw new ArgumentNullException(nameof(connectAsync));
    }

    private static async Task<Stream> ConnectNamedPipeAsync(string pipeName, CancellationToken cancellationToken)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(cancellationToken).ConfigureAwait(false);
            return pipe;
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    private async Task<bool> EnsureConnectedAsync(CancellationToken cancellationToken)
    {
        if (_disposed) return false;
        if (_pipe is not null && (_pipe is not NamedPipeClientStream named || named.IsConnected) && _reader is not null && _writer is not null)
            return true;

        ResetConnection();
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromMilliseconds(1500));

            _pipe = await _connectAsync(cts.Token).ConfigureAwait(false);
            _reader = new StreamReader(_pipe, Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
            _writer = new StreamWriter(_pipe, Utf8NoBom, bufferSize: 1024, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
            return true;
        }
        catch
        {
            ResetConnection();
            return false;
        }
    }

    public async Task<PlayerTimelineSnapshot?> PollAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return null;

        try
        {
            using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            pollCts.CancelAfter(TimeSpan.FromSeconds(2));
            var pollToken = pollCts.Token;

            if (!await EnsureConnectedAsync(pollToken).ConfigureAwait(false))
            {
                return null;
            }

            // Query time-pos
            var timeLine = await QueryPropertyLineAsync("time-pos", pollToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(timeLine)) return null;

            var timePos = ExtractDoubleProperty(timeLine);
            if (!timePos.HasValue) return null;

            // Query pause
            var pauseLine = await QueryPropertyLineAsync("pause", pollToken).ConfigureAwait(false);
            var isPaused = ExtractBoolProperty(pauseLine) ?? false;

            // Query duration
            var durLine = await QueryPropertyLineAsync("duration", pollToken).ConfigureAwait(false);
            var duration = ExtractDoubleProperty(durLine);

            return new PlayerTimelineSnapshot(
                PositionSeconds: Math.Max(0, timePos.Value),
                DurationSeconds: duration,
                IsPaused: isPaused);
        }
        catch
        {
            ResetConnection();
            return null;
        }
    }

    private async Task<string?> QueryPropertyLineAsync(string propertyName, CancellationToken cancellationToken)
    {
        var requestId = Interlocked.Increment(ref _nextRequestId);
        await _writer!.WriteLineAsync($"{{\"command\":[\"get_property\",\"{propertyName}\"],\"request_id\":{requestId}}}".AsMemory(), cancellationToken).ConfigureAwait(false);

        for (var i = 0; i < MaxSkippedLinesPerQuery; i++)
        {
            var line = await _reader!.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                ResetConnection();
                return null;
            }

            if (string.IsNullOrWhiteSpace(line)) continue;

            if (TryMatchResponseRequestId(line, requestId))
            {
                return line;
            }
        }

        ResetConnection();
        return null;
    }

    public static bool TryMatchResponseRequestId(string? json, int expectedRequestId)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (doc.RootElement.TryGetProperty("event", out _)) return false;
            return doc.RootElement.TryGetProperty("request_id", out var reqId)
                && reqId.ValueKind == JsonValueKind.Number
                && reqId.TryGetInt32(out var actualId)
                && actualId == expectedRequestId;
        }
        catch
        {
            return false;
        }
    }

    private void ResetConnection()
    {
        try { _reader?.Dispose(); } catch { }
        try { _writer?.Dispose(); } catch { }
        try { _pipe?.Dispose(); } catch { }
        _reader = null;
        _writer = null;
        _pipe = null;
    }

    public static double? ExtractDoubleProperty(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Number)
            {
                return data.GetDouble();
            }
        }
        catch { }
        return null;
    }

    public static bool? ExtractBoolProperty(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("data", out var data) && (data.ValueKind == JsonValueKind.True || data.ValueKind == JsonValueKind.False))
            {
                return data.GetBoolean();
            }
        }
        catch { }
        return null;
    }

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        ResetConnection();
        return ValueTask.CompletedTask;
    }
}
