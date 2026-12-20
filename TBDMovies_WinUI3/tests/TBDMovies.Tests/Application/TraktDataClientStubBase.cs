using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TBDMovies.Application.Trakt;

namespace TBDMovies.Tests.Application;

/// <summary>
/// Test-only base stub for <see cref="ITraktDataClient"/> fakes so production interfaces
/// remain strictly free of fake-success default interface implementations.
/// </summary>
internal abstract class TraktDataClientStubBase : ITraktDataClient
{
    public virtual Task<JsonElement> GetAccountAsync(
        string clientId,
        string accessToken,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(default(JsonElement));

    public virtual Task<JsonElement> GetResourceAsync(
        TraktResourceSpec resource,
        string clientId,
        string accessToken,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(default(JsonElement));

    public virtual Task<JsonElement> AddHistoryAsync(
        TraktSyncHistoryPayload payload,
        string clientId,
        string accessToken,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(default(JsonElement));

    public virtual Task<JsonElement> RemoveHistoryAsync(
        TraktSyncHistoryPayload payload,
        string clientId,
        string accessToken,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(default(JsonElement));

    public virtual Task<TraktSyncWriteResult> AddWatchlistAsync(
        long tmdbId,
        TraktMediaKind kind,
        string token,
        string? clientId = null,
        CancellationToken ct = default) =>
        Task.FromResult(new TraktSyncWriteResult(true, 1));

    public virtual Task<TraktSyncWriteResult> RemoveWatchlistAsync(
        long tmdbId,
        TraktMediaKind kind,
        string token,
        string? clientId = null,
        CancellationToken ct = default) =>
        Task.FromResult(new TraktSyncWriteResult(true, 1));

    public virtual Task<TraktSyncWriteResult> AddFavoriteAsync(
        long tmdbId,
        TraktMediaKind kind,
        string token,
        string? clientId = null,
        CancellationToken ct = default) =>
        Task.FromResult(new TraktSyncWriteResult(true, 1));

    public virtual Task<TraktSyncWriteResult> RemoveFavoriteAsync(
        long tmdbId,
        TraktMediaKind kind,
        string token,
        string? clientId = null,
        CancellationToken ct = default) =>
        Task.FromResult(new TraktSyncWriteResult(true, 1));

    public virtual Task<TraktSyncWriteResult> AddFavoritesBatchAsync(
        IReadOnlyList<long>? movieTmdbIds,
        IReadOnlyList<long>? showTmdbIds,
        string token,
        string? clientId = null,
        CancellationToken ct = default) =>
        Task.FromResult(new TraktSyncWriteResult(true, 0));

    public virtual Task<TraktSyncWriteResult> RemoveFavoritesBatchAsync(
        IReadOnlyList<long>? movieTmdbIds,
        IReadOnlyList<long>? showTmdbIds,
        string token,
        string? clientId = null,
        CancellationToken ct = default) =>
        Task.FromResult(new TraktSyncWriteResult(true, 0));

    public virtual Task<TraktSyncWriteResult> AddWatchlistBatchAsync(
        IReadOnlyList<long>? movieTmdbIds,
        IReadOnlyList<long>? showTmdbIds,
        string token,
        string? clientId = null,
        CancellationToken ct = default) =>
        Task.FromResult(new TraktSyncWriteResult(true, 0));

    public virtual Task<TraktSyncWriteResult> RemoveWatchlistBatchAsync(
        IReadOnlyList<long>? movieTmdbIds,
        IReadOnlyList<long>? showTmdbIds,
        string token,
        string? clientId = null,
        CancellationToken ct = default) =>
        Task.FromResult(new TraktSyncWriteResult(true, 0));

    public virtual Task<TraktSyncWriteResult> SetRatingAsync(
        string mediaKind,
        int tmdbId,
        int? seasonNumber,
        int? episodeNumber,
        int rating,
        DateTimeOffset ratedAt,
        string token,
        string? clientId = null,
        CancellationToken ct = default) =>
        Task.FromResult(new TraktSyncWriteResult(true, 1));

    public virtual Task<TraktSyncWriteResult> RemoveRatingAsync(
        string mediaKind,
        int tmdbId,
        int? seasonNumber,
        int? episodeNumber,
        string token,
        string? clientId = null,
        CancellationToken ct = default) =>
        Task.FromResult(new TraktSyncWriteResult(true, 1));

    public virtual Task<TraktSyncWriteResult> AddCollectionBatchAsync(
        IReadOnlyList<long>? movieTmdbIds,
        IReadOnlyList<long>? showTmdbIds,
        string token,
        string? clientId = null,
        CancellationToken ct = default) =>
        Task.FromResult(new TraktSyncWriteResult(true, (movieTmdbIds?.Count ?? 0) + (showTmdbIds?.Count ?? 0)));

    public virtual Task<TraktScrobbleResult> ScrobbleStartAsync(
        TraktScrobblePayload payload,
        string clientId,
        string accessToken,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new TraktScrobbleResult(true, "start", payload.Progress));

    public virtual Task<TraktScrobbleResult> ScrobblePauseAsync(
        TraktScrobblePayload payload,
        string clientId,
        string accessToken,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new TraktScrobbleResult(true, "pause", payload.Progress));

    public virtual Task<TraktScrobbleResult> ScrobbleStopAsync(
        TraktScrobblePayload payload,
        string clientId,
        string accessToken,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new TraktScrobbleResult(true, payload.Progress >= 80.0 ? "scrobble" : "pause", payload.Progress));
}

/// <summary>
/// Test-only base stub for fakes implementing both <see cref="ITraktDataClient"/> and <see cref="ITraktListWriter"/>.
/// </summary>
internal abstract class TraktListWriterDataClientStubBase : TraktDataClientStubBase, ITraktListWriter
{
    public virtual Task<JsonElement> AddMovieToListAsync(
        long? listId,
        long tmdbId,
        string clientId,
        string accessToken,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(default(JsonElement));

    public virtual Task<JsonElement> RemoveMovieFromListAsync(
        long? listId,
        long tmdbId,
        string clientId,
        string accessToken,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(default(JsonElement));

    public virtual Task<JsonElement> AddShowToListAsync(
        long? listId,
        long tmdbId,
        string clientId,
        string accessToken,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(default(JsonElement));

    public virtual Task<JsonElement> RemoveShowFromListAsync(
        long? listId,
        long tmdbId,
        string clientId,
        string accessToken,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(default(JsonElement));

    public virtual Task<JsonElement> AddItemsToListAsync(
        long? listId,
        IReadOnlyList<long>? movieTmdbIds,
        IReadOnlyList<long>? showTmdbIds,
        string clientId,
        string accessToken,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(default(JsonElement));

    public virtual Task<JsonElement> RemoveItemsFromListAsync(
        long? listId,
        IReadOnlyList<long>? movieTmdbIds,
        IReadOnlyList<long>? showTmdbIds,
        string clientId,
        string accessToken,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(default(JsonElement));

    public virtual Task<JsonElement> CreateCustomListAsync(
        string name,
        string? description,
        string privacy,
        string clientId,
        string accessToken,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(default(JsonElement));

    public virtual Task DeleteCustomListAsync(
        long listId,
        string clientId,
        string accessToken,
        CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}
