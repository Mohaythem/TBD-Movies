using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TBDMovies.Application.Trakt;

namespace TBDMovies.Infrastructure.Trakt;

/// <summary>
/// Production HTTP GET client for Trakt API v2.
/// Implements whitelisted endpoints, strict pagination, rate limiting, and memory bounds.
/// </summary>
public sealed partial class TraktDataClient : ITraktDataClient, ITraktListWriter, IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly TimeProvider _timeProvider;
    private readonly TraktDataClientOptions _options;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;

    public TraktDataClient(
        HttpClient? httpClient = null,
        TimeProvider? timeProvider = null,
        TraktDataClientOptions? options = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _options = NormalizeOptions(options ?? new TraktDataClientOptions());
        _delayAsync = delayAsync ?? ((delay, ct) => Task.Delay(delay, ct));

        if (httpClient is null)
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromSeconds(8)
            };
            _httpClient = new HttpClient(handler, disposeHandler: true)
            {
                // 30s: ConnectTimeout (8s) + the offline-socket fast-fail already bound the
                // offline stall; a 15s total budget also killed slow-but-alive sync pages
                // and list writes, which share this client via the partial classes.
                Timeout = TimeSpan.FromSeconds(30)
            };
            _ownsHttpClient = true;
        }
        else
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
    }

    // Audit 2026-12-29: options were accepted unvalidated; a negative retry
    // count or byte limit would silently disable retries/bounds. Clamp to
    // sane values instead of throwing (production uses the defaults).
    private static TraktDataClientOptions NormalizeOptions(TraktDataClientOptions options) => options with
    {
        MaxResponseBytesPerPage = options.MaxResponseBytesPerPage > 0
            ? options.MaxResponseBytesPerPage
            : TraktDataConfig.DefaultMaxBytesPerPage,
        MaxCumulativeResponseBytes = options.MaxCumulativeResponseBytes > 0
            ? options.MaxCumulativeResponseBytes
            : TraktDataConfig.DefaultMaxCumulativeBytes,
        MaxAllowedPages = options.MaxAllowedPages > 0
            ? options.MaxAllowedPages
            : TraktDataConfig.DefaultMaxAllowedPages,
        MaxRateLimitRetries = Math.Max(0, options.MaxRateLimitRetries),
        MaxRateLimitDelay = options.MaxRateLimitDelay is { } delay && delay < TimeSpan.Zero
            ? TimeSpan.Zero
            : options.MaxRateLimitDelay
    };

    /// <inheritdoc />
    public async Task<JsonElement> GetAccountAsync(
        string clientId,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);

        const string relativePath = "users/settings";
        var uri = new Uri($"{TraktDataConfig.ApiBaseUrl}/{relativePath}");

        var (response, timeoutCts) = await SendWithRetryAsync(
            uri,
            relativePath,
            clientId,
            accessToken,
            cancellationToken);
        using (timeoutCts)
        using (response)
        {
            var payloadBytes = await ReadBoundedStreamAsync(
                response.Content,
                _options.MaxResponseBytesPerPage,
                relativePath,
                timeoutCts.Token,
                cancellationToken);

            try
            {
                using var doc = JsonDocument.Parse(payloadBytes);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    throw new TraktClientException(
                        TraktFailureKind.InvalidResponse,
                        "Expected JSON object payload for user settings.",
                        relativePath,
                        response.StatusCode);
                }

                // Verify immutable user.ids.uuid presence
                if (!TryGetObjectProperty(doc.RootElement, "user", out var userEl) ||
                    !TryGetObjectProperty(userEl, "ids", out var idsEl) ||
                    string.IsNullOrWhiteSpace(TryGetStringProperty(idsEl, "uuid")))
                {
                    throw new TraktClientException(
                        TraktFailureKind.InvalidResponse,
                        "Response payload missing immutable 'user.ids.uuid' identifier.",
                        relativePath,
                        response.StatusCode);
                }

                return doc.RootElement.Clone();
            }
            catch (JsonException ex)
            {
                throw new TraktClientException(
                    TraktFailureKind.InvalidResponse,
                    "Malformed JSON received for user settings.",
                    relativePath,
                    response.StatusCode,
                    ex);
            }
        }
    }

    /// <inheritdoc />
    public async Task<JsonElement> GetResourceAsync(
        TraktResourceSpec resource,
        string clientId,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);

        var relativePath = resource.GetRelativePath();
        long cumulativeBytes = 0;
        var snapshotBuffer = new ArrayBufferWriter<byte>();
        using var snapshotWriter = new Utf8JsonWriter(snapshotBuffer);
        snapshotWriter.WriteStartArray();
        var accumulatedCount = 0;

        int currentPage = 1;
        int expectedPageCount = 1;
        int expectedItemCount = 0;
        int expectedLimit = TraktDataConfig.DefaultPaginationLimit;
        bool isPaginationActive = true;
        // Audit 2026-12-31 A-S2: an unpaginated response of exactly the
        // requested limit is ambiguous (complete dataset of that size vs a
        // truncated first page). Probe once with limit+1 instead of
        // throwing forever on a dataset that genuinely has exactly
        // DefaultPaginationLimit items.
        bool probeRequested = false;
        bool isProbeResponse = false;

        while (currentPage <= expectedPageCount)
        {
            var query = probeRequested
                ? $"?page=1&limit={TraktDataConfig.DefaultPaginationLimit + 1}"
                : isPaginationActive
                    ? $"?page={currentPage}&limit={TraktDataConfig.DefaultPaginationLimit}"
                    : "";
            if (resource.ResourceType == TraktResourceType.WatchedShows)
                query += (query.Length == 0 ? "?" : "&") + "extended=progress";

            var uri = new Uri($"{TraktDataConfig.ApiBaseUrl}/{relativePath}{query}");

            var (response, timeoutCts) = await SendWithRetryAsync(
                uri,
                relativePath,
                clientId,
                accessToken,
                cancellationToken);
            using var ownedTimeout = timeoutCts;
            using var ownedResponse = response;

            var pageBytes = await ReadBoundedStreamAsync(
                ownedResponse.Content,
                _options.MaxResponseBytesPerPage,
                relativePath,
                ownedTimeout.Token,
                cancellationToken);

            cumulativeBytes += pageBytes.Length;
            if (cumulativeBytes > _options.MaxCumulativeResponseBytes)
            {
                throw new TraktClientException(
                    TraktFailureKind.InvalidResponse,
                    $"Cumulative response exceeded limit of {_options.MaxCumulativeResponseBytes} bytes.",
                    relativePath,
                    response.StatusCode);
            }

            // Inspect pagination headers
            var hasPage = TryGetHeaderInt(response.Headers, "X-Pagination-Page", out var headerPage);
            var hasLimit = TryGetHeaderInt(response.Headers, "X-Pagination-Limit", out var headerLimit);
            var hasPageCount = TryGetHeaderInt(response.Headers, "X-Pagination-Page-Count", out var headerPageCount);
            var hasItemCount = TryGetHeaderInt(response.Headers, "X-Pagination-Item-Count", out var headerItemCount);

            var hasAnyPagination = response.Headers.Any(h => h.Key.StartsWith("X-Pagination-", StringComparison.OrdinalIgnoreCase));
            if ((hasAnyPagination && !(hasPage && hasLimit && hasPageCount && hasItemCount)) ||
                (hasPage && (headerPage != currentPage || headerLimit <= 0 || headerPageCount < 0 || headerItemCount < 0 ||
                    (headerItemCount > 0 && headerPageCount <= 0) ||
                    (headerItemCount == 0 && headerPageCount > 1))))
                throw new TraktClientException(TraktFailureKind.InvalidResponse,
                    "Invalid or incomplete pagination metadata.", relativePath, response.StatusCode);

            if (isProbeResponse && hasPage && hasLimit && hasPageCount && hasItemCount &&
                (headerPageCount > 1 || headerItemCount > TraktDataConfig.DefaultPaginationLimit))
            {
                throw new TraktClientException(
                    TraktFailureKind.InvalidResponse,
                    "Probe response pagination headers advertise more items than returned; completeness cannot be verified.",
                    relativePath,
                    response.StatusCode);
            }

            if (currentPage == 1)
            {
                if (!hasPage || !hasLimit || !hasPageCount || !hasItemCount)
                {
                    if (resource.RequiresPaginationHeaders())
                    {
                        throw new TraktClientException(
                            TraktFailureKind.InvalidResponse,
                            "Declared paginated endpoint missing required X-Pagination headers.",
                            relativePath,
                            response.StatusCode);
                    }

                    // Optional list catalog returned unpaginated response
                    isPaginationActive = false;
                }
                else
                {
                    if (headerPageCount > _options.MaxAllowedPages)
                    {
                        throw new TraktClientException(
                            TraktFailureKind.InvalidResponse,
                            $"Advertised page count {headerPageCount} exceeds maximum allowed {_options.MaxAllowedPages}.",
                            relativePath,
                            response.StatusCode);
                    }

                    expectedPageCount = headerPageCount;
                    expectedItemCount = headerItemCount;
                    expectedLimit = headerLimit;
                }
            }
            else
            {
                // Verify cross-page header consistency
                if (headerPage != currentPage ||
                    headerLimit != expectedLimit ||
                    headerPageCount != expectedPageCount ||
                    headerItemCount != expectedItemCount)
                {
                    throw new TraktClientException(
                        TraktFailureKind.InvalidResponse,
                        $"Pagination headers inconsistent on page {currentPage}.",
                        relativePath,
                        response.StatusCode);
                }
            }

            // Parse and clone page items
            try
            {
                using var pageDoc = JsonDocument.Parse(pageBytes);
                if (pageDoc.RootElement.ValueKind != JsonValueKind.Array)
                {
                    throw new TraktClientException(
                        TraktFailureKind.InvalidResponse,
                        "Expected JSON array for resource page payload.",
                        relativePath,
                        response.StatusCode);
                }

                var pageItems = pageDoc.RootElement.EnumerateArray().ToList();

                // Tolerate validated empty dataset
                if (currentPage == 1 && isPaginationActive && expectedItemCount == 0)
                {
                    if (pageItems.Count != 0)
                    {
                        throw new TraktClientException(
                            TraktFailureKind.InvalidResponse,
                            "Dataset reported zero items but returned non-empty payload.",
                            relativePath,
                            response.StatusCode);
                    }

                    return CreateClonedArraySnapshot(Array.Empty<JsonElement>());
                }

                // Never stop on empty before advertised pages
                if (isPaginationActive && currentPage < expectedPageCount && pageItems.Count == 0)
                {
                    throw new TraktClientException(
                        TraktFailureKind.InvalidResponse,
                        $"Empty page received at page {currentPage} before advertised {expectedPageCount} pages.",
                        relativePath,
                        response.StatusCode);
                }

                // Audit 2026-12-29 / A-S2 2026-12-31: an optional-header
                // resource that returned exactly the requested limit with no
                // pagination headers is ambiguous — a complete dataset of
                // exactly that size, or a truncated first page. Feeding a
                // possibly-truncated snapshot to reconcile can prune local
                // favorites/ratings that merely fell past the cut, so probe
                // once with limit+1: at most the limit back proves the
                // dataset is complete; limit+1 back proves truncation and
                // still fails closed. (More than limit+1 back means the
                // endpoint ignores limit entirely, so the response is the
                // whole dataset.)
                // Inherent limit (review 2026-12-31): header/body mismatch
                // cannot be fully resolved here. A probe body over limit+1
                // is accepted as "ignores limit" even if any pagination
                // headers advertise at most the limit (the header check
                // above only throws when headers advertise MORE than
                // returned), and a server that silently clamps limit to
                // the default is indistinguishable from a complete
                // exactly-limit dataset — that truncation risk is accepted,
                // there is no signal left to fail closed on.
                if (!isPaginationActive && !isProbeResponse &&
                    pageItems.Count == TraktDataConfig.DefaultPaginationLimit)
                {
                    probeRequested = true;
                    isProbeResponse = true;
                    continue;
                }

                if (isProbeResponse &&
                    pageItems.Count == TraktDataConfig.DefaultPaginationLimit + 1)
                {
                    throw new TraktClientException(
                        TraktFailureKind.InvalidResponse,
                        $"Unpaginated response exceeded the requested limit ({TraktDataConfig.DefaultPaginationLimit}) on probe with no pagination headers; completeness cannot be verified.",
                        relativePath,
                        response.StatusCode);
                }

                foreach (var item in pageItems)
                {
                    item.WriteTo(snapshotWriter);
                    accumulatedCount++;
                }
            }
            catch (JsonException ex)
            {
                throw new TraktClientException(
                    TraktFailureKind.InvalidResponse,
                    $"Malformed JSON on page {currentPage}.",
                    relativePath,
                    response.StatusCode,
                    ex);
            }

            if (!isPaginationActive)
            {
                break;
            }

            currentPage++;
        }

        // Verify total items count against header specification
        if (isPaginationActive && accumulatedCount != expectedItemCount)
        {
            throw new TraktClientException(
                TraktFailureKind.InvalidResponse,
                $"Accumulated item count {accumulatedCount} does not match advertised {expectedItemCount}.",
                relativePath);
        }

        snapshotWriter.WriteEndArray();
        snapshotWriter.Flush();
        using var snapshot = JsonDocument.Parse(snapshotBuffer.WrittenMemory);
        return snapshot.RootElement.Clone();
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private CancellationTokenSource CreateRequestTimeoutCts(CancellationToken callerToken)
    {
        var timeout = _httpClient.Timeout;
        if (timeout <= TimeSpan.Zero || timeout == Timeout.InfiniteTimeSpan)
        {
            timeout = TimeSpan.FromSeconds(30);
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        cts.CancelAfter(timeout);
        return cts;
    }

    private async Task<(HttpResponseMessage Response, CancellationTokenSource TimeoutCts)> SendWithRetryAsync(
        Uri uri,
        string endpoint,
        string clientId,
        string accessToken,
        CancellationToken cancellationToken)
    {
        int attempt = 0;

        while (true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            TraktRequestHeaders.IdentifyApplication(request);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            request.Headers.Add("trakt-api-key", clientId);
            request.Headers.Add("trakt-api-version", TraktDataConfig.ApiVersion);

            var timeoutCts = CreateRequestTimeoutCts(cancellationToken);
            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    timeoutCts.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                timeoutCts.Dispose();
                throw;
            }
            catch (ObjectDisposedException)
            {
                // Shutdown race: retrying a disposed client only stalls.
                timeoutCts.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                timeoutCts.Dispose();
                if (IsNonTransientOfflineSocketException(ex))
                {
                    throw new TraktClientException(
                        TraktFailureKind.Network,
                        "Network unavailable while calling Trakt endpoint.",
                        endpoint,
                        innerException: ex);
                }

                if (attempt >= _options.MaxRateLimitRetries)
                {
                    throw new TraktClientException(
                        TraktFailureKind.Network,
                        $"Network error occurred while calling Trakt endpoint after {attempt} retries.",
                        endpoint,
                        innerException: ex);
                }

                var delay = CalculateRetryDelay(null, attempt);
                if (delay > _options.MaxRateLimitDelayOrDefault)
                {
                    throw new TraktClientException(
                        TraktFailureKind.Network,
                        $"Network retry delay {delay.TotalSeconds:F1}s exceeded maximum allowable {_options.MaxRateLimitDelayOrDefault.TotalSeconds:F1}s.",
                        endpoint,
                        innerException: ex);
                }

                await _delayAsync(delay, cancellationToken);
                attempt++;
                continue;
            }

            // Immediately fail closed on redirects
            if ((int)response.StatusCode is >= 300 and <= 399)
            {
                var code = response.StatusCode;
                response.Dispose();
                timeoutCts.Dispose();
                throw new TraktClientException(
                    TraktFailureKind.HttpError,
                    $"HTTP redirect not permitted (status {(int)code}).",
                    endpoint,
                    code);
            }

            // 401 Unauthorized fails immediately without retry
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                response.Dispose();
                timeoutCts.Dispose();
                throw new TraktClientException(
                    TraktFailureKind.Unauthorized,
                    "Trakt rejected authentication credentials (HTTP 401).",
                    endpoint,
                    HttpStatusCode.Unauthorized);
            }

            // 429 Rate Limited handles Retry-After
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                if (attempt >= _options.MaxRateLimitRetries)
                {
                    response.Dispose();
                    timeoutCts.Dispose();
                    throw new TraktClientException(
                        TraktFailureKind.RateLimited,
                        $"Rate limit retry attempts exhausted ({attempt} retries).",
                        endpoint,
                        HttpStatusCode.TooManyRequests);
                }

                var delay = CalculateRetryDelay(response.Headers.RetryAfter, attempt);
                response.Dispose();
                timeoutCts.Dispose();

                if (delay > _options.MaxRateLimitDelayOrDefault)
                {
                    throw new TraktClientException(
                        TraktFailureKind.RateLimited,
                        $"Retry delay {delay.TotalSeconds:F1}s exceeded maximum allowable {_options.MaxRateLimitDelayOrDefault.TotalSeconds:F1}s.",
                        endpoint,
                        HttpStatusCode.TooManyRequests);
                }

                await _delayAsync(delay, cancellationToken);
                attempt++;
                continue;
            }

            // Transient Server Errors: 5xx (500..599) and 408 Request Timeout
            if ((int)response.StatusCode is >= 500 and <= 599 || response.StatusCode == HttpStatusCode.RequestTimeout)
            {
                var code = response.StatusCode;
                if (attempt >= _options.MaxRateLimitRetries)
                {
                    response.Dispose();
                    timeoutCts.Dispose();
                    throw new TraktClientException(
                        TraktFailureKind.HttpError,
                        $"Trakt server error (HTTP {(int)code}) retry attempts exhausted ({attempt} retries).",
                        endpoint,
                        code);
                }

                var delay = CalculateRetryDelay(response.Headers.RetryAfter, attempt);
                response.Dispose();
                timeoutCts.Dispose();

                if (delay > _options.MaxRateLimitDelayOrDefault)
                {
                    throw new TraktClientException(
                        TraktFailureKind.HttpError,
                        $"Retry delay {delay.TotalSeconds:F1}s for HTTP {(int)code} exceeded maximum allowable {_options.MaxRateLimitDelayOrDefault.TotalSeconds:F1}s.",
                        endpoint,
                        code);
                }

                await _delayAsync(delay, cancellationToken);
                attempt++;
                continue;
            }

            // Other non-success HTTP codes (e.g. 400, 403, 404, etc.) - fail immediately without retry
            if (!response.IsSuccessStatusCode)
            {
                var code = response.StatusCode;
                response.Dispose();
                timeoutCts.Dispose();
                throw new TraktClientException(
                    TraktFailureKind.HttpError,
                    $"Trakt server returned HTTP status {(int)code}.",
                    endpoint,
                    code);
            }

            return (response, timeoutCts);
        }
    }

    private static bool IsNonTransientOfflineSocketException(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is SocketException socketEx &&
                socketEx.SocketErrorCode is SocketError.HostNotFound
                    or SocketError.NetworkUnreachable
                    or SocketError.HostUnreachable
                    or SocketError.NetworkDown)
            {
                return true;
            }
        }

        return false;
    }

    private TimeSpan CalculateRetryDelay(RetryConditionHeaderValue? retryAfter, int attempt)
    {
        TimeSpan delay;

        if (retryAfter?.Delta is not null)
        {
            delay = retryAfter.Delta.Value;
        }
        else if (retryAfter?.Date is not null)
        {
            delay = retryAfter.Date.Value - _timeProvider.GetUtcNow();
        }
        else
        {
            // Exponential fallback: 2s, 4s, 8s
            delay = TimeSpan.FromSeconds(Math.Pow(2, attempt + 1));
        }

        if (delay < TimeSpan.Zero)
        {
            delay = TimeSpan.Zero;
        }

        // Reject server waits above the cap without shortening the server's minimum.
        // Jitter must not make an otherwise allowed wait exceed that cap.
        if (delay > _options.MaxRateLimitDelayOrDefault) return delay;
        var jitter = TimeSpan.FromMilliseconds(Random.Shared.Next(50, 250));
        var remaining = _options.MaxRateLimitDelayOrDefault - delay;
        return delay + (jitter < remaining ? jitter : remaining);
    }

    private static async Task<byte[]> ReadBoundedStreamAsync(
        HttpContent content,
        int maxBytes,
        string endpoint,
        CancellationToken requestToken,
        CancellationToken callerToken)
    {
        try
        {
            return await ReadBoundedStreamAsync(content, maxBytes, endpoint, requestToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new TraktClientException(
                TraktFailureKind.Network,
                "Timed out while reading Trakt response body.",
                endpoint,
                innerException: ex);
        }
        catch (HttpRequestException ex)
        {
            throw new TraktClientException(
                TraktFailureKind.Network,
                "Network error occurred while reading Trakt response body.",
                endpoint,
                innerException: ex);
        }
        catch (IOException ex)
        {
            throw new TraktClientException(
                TraktFailureKind.Network,
                "Transport stream interrupted while reading Trakt response body.",
                endpoint,
                innerException: ex);
        }
    }

    private static async Task<byte[]> ReadBoundedStreamAsync(
        HttpContent content,
        int maxBytes,
        string endpoint,
        CancellationToken cancellationToken)
    {
        using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var memoryStream = new MemoryStream();
        var buffer = new byte[8192];
        long totalBytesRead = 0;
        int read;

        while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken)) > 0)
        {
            totalBytesRead += read;
            if (totalBytesRead > maxBytes)
            {
                throw new TraktClientException(
                    TraktFailureKind.InvalidResponse,
                    $"Single response payload exceeded safe limit of {maxBytes} bytes.",
                    endpoint);
            }

            memoryStream.Write(buffer, 0, read);
        }

        return memoryStream.ToArray();
    }

    private static bool TryGetObjectProperty(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(propertyName, out value) &&
            value.ValueKind == JsonValueKind.Object)
        {
            return true;
        }

        value = default;
        return false;
    }

    private static bool TryGetArrayProperty(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(propertyName, out value) &&
            value.ValueKind == JsonValueKind.Array)
        {
            return true;
        }

        value = default;
        return false;
    }

    // Upper bound for a single accounted count in a sync write response. Real
    // batches are at most a few hundred items; an absurd server count is a
    // shape change and must fail closed instead of overflowing merged totals.
    private const int MaxAccountedCountPerKind = 1_000_000;

    /// <summary>
    /// Audit 2026-12-29: a present-but-malformed <c>not_found</c> section (not an
    /// object, or a kind that is not an array) was silently skipped by the write
    /// validators, so a mixed batch read as full success and the unmatched items'
    /// pending rows were deleted without retry. Absent is fine; malformed is not.
    /// </summary>
    private static bool IsNotFoundSectionWellFormed(JsonElement root)
    {
        if (!root.TryGetProperty("not_found", out var notFound))
        {
            return true;
        }

        if (notFound.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var kind in new[] { "movies", "shows", "seasons", "episodes" })
        {
            if (notFound.TryGetProperty(kind, out var items) && items.ValueKind != JsonValueKind.Array)
            {
                return false;
            }
        }

        return true;
    }

    private static string? TryGetStringProperty(JsonElement element, string propertyName)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(propertyName, out var value) &&
            value.ValueKind == JsonValueKind.String)
        {
            return value.GetString();
        }

        return null;
    }

    private static bool TryGetInt32Property(JsonElement element, string propertyName, out int value)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(propertyName, out var prop) &&
            prop.ValueKind == JsonValueKind.Number &&
            prop.TryGetInt32(out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    private static JsonElement CreateClonedArraySnapshot(IReadOnlyList<JsonElement> items)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var item in items)
            {
                item.WriteTo(writer);
            }
            writer.WriteEndArray();
        }

        using var doc = JsonDocument.Parse(buffer.WrittenMemory);
        return doc.RootElement.Clone();
    }

    private static bool TryGetHeaderInt(HttpResponseHeaders headers, string name, out int value)
    {
        value = 0;
        if (headers.TryGetValues(name, out var values))
        {
            var str = values.FirstOrDefault();
            return str is not null && int.TryParse(str, out value);
        }

        return false;
    }
}
