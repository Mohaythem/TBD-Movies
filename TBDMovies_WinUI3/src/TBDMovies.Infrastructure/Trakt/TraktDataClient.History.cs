using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using TBDMovies.Application.Trakt;

namespace TBDMovies.Infrastructure.Trakt;

public sealed partial class TraktDataClient
{
    private static readonly JsonSerializerOptions HistorySerializerOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public async Task<JsonElement> AddHistoryAsync(
        TraktSyncHistoryPayload payload,
        string clientId,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);

        return await SendHistoryMutationAsync("sync/history", payload, clientId, accessToken, cancellationToken).ConfigureAwait(false);
    }

    public async Task<JsonElement> RemoveHistoryAsync(
        TraktSyncHistoryPayload payload,
        string clientId,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);

        return await SendHistoryMutationAsync("sync/history/remove", payload, clientId, accessToken, cancellationToken).ConfigureAwait(false);
    }

    private async Task<JsonElement> SendHistoryMutationAsync(
        string relativePath,
        TraktSyncHistoryPayload payload,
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
            JsonSerializer.Serialize(payload, HistorySerializerOptions),
            Encoding.UTF8,
            "application/json");

        HttpResponseMessage response;
        using var timeout = CreateRequestTimeoutCts(cancellationToken);
        try
        {
            // Mutations are deliberately sent exactly once. No blind retries.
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
                "Network error occurred while mutating Trakt history.", relativePath);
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
                throw new TraktClientException(TraktFailureKind.Network, "Trakt history response timed out; outcome is unknown.", relativePath);
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException)
            {
                throw new TraktClientException(TraktFailureKind.Network, "Trakt history response could not be read; outcome is unknown.", relativePath);
            }

            try
            {
                using var document = JsonDocument.Parse(bytes);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    throw new TraktClientException(TraktFailureKind.InvalidResponse,
                        "Expected JSON object payload for history mutation.", relativePath, response.StatusCode);
                ValidateHistoryWriteResponse(document.RootElement, relativePath, response.StatusCode);
                return document.RootElement.Clone();
            }
            catch (JsonException)
            {
                throw new TraktClientException(TraktFailureKind.InvalidResponse,
                    "Malformed JSON received for history mutation.", relativePath, response.StatusCode);
            }
        }
    }

    /// <summary>
    /// Audit 2026-12-29 (High): history writes accepted any JSON object as
    /// success, so a <c>{}</c> or zero-accounting 2xx body retired the pending
    /// watched/unwatched row as if the mutation had landed — the play never
    /// reached Trakt (add) or the remote history survived and later resurrected
    /// "watched" locally (remove). Same accounting rule as the other sync
    /// writers: a recognized section with non-negative counts is required, an
    /// add must account for at least one item (added/existing/not_found — the
    /// caller still surfaces not_found itself), and a remove may delete zero
    /// (already absent is the desired end state) but must still be recognized.
    /// </summary>
    private static void ValidateHistoryWriteResponse(JsonElement root, string relativePath, HttpStatusCode statusCode)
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
                    $"Unrecognized Trakt history response: '{section}' is not an object.", relativePath, statusCode);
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
                        $"Unrecognized Trakt history response: '{section}.{kind}' is not a plausible count.", relativePath, statusCode);
                }

                accounted += value;
            }
        }

        if (!IsNotFoundSectionWellFormed(root))
        {
            throw new TraktClientException(TraktFailureKind.InvalidResponse,
                "Unrecognized Trakt history response: 'not_found' is malformed.", relativePath, statusCode);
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
                "Unrecognized Trakt history response: no item was accounted for.", relativePath, statusCode);
        }
    }
}
