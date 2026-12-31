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

    // Audit 2026-12-31 D-M3: max chars per IPC line. ReadLineAsync buffered
    // a whole line unbounded; a hostile/broken pipe peer could stream one
    // endless line inside the poll deadline. Real mpv replies are < 1 KB.
    internal const int MaxLineChars = 256 * 1024;

    // Leftover chars from the last chunk read (a chunk can hold more than
    // one line); cleared whenever the connection resets.
    private readonly char[] _lineChunk = new char[4096];
    private int _lineChunkPos;
    private int _lineChunkCount;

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
            var line = await ReadLineBoundedAsync(cancellationToken).ConfigureAwait(false);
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

    /// <summary>
    /// Audit 2026-12-31 D-M3: ReadLineAsync with a hard length cap. Returns
    /// null on EOF with nothing buffered (same as ReadLineAsync) and also
    /// when a line exceeds <see cref="MaxLineChars"/> — in that case the
    /// connection is reset, since the stream position inside the oversized
    /// line is unrecoverable and the peer is not speaking mpv IPC anyway.
    /// A final unterminated line at EOF is returned, matching ReadLineAsync.
    /// </summary>
    private async Task<string?> ReadLineBoundedAsync(CancellationToken cancellationToken)
    {
        StringBuilder? line = null;
        while (true)
        {
            if (_lineChunkPos >= _lineChunkCount)
            {
                _lineChunkCount = await _reader!
                    .ReadAsync(_lineChunk.AsMemory(), cancellationToken)
                    .ConfigureAwait(false);
                _lineChunkPos = 0;
                if (_lineChunkCount == 0)
                {
                    return line?.ToString();
                }
            }

            var start = _lineChunkPos;
            var newline = Array.IndexOf(_lineChunk, '\n', start, _lineChunkCount - start);
            var end = newline >= 0 ? newline : _lineChunkCount;
            var segmentLength = end - start;
            if ((line?.Length ?? 0) + segmentLength > MaxLineChars)
            {
                ResetConnection();
                return null;
            }

            if (newline >= 0)
            {
                _lineChunkPos = newline + 1;
                if (line is null)
                {
                    // Fast path: whole line inside one chunk. Strip a
                    // trailing CR like ReadLineAsync does for CRLF.
                    var length = segmentLength;
                    if (length > 0 && _lineChunk[start + length - 1] == '\r')
                    {
                        length--;
                    }

                    return new string(_lineChunk, start, length);
                }

                line.Append(_lineChunk, start, segmentLength);
                if (line.Length > 0 && line[^1] == '\r')
                {
                    line.Length--;
                }

                return line.ToString();
            }

            line ??= new StringBuilder();
            line.Append(_lineChunk, start, segmentLength);
            _lineChunkPos = _lineChunkCount;
        }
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
        _lineChunkPos = 0;
        _lineChunkCount = 0;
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
