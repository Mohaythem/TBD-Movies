using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.IO;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TBDMovies.Application.Trakt;

namespace TBDMovies.Infrastructure.Trakt;

public sealed partial class TraktDataClient
{
    public async Task<JsonElement> AddItemsToListAsync(
        long? listId,
        IReadOnlyList<long>? movieTmdbIds,
        IReadOnlyList<long>? showTmdbIds,
        string clientId,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        if (listId is <= 0) throw new ArgumentOutOfRangeException(nameof(listId));
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);

        var relativePath = listId.HasValue
            ? $"users/me/lists/{listId.Value.ToString(CultureInfo.InvariantCulture)}/items"
            : "sync/watchlist";

        return await SendChunkedListMutationAsync(relativePath, movieTmdbIds, showTmdbIds, clientId, accessToken, cancellationToken).ConfigureAwait(false);
    }

    public async Task<JsonElement> RemoveItemsFromListAsync(
        long? listId,
        IReadOnlyList<long>? movieTmdbIds,
        IReadOnlyList<long>? showTmdbIds,
        string clientId,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        if (listId is <= 0) throw new ArgumentOutOfRangeException(nameof(listId));
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);

        var relativePath = listId.HasValue
            ? $"users/me/lists/{listId.Value.ToString(CultureInfo.InvariantCulture)}/items/remove"
            : "sync/watchlist/remove";

        return await SendChunkedListMutationAsync(relativePath, movieTmdbIds, showTmdbIds, clientId, accessToken, cancellationToken).ConfigureAwait(false);
    }

    private async Task<JsonElement> SendChunkedListMutationAsync(
        string relativePath,
        IReadOnlyList<long>? movieTmdbIds,
        IReadOnlyList<long>? showTmdbIds,
        string clientId,
        string accessToken,
        CancellationToken cancellationToken)
    {
        var movies = movieTmdbIds?.Where(id => id > 0).Distinct().ToList() ?? [];
        var shows = showTmdbIds?.Where(id => id > 0).Distinct().ToList() ?? [];

        if (movies.Count == 0 && shows.Count == 0)
        {
            using var doc = JsonDocument.Parse("{}");
            return doc.RootElement.Clone();
        }

        const int chunkSize = 100;
        int movieIdx = 0;
        int showIdx = 0;
        var chunkResults = new List<JsonElement>();

        while (movieIdx < movies.Count || showIdx < shows.Count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var moviesTake = Math.Min(chunkSize, movies.Count - movieIdx);
            var chunkMovies = movies.Skip(movieIdx).Take(moviesTake).Select(id => new { ids = new { tmdb = id } }).ToArray();
            movieIdx += moviesTake;

            var showsTake = Math.Min(chunkSize - moviesTake, shows.Count - showIdx);
            var chunkShows = showsTake > 0 ? shows.Skip(showIdx).Take(showsTake).Select(id => new { ids = new { tmdb = id } }).ToArray() : Array.Empty<object>();
            showIdx += showsTake;

            object payload = new
            {
                movies = chunkMovies,
                shows = chunkShows
            };

            chunkResults.Add(await ExecuteListMutationAsync(relativePath, payload, clientId, accessToken, cancellationToken).ConfigureAwait(false));
        }

        return MergeChunkResults(chunkResults);
    }

    /// <summary>
    /// Aggregates every chunk's write result. Returning only the last chunk hid
    /// earlier chunks' <c>not_found</c> items, so callers treated a partially
    /// unmatched batch as full success and deleted the pending actions.
    /// </summary>
    private static JsonElement MergeChunkResults(List<JsonElement> chunkResults)
    {
        if (chunkResults.Count == 1) return chunkResults[0];

        var counts = new Dictionary<string, Dictionary<string, int>>();
        var notFound = new Dictionary<string, List<JsonElement>>();
        foreach (var result in chunkResults)
        {
            if (result.ValueKind != JsonValueKind.Object) continue;
            foreach (var section in new[] { "added", "deleted", "existing" })
            {
                if (!TryGetObjectProperty(result, section, out var sectionEl)) continue;
                if (!counts.TryGetValue(section, out var byKind))
                    counts[section] = byKind = new Dictionary<string, int>();
                foreach (var kind in new[] { "movies", "shows", "episodes", "seasons" })
                {
                    if (TryGetInt32Property(sectionEl, kind, out var value))
                        byKind[kind] = byKind.GetValueOrDefault(kind) + value;
                }
            }
            if (TryGetObjectProperty(result, "not_found", out var notFoundEl))
            {
                foreach (var kind in new[] { "movies", "shows", "episodes", "seasons" })
                {
                    if (!TryGetArrayProperty(notFoundEl, kind, out var items)) continue;
                    if (!notFound.TryGetValue(kind, out var list))
                        notFound[kind] = list = new List<JsonElement>();
                    foreach (var item in items.EnumerateArray()) list.Add(item.Clone());
                }
            }
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var (section, byKind) in counts)
            {
                writer.WriteStartObject(section);
                foreach (var (kind, value) in byKind) writer.WriteNumber(kind, value);
                writer.WriteEndObject();
            }
            writer.WriteStartObject("not_found");
            foreach (var kind in new[] { "movies", "shows", "episodes", "seasons" })
            {
                writer.WriteStartArray(kind);
                if (notFound.TryGetValue(kind, out var items))
                    foreach (var item in items) item.WriteTo(writer);
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        using var doc = JsonDocument.Parse(buffer.WrittenMemory);
        return doc.RootElement.Clone();
    }

    public Task<JsonElement> AddMovieToListAsync(
        long? listId,
        long tmdbId,
        string clientId,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        if (listId is <= 0) throw new ArgumentOutOfRangeException(nameof(listId));
        if (tmdbId <= 0) throw new ArgumentOutOfRangeException(nameof(tmdbId));
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);

        var relativePath = listId.HasValue
            ? $"users/me/lists/{listId.Value.ToString(CultureInfo.InvariantCulture)}/items"
            : "sync/watchlist";
        var payload = new { movies = new[] { new { ids = new { tmdb = tmdbId } } } };
        return ExecuteListMutationAsync(relativePath, payload, clientId, accessToken, cancellationToken);
    }

    public Task<JsonElement> RemoveMovieFromListAsync(
        long? listId,
        long tmdbId,
        string clientId,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        if (listId is <= 0) throw new ArgumentOutOfRangeException(nameof(listId));
        if (tmdbId <= 0) throw new ArgumentOutOfRangeException(nameof(tmdbId));
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);

        var relativePath = listId.HasValue
            ? $"users/me/lists/{listId.Value.ToString(CultureInfo.InvariantCulture)}/items/remove"
            : "sync/watchlist/remove";
        var payload = new { movies = new[] { new { ids = new { tmdb = tmdbId } } } };
        return ExecuteListMutationAsync(relativePath, payload, clientId, accessToken, cancellationToken);
    }

    public Task<JsonElement> AddShowToListAsync(
        long? listId,
        long tmdbId,
        string clientId,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        if (listId is <= 0) throw new ArgumentOutOfRangeException(nameof(listId));
        if (tmdbId <= 0) throw new ArgumentOutOfRangeException(nameof(tmdbId));
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);

        var relativePath = listId.HasValue
            ? $"users/me/lists/{listId.Value.ToString(CultureInfo.InvariantCulture)}/items"
            : "sync/watchlist";
        var payload = new { shows = new[] { new { ids = new { tmdb = tmdbId } } } };
        return ExecuteListMutationAsync(relativePath, payload, clientId, accessToken, cancellationToken);
    }

    public Task<JsonElement> RemoveShowFromListAsync(
        long? listId,
        long tmdbId,
        string clientId,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        if (listId is <= 0) throw new ArgumentOutOfRangeException(nameof(listId));
        if (tmdbId <= 0) throw new ArgumentOutOfRangeException(nameof(tmdbId));
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);

        var relativePath = listId.HasValue
            ? $"users/me/lists/{listId.Value.ToString(CultureInfo.InvariantCulture)}/items/remove"
            : "sync/watchlist/remove";
        var payload = new { shows = new[] { new { ids = new { tmdb = tmdbId } } } };
        return ExecuteListMutationAsync(relativePath, payload, clientId, accessToken, cancellationToken);
    }

    public Task<JsonElement> CreateCustomListAsync(
        string name,
        string? description,
        string privacy,
        string clientId,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);

        var payload = new
        {
            name = name.Trim(),
            description = string.IsNullOrWhiteSpace(description) ? null : description.Trim(),
            privacy = string.IsNullOrWhiteSpace(privacy) ? "private" : privacy.Trim()
        };

        return ExecuteListMutationAsync("users/me/lists", payload, clientId, accessToken, cancellationToken);
    }

    public async Task DeleteCustomListAsync(
        long listId,
        string clientId,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        if (listId <= 0) throw new ArgumentOutOfRangeException(nameof(listId));
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);

        using var request = new HttpRequestMessage(
            HttpMethod.Delete,
            new Uri($"{TraktDataConfig.ApiBaseUrl}/users/me/lists/{listId.ToString(CultureInfo.InvariantCulture)}"));
        TraktRequestHeaders.IdentifyApplication(request);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Add("trakt-api-key", clientId);
        request.Headers.Add("trakt-api-version", TraktDataConfig.ApiVersion);

        using var timeout = CreateRequestTimeoutCts(cancellationToken);
        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            throw new TraktClientException(TraktFailureKind.Network,
                "Network error occurred while deleting list from Trakt.", $"users/me/lists/{listId}");
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.NotFound)
                return; // Already deleted on server
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                throw new TraktClientException(TraktFailureKind.Unauthorized,
                    "Unauthorized: Invalid or expired Trakt token.", $"users/me/lists/{listId}", response.StatusCode);
            if (!response.IsSuccessStatusCode)
                throw new TraktClientException(TraktFailureKind.HttpError,
                    $"Failed to delete list from Trakt: {response.StatusCode}", $"users/me/lists/{listId}", response.StatusCode);
        }
    }

    private async Task<JsonElement> ExecuteListMutationAsync(
        string relativePath,
        object payload,
        string clientId,
        string accessToken,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri($"{TraktDataConfig.ApiBaseUrl}/{relativePath}"));
        TraktRequestHeaders.IdentifyApplication(request);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Add("trakt-api-key", clientId);
        request.Headers.Add("trakt-api-version", TraktDataConfig.ApiVersion);
        request.Content = new StringContent(
            JsonSerializer.Serialize(payload),
            Encoding.UTF8,
            "application/json");

        HttpResponseMessage response;
        using var timeout = CreateRequestTimeoutCts(cancellationToken);
        try
        {
            response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            throw new TraktClientException(TraktFailureKind.Network,
                    "Network error occurred while writing to Trakt.", relativePath);
        }

        using (response)
        {
            if ((int)response.StatusCode is >= 300 and <= 399)
                throw new TraktClientException(TraktFailureKind.HttpError,
                    "HTTP redirect not permitted.", relativePath, response.StatusCode);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                throw new TraktClientException(TraktFailureKind.Unauthorized,
                    "Trakt rejected authentication credentials.", relativePath, response.StatusCode);
            if (response.StatusCode != HttpStatusCode.Created && response.StatusCode != HttpStatusCode.OK)
                throw new TraktClientException(TraktFailureKind.HttpError,
                    $"Trakt server returned HTTP status {(int)response.StatusCode}.", relativePath, response.StatusCode);

            byte[] bytes;
            try
            {
                bytes = await ReadBoundedStreamAsync(
                    response.Content, _options.MaxResponseBytesPerPage, relativePath, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TraktClientException(TraktFailureKind.Network, "Trakt write response timed out; outcome is unknown.", relativePath);
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException)
            {
                throw new TraktClientException(TraktFailureKind.Network, "Trakt write response could not be read; outcome is unknown.", relativePath);
            }

            if (bytes.Length == 0)
            {
                // An empty 2xx body for a batch item write accounts for nothing; returning
                // {} read as success and drained the pending list action. List creation
                // keeps the legacy empty-object result.
                if (IsBatchItemWritePath(relativePath) || IsCreateListPath(relativePath))
                    throw new TraktClientException(TraktFailureKind.InvalidResponse,
                        "Empty Trakt list write response; outcome is unrecognized.", relativePath, response.StatusCode);
                using var emptyDoc = JsonDocument.Parse("{}");
                return emptyDoc.RootElement.Clone();
            }

            try
            {
                using var document = JsonDocument.Parse(bytes);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    throw new TraktClientException(TraktFailureKind.InvalidResponse,
                        "Expected JSON object payload for list write.", relativePath, response.StatusCode);
                if (IsBatchItemWritePath(relativePath))
                    ValidateBatchItemWriteResponse(document.RootElement, relativePath, response.StatusCode);
                if (IsCreateListPath(relativePath))
                    ValidateCreateListResponse(document.RootElement, relativePath, response.StatusCode);
                return document.RootElement.Clone();
            }
            catch (JsonException)
            {
                throw new TraktClientException(TraktFailureKind.InvalidResponse,
                    "Malformed JSON received for list write.", relativePath, response.StatusCode);
            }
        }
    }

    private static bool IsCreateListPath(string relativePath) =>
        string.Equals(relativePath, "users/me/lists", StringComparison.Ordinal);

    /// <summary>
    /// Audit 2026-12-29: a create-list 2xx without <c>ids.trakt</c> read as
    /// success, the caller left the local list unlinked, and every later sync
    /// created another same-name remote list. Fail visibly instead; adopting a
    /// same-name remote list before creating is the remaining caller-side half.
    /// </summary>
    private static void ValidateCreateListResponse(JsonElement root, string relativePath, HttpStatusCode statusCode)
    {
        if (!TryGetObjectProperty(root, "ids", out var idsEl) ||
            !idsEl.TryGetProperty("trakt", out var traktEl) ||
            traktEl.ValueKind != JsonValueKind.Number ||
            !traktEl.TryGetInt64(out var traktId) ||
            traktId <= 0)
        {
            throw new TraktClientException(TraktFailureKind.InvalidResponse,
                "Unrecognized Trakt create-list response: missing ids.trakt.", relativePath, statusCode);
        }
    }

    private static bool IsBatchItemWritePath(string relativePath) =>
        relativePath.EndsWith("/items", StringComparison.Ordinal) ||
        relativePath.EndsWith("/items/remove", StringComparison.Ordinal) ||
        string.Equals(relativePath, "sync/watchlist", StringComparison.Ordinal) ||
        string.Equals(relativePath, "sync/watchlist/remove", StringComparison.Ordinal);

    /// <summary>
    /// Same accounting rule as the sync batch writer: a batch item write must report at
    /// least one recognized section with non-negative counts, and an add must account for
    /// at least one item (added/existing/not_found). Otherwise the caller would treat an
    /// empty or shape-changed 2xx body as success and delete the pending list action.
    /// </summary>
    private static void ValidateBatchItemWriteResponse(JsonElement root, string relativePath, HttpStatusCode statusCode)
    {
        var isRemove = relativePath.EndsWith("/remove", StringComparison.Ordinal);
        var recognizedSection = false;
        var accounted = 0;
        foreach (var section in new[] { "added", "deleted", "existing" })
        {
            if (!root.TryGetProperty(section, out var sectionEl))
            {
                continue;
            }

            if (sectionEl.ValueKind != JsonValueKind.Object)
            {
                throw new TraktClientException(TraktFailureKind.InvalidResponse,
                    $"Unrecognized Trakt list write response: '{section}' is not an object.", relativePath, statusCode);
            }

            recognizedSection = true;
            foreach (var kind in new[] { "movies", "shows", "seasons", "episodes" })
            {
                if (!sectionEl.TryGetProperty(kind, out var countEl))
                {
                    continue;
                }

                if (countEl.ValueKind != JsonValueKind.Number ||
                    !countEl.TryGetInt32(out var value) ||
                    value < 0 ||
                    value > MaxAccountedCountPerKind)
                {
                    throw new TraktClientException(TraktFailureKind.InvalidResponse,
                        $"Unrecognized Trakt list write response: '{section}.{kind}' is not a plausible count.", relativePath, statusCode);
                }

                accounted += value;
            }
        }

        if (!IsNotFoundSectionWellFormed(root))
        {
            throw new TraktClientException(TraktFailureKind.InvalidResponse,
                "Unrecognized Trakt list write response: 'not_found' is malformed.", relativePath, statusCode);
        }

        var notFoundCount = 0;
        if (TryGetObjectProperty(root, "not_found", out var notFoundEl))
        {
            recognizedSection = true;
            foreach (var kind in new[] { "movies", "shows", "seasons", "episodes" })
            {
                if (TryGetArrayProperty(notFoundEl, kind, out var items))
                {
                    notFoundCount += items.GetArrayLength();
                }
            }
        }

        if (!recognizedSection || (accounted == 0 && notFoundCount == 0 && !isRemove))
        {
            throw new TraktClientException(TraktFailureKind.InvalidResponse,
                "Unrecognized Trakt list write response: no item was accounted for.", relativePath, statusCode);
        }
    }
}
