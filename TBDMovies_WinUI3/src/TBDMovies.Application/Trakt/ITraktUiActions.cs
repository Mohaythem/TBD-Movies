using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TBDMovies.Application.Trakt;

/// <summary>
/// Unified UI coordinator contract for Trakt authentication, background synchronization,
/// and offline cache access. Enforces a single coordinator gate, generation isolation,
/// and active-session boundary enforcement.
/// </summary>
public interface ITraktUiActions
{
    /// <summary>
    /// Raised whenever Trakt synchronization completes and the local cache has been updated.
    /// </summary>
    event System.EventHandler? SyncCompleted;

    /// <summary>
    /// Raised whenever Trakt synchronization transitions out of an active syncing state
    /// (including aborted, offline, or failed sync runs) so UI surfaces can reset progress.
    /// </summary>
    event System.EventHandler? SyncStateChanged;

    /// <summary>
    /// Raised during Trakt synchronization to report granular progress.
    /// </summary>
    event System.EventHandler<TraktSyncProgress>? SyncProgressChanged;

    /// <summary>
    /// Gets the current immutable synchronization and authentication state snapshot.
    /// Thread-safe and lock-free.
    /// </summary>
    TraktSyncState GetSyncState();

    /// <summary>
    /// Initiates Trakt device code authorization. Cancels any active synchronization.
    /// </summary>
    Task<TraktDeviceCode> BeginAuthAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Completes Trakt device authorization by polling for user confirmation.
    /// </summary>
    Task<TraktAuthState> CompleteAuthAsync(TraktDeviceCode deviceCode, CancellationToken cancellationToken = default);

    /// <summary>
    /// Disconnects Trakt account, immediately cancels all active network operations,
    /// clears secret credentials, and publishes disconnected state.
    /// Retains explicit last account offline cache.
    /// </summary>
    Task DisconnectAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes full Trakt read-only sync: verifies account UUID, fetches user lists,
    /// positive numeric list items, unfiltered watchlist, watched movies, watched shows,
    /// and raw history into cache.
    /// </summary>
    Task<TraktSyncResult> SyncAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrieves lightweight cache summaries for the specified account or active/last account.
    /// Filters out orphan deleted-list item rows.
    /// </summary>
    IReadOnlyList<TraktCacheSummary> GetCacheSummaries(string? accountId = null);

    /// <summary>
    /// Retrieves full custom list records for the specified account or active/last account.
    /// Preserves raw element order and custom fields.
    /// </summary>
    IReadOnlyList<TraktCustomList> GetLists(string? accountId = null);

    /// <summary>
    /// Retrieves all items for a custom list. Preserves raw element order, 64-bit IDs,
    /// and unknown/person entries. Returns empty if list was deleted or orphaned.
    /// </summary>
    IReadOnlyList<TraktListItem> GetListItems(long listId, string? accountId = null);

    /// <summary>
    /// Retrieves all unfiltered watchlist items.
    /// </summary>
    IReadOnlyList<TraktWatchlistItem> GetWatchlist(string? accountId = null);

    /// <summary>
    /// Retrieves all watched movies.
    /// </summary>
    IReadOnlyList<TraktWatchedMovie> GetWatchedMovies(string? accountId = null);

    /// <summary>
    /// Retrieves all watched shows with nested seasons and episode counts.
    /// </summary>
    IReadOnlyList<TraktWatchedShow> GetWatchedShows(string? accountId = null);

    /// <summary>
    /// Retrieves raw watch history events.
    /// </summary>
    IReadOnlyList<TraktHistoryItem> GetHistory(string? accountId = null);

    /// <summary>
    /// Retrieves the raw cache entry for a specific resource key without modifying state.
    /// </summary>
    TraktCacheEntry? GetRawResource(string resourceKey, string? accountId = null);

    /// <summary>
    /// Pushes movie watched/unwatched status to Trakt history.
    /// </summary>
    Task<bool> PushMovieWatchedAsync(int tmdbId, DateTimeOffset watchedAt, bool isWatched, CancellationToken ct = default);

