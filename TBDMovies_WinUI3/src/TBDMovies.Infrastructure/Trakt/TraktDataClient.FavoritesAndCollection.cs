using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TBDMovies.Application.Trakt;

namespace TBDMovies.Infrastructure.Trakt;

public sealed partial class TraktDataClient
{
    public async Task<TraktSyncWriteResult> AddFavoriteAsync(
        long tmdbId,
        TraktMediaKind kind,
        string token,
        string? clientId = null,
        CancellationToken ct = default)
    {
        return await SendFavoriteMutationAsync("sync/favorites", tmdbId, kind, token, clientId, ct).ConfigureAwait(false);
    }

    public async Task<TraktSyncWriteResult> RemoveFavoriteAsync(
        long tmdbId,
        TraktMediaKind kind,
        string token,
        string? clientId = null,
        CancellationToken ct = default)
    {
        return await SendFavoriteMutationAsync("sync/favorites/remove", tmdbId, kind, token, clientId, ct).ConfigureAwait(false);
    }

    public async Task<TraktSyncWriteResult> AddFavoritesBatchAsync(
        IReadOnlyList<long>? movieTmdbIds,
        IReadOnlyList<long>? showTmdbIds,
        string token,
        string? clientId = null,
        CancellationToken ct = default)
    {
        return await SendChunkedBatchPayloadAsync("sync/favorites", movieTmdbIds, showTmdbIds, token, clientId, ct).ConfigureAwait(false);
    }

    public Task<TraktSyncWriteResult> RemoveFavoritesBatchAsync(
        IReadOnlyList<long>? movieTmdbIds,
        IReadOnlyList<long>? showTmdbIds,
        string token,
        string? clientId = null,
        CancellationToken ct = default)
    {
        return SendChunkedBatchPayloadAsync("sync/favorites/remove", movieTmdbIds, showTmdbIds, token, clientId, ct);
    }

    public Task<TraktSyncWriteResult> SetRatingAsync(
        string mediaKind,
        int tmdbId,
        int? seasonNumber,
        int? episodeNumber,
        int rating,
        DateTimeOffset ratedAt,
        string token,
        string? clientId = null,
        CancellationToken ct = default)
    {
        if (rating is < 1 or > 10) return Task.FromResult(new TraktSyncWriteResult(false, 0, "Rating must be 1-10"));
        return SendRatingMutationAsync("sync/ratings", mediaKind, tmdbId, seasonNumber, episodeNumber, rating, ratedAt, token, clientId, ct);
    }

    public Task<TraktSyncWriteResult> RemoveRatingAsync(
        string mediaKind,
        int tmdbId,
        int? seasonNumber,
        int? episodeNumber,
        string token,
        string? clientId = null,
        CancellationToken ct = default)
    {
        return SendRatingMutationAsync("sync/ratings/remove", mediaKind, tmdbId, seasonNumber, episodeNumber, null, null, token, clientId, ct);
    }

    private Task<TraktSyncWriteResult> SendRatingMutationAsync(
        string relativePath,
        string mediaKind,
        int tmdbId,
        int? seasonNumber,
        int? episodeNumber,
        int? rating,
        DateTimeOffset? ratedAt,
        string token,
        string? clientId,
        CancellationToken ct)
    {
        if (tmdbId <= 0) return Task.FromResult(new TraktSyncWriteResult(false, 0, "Invalid tmdbId"));
        if (string.IsNullOrWhiteSpace(token)) return Task.FromResult(new TraktSyncWriteResult(false, 0, "Missing token"));
        if (string.IsNullOrWhiteSpace(mediaKind)) return Task.FromResult(new TraktSyncWriteResult(false, 0, "Invalid mediaKind"));

        var normKind = mediaKind.Trim().ToUpperInvariant();
        var ratedAtIso = ratedAt?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        object payloadObject;
        switch (normKind)
        {
            case "EPISODE":
            {
                if (!seasonNumber.HasValue || seasonNumber.Value < 0 || !episodeNumber.HasValue || episodeNumber.Value <= 0)
                    return Task.FromResult(new TraktSyncWriteResult(false, 0, "Episode rating requires valid seasonNumber and episodeNumber"));

                object epObj = rating.HasValue
                    ? new { number = episodeNumber.Value, rating = rating.Value, rated_at = ratedAtIso }
                    : new { number = episodeNumber.Value };
                payloadObject = new
                {
                    shows = new[]
                    {
                        new
                        {
                            ids = new { tmdb = tmdbId },
                            seasons = new[]
                            {
                                new
                                {
                                    number = seasonNumber.Value,
                                    episodes = new[] { epObj }
                                }
                            }
                        }
                    }
                };
                break;
            }
            case "SEASON":
            {
                if (!seasonNumber.HasValue || seasonNumber.Value < 0)
                    return Task.FromResult(new TraktSyncWriteResult(false, 0, "Season rating requires a valid seasonNumber"));

                object seasonObj = rating.HasValue
                    ? new { number = seasonNumber.Value, rating = rating.Value, rated_at = ratedAtIso }
                    : new { number = seasonNumber.Value };
                payloadObject = new
                {
                    shows = new[]
                    {
                        new
                        {
                            ids = new { tmdb = tmdbId },
                            seasons = new[] { seasonObj }
                        }
                    }
                };
                break;
            }
            case "SHOW":
            {
                object showObj = rating.HasValue
                    ? new { ids = new { tmdb = tmdbId }, rating = rating.Value, rated_at = ratedAtIso }
                    : new { ids = new { tmdb = tmdbId } };
                payloadObject = new { shows = new[] { showObj } };
                break;
            }
            case "MOVIE":
            {
                object movieObj = rating.HasValue
                    ? new { ids = new { tmdb = tmdbId }, rating = rating.Value, rated_at = ratedAtIso }
                    : new { ids = new { tmdb = tmdbId } };
                payloadObject = new { movies = new[] { movieObj } };
                break;
            }
            default:
                return Task.FromResult(new TraktSyncWriteResult(false, 0, $"Unsupported mediaKind: {mediaKind}"));
        }

        return SendBatchSyncPayloadAsync(relativePath, payloadObject, token, clientId, ct);
    }

