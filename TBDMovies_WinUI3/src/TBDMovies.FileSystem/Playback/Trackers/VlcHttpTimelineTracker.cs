using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TBDMovies.FileSystem.Playback.Trackers;

public sealed class VlcHttpTimelineTracker : IPlayerTimelineTracker
{
    private static readonly HttpClient SharedClient = new()
    {
        Timeout = TimeSpan.FromMilliseconds(800)
    };

    private readonly string _url;
    private readonly AuthenticationHeaderValue _authHeader;
    private bool _disposed;

    // Audit 2026-12-30 L1: no default password. The only production
    // caller passes a random per-session password; a known fallback
    // would let any local process authenticate to a VLC instance that
    // was launched expecting the random one. Fail closed instead.
    public VlcHttpTimelineTracker(int port, string password)
    {
        if (port <= 0 || port > 65535) port = 8088;
        if (string.IsNullOrWhiteSpace(password))
            throw new ArgumentException("A non-empty VLC HTTP password is required.", nameof(password));

        _url = $"http://127.0.0.1:{port}/requests/status.json";
        var rawAuth = $":{password}";
        _authHeader = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(rawAuth)));
    }

    public async Task<PlayerTimelineSnapshot?> PollAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return null;

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromMilliseconds(800));

            using var request = new HttpRequestMessage(HttpMethod.Get, _url);
            request.Headers.Authorization = _authHeader;

            using var response = await SharedClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;

            // Audit 2026-12-31 D-M3: bounded body read (was ReadAsStringAsync,
            // which buffered the whole response from a possibly-squatted port).
            var json = await ReadBoundedStringAsync(response.Content, cts.Token).ConfigureAwait(false);
            if (json is null) return null;
            return ParseStatusJson(json);
        }
        catch
        {
            return null;
        }
    }

    // Audit 2026-12-31 D-M3: hard cap on the response body; status.json is
    // a few KB, anything larger fails the poll (null) instead of buffering.
    internal const int MaxResponseBytes = 256 * 1024;

    internal static async Task<string?> ReadBoundedStringAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is { } length && length > MaxResponseBytes)
        {
            return null;
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    public static PlayerTimelineSnapshot? ParseStatusJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (!root.TryGetProperty("time", out var timeProp)) return null;
            var posSeconds = timeProp.GetDouble();

            double? durationSeconds = null;
            if (root.TryGetProperty("length", out var lenProp) && lenProp.GetDouble() > 0)
            {
                durationSeconds = lenProp.GetDouble();
            }

            var isPaused = false;
            if (root.TryGetProperty("state", out var stateProp))
            {
                var state = stateProp.GetString();
                isPaused = string.Equals(state, "paused", StringComparison.OrdinalIgnoreCase);
            }

            return new PlayerTimelineSnapshot(
                PositionSeconds: Math.Max(0, posSeconds),
                DurationSeconds: durationSeconds,
                IsPaused: isPaused);
        }
        catch
        {
            return null;
        }
    }

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        return ValueTask.CompletedTask;
    }
}