    /// <summary>
    /// Moves one movie play on Trakt from <paramref name="previousWatchedAt"/> to
    /// <paramref name="newWatchedAt"/>: timestamped history/remove of the old play,
    /// then history add of the new one. Pushing only the new date would duplicate
    /// the play. Offline, nothing is queued (the pending queue cannot represent a
    /// timestamped remove) and false is returned.
    /// </summary>
    Task<bool> PushMovieWatchDateEditAsync(int tmdbId, DateTimeOffset previousWatchedAt, DateTimeOffset newWatchedAt, CancellationToken ct = default) => Task.FromResult(false);

    /// <summary>
    /// Pushes episode watched/unwatched status to Trakt history.
    /// </summary>
    Task<bool> PushEpisodeWatchedAsync(int showTmdbId, int seasonNumber, int episodeNumber, DateTimeOffset watchedAt, bool isWatched, CancellationToken ct = default);

    /// <summary>
    /// Pushes entire show watched/unwatched status to Trakt history.
    /// </summary>
    Task<bool> PushShowWatchedAsync(int showTmdbId, DateTimeOffset watchedAt, bool isWatched, CancellationToken ct = default) => Task.FromResult(false);

    /// <summary>
    /// Pushes movie addition/removal to Trakt watchlist.
    /// </summary>
    Task<bool> PushMovieWatchlistAsync(long tmdbId, bool inWatchlist, CancellationToken ct = default);

    /// <summary>
    /// Pushes show addition/removal to Trakt watchlist.
    /// </summary>
    Task<bool> PushShowWatchlistAsync(long tmdbId, bool inWatchlist, CancellationToken ct = default);

    /// <summary>
    /// Pushes movie addition/removal to Trakt favorites (with offline queueing support).
    /// </summary>
    Task<bool> PushMovieFavoriteAsync(long tmdbId, bool isFavorite, CancellationToken ct = default);

    /// <summary>
    /// Pushes show addition/removal to Trakt favorites (with offline queueing support).
    /// </summary>
    Task<bool> PushShowFavoriteAsync(long tmdbId, bool isFavorite, CancellationToken ct = default);

    /// <summary>
    /// Pushes custom list item addition/removal to Trakt (with offline queueing support).
    /// </summary>
    Task<bool> PushCustomListItemAsync(int localListId, TraktMediaKind kind, long tmdbId, bool isAdd, CancellationToken ct = default);

    /// <summary>
    /// Pushes a batch of movie and show favorites additions or removals to Trakt in a single operation.
    /// </summary>
    Task<bool> PushBatchFavoritesAsync(IReadOnlyList<long> movieTmdbIds, IReadOnlyList<long> showTmdbIds, bool isFavorite, CancellationToken ct = default);

    /// <summary>
    /// Pushes a batch of movie and show watchlist additions or removals to Trakt in a single operation.
    /// </summary>
    Task<bool> PushBatchWatchlistAsync(IReadOnlyList<long> movieTmdbIds, IReadOnlyList<long> showTmdbIds, bool isWatchlisted, CancellationToken ct = default);

    /// <summary>
    /// Pushes a batch of movie and show items to a custom list on Trakt in a single operation.
    /// </summary>
    Task<bool> PushBatchCustomListItemsAsync(int localListId, IReadOnlyList<long> movieTmdbIds, IReadOnlyList<long> showTmdbIds, bool isAdd, CancellationToken ct = default);

    Task<bool> PushMovieRatingAsync(int tmdbId, int? rating, DateTimeOffset ratedAt, CancellationToken ct = default) => Task.FromResult(false);

    Task<bool> PushShowRatingAsync(int tmdbId, int? rating, DateTimeOffset ratedAt, CancellationToken ct = default) => Task.FromResult(false);

    Task<bool> PushEpisodeRatingAsync(int showTmdbId, int seasonNumber, int episodeNumber, int? rating, DateTimeOffset ratedAt, CancellationToken ct = default) => Task.FromResult(false);

    IReadOnlyList<TraktCalendarEpisodeItem> GetCalendarEpisodes(string? accountId = null) =>
        Array.Empty<TraktCalendarEpisodeItem>();
}