    private async Task<TraktSyncWriteResult> SendChunkedBatchPayloadAsync(
        string relativePath,
        IReadOnlyList<long>? movieTmdbIds,
        IReadOnlyList<long>? showTmdbIds,
        string token,
        string? clientId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token)) return new TraktSyncWriteResult(false, 0, "Missing token");
        var movies = movieTmdbIds?.Where(id => id > 0).Distinct().ToList() ?? [];
        var shows = showTmdbIds?.Where(id => id > 0).Distinct().ToList() ?? [];
        if (movies.Count == 0 && shows.Count == 0)
            return new TraktSyncWriteResult(true, 0);

        const int chunkSize = 100;
        int totalAffected = 0;
        int movieIdx = 0;
        int showIdx = 0;

        while (movieIdx < movies.Count || showIdx < shows.Count)
        {
            ct.ThrowIfCancellationRequested();
            var startMovieIdx = movieIdx;
            var startShowIdx = showIdx;

            var moviesTake = Math.Min(chunkSize, movies.Count - movieIdx);
            var chunkMovies = movies.GetRange(movieIdx, moviesTake);
            movieIdx += moviesTake;

            var showsTake = Math.Min(chunkSize - moviesTake, shows.Count - showIdx);
            var chunkShows = showsTake > 0 ? shows.GetRange(showIdx, showsTake) : [];
            showIdx += showsTake;

            var payload = new
            {
                movies = chunkMovies.Select(id => new { ids = new { tmdb = id } }).ToArray(),
                shows = chunkShows.Select(id => new { ids = new { tmdb = id } }).ToArray()
            };

            var res = await SendBatchSyncPayloadAsync(relativePath, payload, token, clientId, ct).ConfigureAwait(false);
            if (!res.Success)
            {
                if (res.IsAccountLimitExceeded)
                {
                    var remainingMovies = movies.GetRange(startMovieIdx, movies.Count - startMovieIdx);
                    var remainingShows = shows.GetRange(startShowIdx, shows.Count - startShowIdx);
                    return new TraktSyncWriteResult(
                        false,
                        totalAffected,
                        res.Error,
                        IsAccountLimitExceeded: true,
                        UnprocessedMovieTmdbIds: remainingMovies,
                        UnprocessedShowTmdbIds: remainingShows);
                }
                // Partial failure (e.g. some items not_found): keep the affected
                // count and unmatched ids instead of discarding them. Callers keep
                // the batch pending; re-sending is idempotent.
                return new TraktSyncWriteResult(
                    false,
                    totalAffected + res.AddedOrRemovedCount,
                    res.Error,
                    UnprocessedMovieTmdbIds: res.UnprocessedMovieTmdbIds,
                    UnprocessedShowTmdbIds: res.UnprocessedShowTmdbIds);
            }
            totalAffected += res.AddedOrRemovedCount;
        }

        return new TraktSyncWriteResult(true, totalAffected);
    }

    public async Task<TraktSyncWriteResult> AddCollectionBatchAsync(
        IReadOnlyList<long>? movieTmdbIds,
        IReadOnlyList<long>? showTmdbIds,
        string token,
        string? clientId = null,
        CancellationToken ct = default)
    {
        return await SendChunkedBatchPayloadAsync("sync/collection", movieTmdbIds, showTmdbIds, token, clientId, ct).ConfigureAwait(false);
    }

    private async Task<TraktSyncWriteResult> SendFavoriteMutationAsync(
        string relativePath,
        long tmdbId,
        TraktMediaKind kind,
        string token,
        string? clientId,
        CancellationToken ct)
    {
        if (tmdbId <= 0) return new TraktSyncWriteResult(false, 0, "Invalid tmdbId");
        if (string.IsNullOrWhiteSpace(token)) return new TraktSyncWriteResult(false, 0, "Missing token");

        // Audit 2026-12-29: any non-Show kind (Season/Episode/invalid cast)
        // silently became a MOVIE entry with that TMDB id. Fail instead.
        object payloadObject = kind switch
        {
            TraktMediaKind.Show => new { shows = new[] { new { ids = new { tmdb = tmdbId } } } },
            TraktMediaKind.Movie => new { movies = new[] { new { ids = new { tmdb = tmdbId } } } },
            _ => null!
        };
        if (payloadObject is null)
            return new TraktSyncWriteResult(false, 0, $"Unsupported media kind: {kind}");

        return await SendBatchSyncPayloadAsync(relativePath, payloadObject, token, clientId, ct).ConfigureAwait(false);
    }

    private async Task<TraktSyncWriteResult> SendBatchSyncPayloadAsync(
        string relativePath,
        object payload,
        string token,
        string? clientId,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var uri = new Uri($"{TraktDataConfig.ApiBaseUrl}/{relativePath}");
        var effectiveClientId = string.IsNullOrWhiteSpace(clientId) ? TraktDefaults.OfficialClientId : clientId;
        int attempt = 0;

        while (true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, uri);
            TraktRequestHeaders.IdentifyApplication(request);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Add("trakt-api-key", effectiveClientId);
            request.Headers.Add("trakt-api-version", TraktDataConfig.ApiVersion);

            request.Content = new StringContent(
                JsonSerializer.Serialize(payload),
                Encoding.UTF8,
                "application/json");

            using var timeout = CreateRequestTimeoutCts(ct);

            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (attempt >= _options.MaxRateLimitRetries)
                {
                    return new TraktSyncWriteResult(false, 0, ex.Message);
                }
                var delay = CalculateRetryDelay(null, attempt);
                if (delay > _options.MaxRateLimitDelayOrDefault)
                {
                    return new TraktSyncWriteResult(
                        false,
                        0,
                        $"Network retry delay {delay.TotalSeconds:F1}s exceeded maximum allowable {_options.MaxRateLimitDelayOrDefault.TotalSeconds:F1}s.");
                }
                await _delayAsync(delay, ct).ConfigureAwait(false);
                attempt++;
                continue;
            }

            using (response)
            {
                if (response.StatusCode == HttpStatusCode.TooManyRequests ||
                    response.StatusCode == HttpStatusCode.BadGateway ||
                    response.StatusCode == HttpStatusCode.ServiceUnavailable ||
                    response.StatusCode == HttpStatusCode.GatewayTimeout)
                {
                    if (attempt >= _options.MaxRateLimitRetries)
                    {
                        return new TraktSyncWriteResult(false, 0, $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
                    }
                    var delay = CalculateRetryDelay(response.Headers.RetryAfter, attempt);
                    if (delay > _options.MaxRateLimitDelayOrDefault)
                    {
                        return new TraktSyncWriteResult(
                            false,
                            0,
                            $"Retry delay {delay.TotalSeconds:F1}s for HTTP {(int)response.StatusCode} exceeded maximum allowable {_options.MaxRateLimitDelayOrDefault.TotalSeconds:F1}s.");
                    }
                    // Audit 2026-12-29: release the response (and its connection)
                    // before the backoff instead of holding it for up to 60s.
                    response.Dispose();
                    await _delayAsync(delay, ct).ConfigureAwait(false);
                    attempt++;
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    if (response.StatusCode == HttpStatusCode.Unauthorized)
                    {
                        throw new TraktClientException(
                            TraktFailureKind.Unauthorized,
                            "Trakt rejected authentication credentials (HTTP 401).",
                            relativePath,
                            HttpStatusCode.Unauthorized);
                    }
                    if ((int)response.StatusCode == 420)
                    {
                        return new TraktSyncWriteResult(
                            false,
                            0,
                            "HTTP 420 Account limit exceeded",
                            IsAccountLimitExceeded: true);
                    }
                    return new TraktSyncWriteResult(false, 0, $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
                }

                byte[] bytes;
                try
                {
                    bytes = await ReadBoundedStreamAsync(
                        response.Content, _options.MaxResponseBytesPerPage, relativePath, timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return new TraktSyncWriteResult(false, 0, "Trakt response timed out.");
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or TraktClientException)
                {
                    return new TraktSyncWriteResult(false, 0, ex.Message);
                }

                try
                {
                    using var doc = JsonDocument.Parse(bytes);
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                    {
                        return new TraktSyncWriteResult(false, 0, "Expected JSON object in Trakt sync response.");
                    }

                    // A 2xx body that accounts for nothing must not read as success: callers
                    // treat Success as terminal and delete the pending favorite/watchlist/
                    // rating row, so an empty or shape-changed body ({}, counts only in
                    // unexpected sections, negative counts) would silently drop the queued
                    // action with no retry. Require at least one recognized section, reject
                    // malformed/negative counts, and sum every section - a mixed
                    // added+existing batch previously counted only the first non-zero one.
                    var isRemove = relativePath.EndsWith("/remove", StringComparison.Ordinal);
                    int count = 0;
                    var recognizedSection = false;
                    foreach (var section in new[] { "added", "deleted", "existing" })
                    {
                        if (!root.TryGetProperty(section, out var sectionEl))
                        {
                            continue;
                        }

                        if (sectionEl.ValueKind != JsonValueKind.Object)
                        {
                            return new TraktSyncWriteResult(false, 0, $"Unrecognized Trakt sync response: '{section}' is not an object.");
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
                                return new TraktSyncWriteResult(false, 0, $"Unrecognized Trakt sync response: '{section}.{kind}' is not a plausible count.");
                            }

                            count += value;
                        }
                    }

                    if (!IsNotFoundSectionWellFormed(root))
                    {
                        return new TraktSyncWriteResult(false, 0, "Unrecognized Trakt sync response: 'not_found' is malformed.");
                    }

                    var hasNotFoundSection = root.TryGetProperty("not_found", out var notFoundRaw) &&
                                             notFoundRaw.ValueKind == JsonValueKind.Object;
                    if (!recognizedSection && !hasNotFoundSection)
                    {
                        return new TraktSyncWriteResult(false, 0, "Unrecognized Trakt sync response: no added/deleted/existing/not_found section.");
                    }
                    // Partial not_found is not full success: even when other items in
                    // the batch were added/existing, unmatched items must surface as a
                    // failure (with the affected count and unmatched TMDB ids) so
                    // callers keep them pending instead of clearing and never retrying.
                    // /remove paths stay exempt: removing something Trakt does not
                    // have is already the desired end state.
                    var notFoundCount = 0;
                    var notFoundMovies = new List<long>();
                    var notFoundShows = new List<long>();
                    if (TryGetObjectProperty(root, "not_found", out var notFoundEl))
                    {
                        if (TryGetArrayProperty(notFoundEl, "movies", out var nfm))
                        {
                            notFoundCount += nfm.GetArrayLength();
                            CollectNotFoundTmdbIds(nfm, notFoundMovies);
                        }
                        if (TryGetArrayProperty(notFoundEl, "shows", out var nfs))
                        {
                            notFoundCount += nfs.GetArrayLength();
                            CollectNotFoundTmdbIds(nfs, notFoundShows);
                        }
                        if (TryGetArrayProperty(notFoundEl, "seasons", out var nfse)) notFoundCount += nfse.GetArrayLength();
                        if (TryGetArrayProperty(notFoundEl, "episodes", out var nfep)) notFoundCount += nfep.GetArrayLength();
                    }

                    if (notFoundCount > 0 && !isRemove)
                    {
                        return new TraktSyncWriteResult(
                            false,
                            count,
                            $"Trakt could not match {notFoundCount} item(s) (not_found)",
                            UnprocessedMovieTmdbIds: notFoundMovies.Count > 0 ? notFoundMovies : null,
                            UnprocessedShowTmdbIds: notFoundShows.Count > 0 ? notFoundShows : null);
                    }

                    // Sections present but accounting for zero items on an add path is the
                    // same silent-drop hazard as an empty body. A remove that deleted zero
                    // (already absent) is the desired end state and stays success.
                    if (count == 0 && notFoundCount == 0 && !isRemove)
                    {
                        return new TraktSyncWriteResult(false, 0, "Unrecognized Trakt sync response: no item was added, existing, or not_found.");
                    }

                    return new TraktSyncWriteResult(true, count);
                }
                catch (JsonException ex)
                {
                    return new TraktSyncWriteResult(false, 0, $"Malformed JSON: {ex.Message}");
                }
            }
        }
    }

    private static void CollectNotFoundTmdbIds(JsonElement items, List<long> destination)
    {
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object &&
                TryGetObjectProperty(item, "ids", out var idsEl) &&
                idsEl.TryGetProperty("tmdb", out var tmdbEl) &&
                tmdbEl.ValueKind == JsonValueKind.Number &&
                tmdbEl.TryGetInt64(out var tmdbId) &&
                tmdbId > 0)
            {
                destination.Add(tmdbId);
            }
        }
    }
}
