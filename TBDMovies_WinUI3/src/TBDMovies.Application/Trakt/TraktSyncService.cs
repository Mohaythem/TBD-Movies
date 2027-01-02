using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TBDMovies.Application.Diagnostics;
using TBDMovies.Application.Repositories;
using TBDMovies.Domain.Library.Personal;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("TBDMovies.Tests")]


namespace TBDMovies.Application.Trakt;

/// <summary>
/// Production UI sync coordinator for Trakt integrations.
/// Manages device authorization, background sync, offline cache reading,
/// thread-safe generation checks, immediate network cancellation on disconnect,
/// active session isolation, and safe error tracking without touching local catalog rows.
/// </summary>
public sealed partial class TraktSyncService : ITraktUiActions, ITraktListActions, IDisposable
{
    private const string LastAccountIdSettingsKey = "trakt_last_account_id";

    private readonly ITraktAuthService _authService;
    private readonly ITraktDataClient _dataClient;
    private readonly ITraktCacheRepository _cacheRepository;
    private readonly TraktAuthConfig _config;
    private readonly ISettingsRepository? _settingsRepository;
    private readonly TimeProvider _timeProvider;
    private readonly ITraktLocalSnapshotBuilder? _snapshotBuilder;
    private readonly IPersonalLibraryRepository? _personalLibraryRepository;
    private readonly IWatchHistoryRepository? _watchHistoryRepository;
    private readonly IShowPersonalRepository? _showPersonalRepository;
    private readonly Func<TraktMediaKind, int, string, int?, int?>? _ensureCloudMedia;
    private readonly Func<int, int?>? _resolveShowTmdbId;
    private readonly Func<TraktMediaKind, int, (int MediaFileId, double? DurationSeconds)?>? _resolvePlaybackFile;

    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly object _ctsLock = new();
    private readonly object _periodicLock = new();
    private CancellationTokenSource? _activeNetworkCts;
    private CancellationTokenSource? _periodicSyncCts;
    private Task? _periodicSyncTask;
    private long _generation;

    private string? _currentAccountId;
    private string? _lastAccountId;
    private volatile TraktSyncState _syncState;
    private volatile bool _disposed;

    /// <inheritdoc />
    public event EventHandler? SyncCompleted;

    /// <inheritdoc />
    public event EventHandler? SyncStateChanged;

    /// <inheritdoc />
    public event EventHandler<TraktSyncProgress>? SyncProgressChanged;

    private void ReportProgress(int currentStep, int totalSteps, string statusText)
    {
        try
        {
            SyncProgressChanged?.Invoke(this, new TraktSyncProgress(currentStep, totalSteps, statusText));
        }
        catch { }
    }

    // Minimum internal test seams for deterministic verification of gate boundary races
    internal Func<Task>? BeforeSyncRegistrationAsync { get; set; }
    internal Func<Task>? BeforeCompleteAuthRegistrationAsync { get; set; }
    internal Func<Task>? BeforeBeginAuthRegistrationAsync { get; set; }
    internal Action? OnCancelActiveNetworkFinished { get; set; }
    internal Action? AfterSyncStateRead { get; set; }

    public TraktSyncService(
        ITraktAuthService authService,
        ITraktDataClient dataClient,
        ITraktCacheRepository cacheRepository,
        TraktAuthConfig config,
        ISettingsRepository? settingsRepository = null,
        TimeProvider? timeProvider = null,
        ITraktLocalSnapshotBuilder? snapshotBuilder = null,
        IPersonalLibraryRepository? personalLibraryRepository = null,
        IWatchHistoryRepository? watchHistoryRepository = null,
        IShowPersonalRepository? showPersonalRepository = null,
        Func<TraktMediaKind, int, string, int?, int?>? ensureCloudMedia = null,
        Func<int, int?>? resolveShowTmdbId = null,
        Func<TraktMediaKind, int, (int MediaFileId, double? DurationSeconds)?>? resolvePlaybackFile = null)
    {
        _authService = authService ?? throw new ArgumentNullException(nameof(authService));
        _dataClient = dataClient ?? throw new ArgumentNullException(nameof(dataClient));
        _cacheRepository = cacheRepository ?? throw new ArgumentNullException(nameof(cacheRepository));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _settingsRepository = settingsRepository;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _snapshotBuilder = snapshotBuilder;
        _personalLibraryRepository = personalLibraryRepository;
        _watchHistoryRepository = watchHistoryRepository;
        _showPersonalRepository = showPersonalRepository;
        _ensureCloudMedia = ensureCloudMedia;
        _resolveShowTmdbId = resolveShowTmdbId;
        _resolvePlaybackFile = resolvePlaybackFile;

        var authState = _authService.GetAuthState();
        _currentAccountId = authState.IsConnected ? authState.AccountId : null;

        var persistedLastAccount = _settingsRepository?.Get(LastAccountIdSettingsKey);
        _lastAccountId = _currentAccountId ?? (string.IsNullOrWhiteSpace(persistedLastAccount) ? null : persistedLastAccount.Trim());

        _syncState = TraktSyncState.Initial(authState, _lastAccountId) with
        {
            FavoritesLimitReached = LoadLimitBlockedFavorites().Count > 0
        };

        if (authState.IsConnected && !authState.RequiresReconnect)
        {
            StartPeriodicSync();
        }
    }


    /// <inheritdoc />
    public TraktSyncState GetSyncState()
    {
        var authState = _authService.GetAuthState();
        var current = _syncState;
        AfterSyncStateRead?.Invoke();
        // Readers must never republish a snapshot captured before a writer completed.
        return current.AuthState == authState ? current : current with { AuthState = authState };
    }

    /// <inheritdoc />
    public async Task<TraktDeviceCode> BeginAuthAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Invalidate active operations before acquiring gate
        var currentGen = CancelActiveNetwork();

        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (BeforeBeginAuthRegistrationAsync != null)
            {
                await BeforeBeginAuthRegistrationAsync();
            }

            CancellationTokenSource linkedCts;
            lock (_ctsLock)
            {
                if (_disposed || Interlocked.Read(ref _generation) != currentGen)
                {
                    throw new OperationCanceledException("BeginAuth superseded or cancelled before registration.");
                }

                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                _activeNetworkCts = linkedCts;
            }

            try
            {
                var opToken = linkedCts.Token;
                opToken.ThrowIfCancellationRequested();

                var code = await _authService.BeginDeviceAuthAsync(opToken);

                // Recheck token and generation before publishing state and returning code
                opToken.ThrowIfCancellationRequested();
                if (Interlocked.Read(ref _generation) != currentGen)
                {
                    throw new OperationCanceledException("BeginAuth superseded or disconnected before completion.");
                }

                UpdateState(auth: _authService.GetAuthState(), isSyncing: false);
                return code;
            }
            finally
            {
                lock (_ctsLock)
                {
                    if (ReferenceEquals(_activeNetworkCts, linkedCts))
                    {
                        _activeNetworkCts = null;
                    }
                }
                linkedCts.Dispose();
            }
        }
        finally
        {
            _operationGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<TraktAuthState> CompleteAuthAsync(TraktDeviceCode deviceCode, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(deviceCode);
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Invalidate active operations before acquiring gate
        var currentGen = CancelActiveNetwork();
        // Audit 2026-12-31 A-M1: the connect-time auto-sync must start only
        // after _operationGate is released; spawning it while holding the
        // gate makes SyncAsync's try-enter abort as Busy (coin-flip drop).
        var startAutoSyncAfterGateRelease = false;

        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (BeforeCompleteAuthRegistrationAsync != null)
            {
                await BeforeCompleteAuthRegistrationAsync();
            }

            // Register linkedCts ONLY after acquiring operation gate, under _ctsLock with generation recheck
            CancellationTokenSource linkedCts;
            lock (_ctsLock)
            {
                if (_disposed || Interlocked.Read(ref _generation) != currentGen)
                {
                    throw new OperationCanceledException("CompleteAuth superseded or cancelled before registration.");
                }

                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                _activeNetworkCts = linkedCts;
            }

            try
            {
                var opToken = linkedCts.Token;
                opToken.ThrowIfCancellationRequested();

                var authState = await _authService.CompleteDeviceAuthAsync(deviceCode, opToken);

                // Recheck token and generation before writing settings or publishing state
                opToken.ThrowIfCancellationRequested();
                if (Interlocked.Read(ref _generation) != currentGen)
                {
                    throw new OperationCanceledException("CompleteAuth superseded or disconnected before state publication.");
                }

                _currentAccountId = authState.AccountId;
                if (!string.IsNullOrWhiteSpace(_currentAccountId))
                {
                    _lastAccountId = _currentAccountId;
                    _settingsRepository?.Set(LastAccountIdSettingsKey, _currentAccountId, _timeProvider.GetUtcNow());
                }

                UpdateState(auth: authState, isSyncing: false, clearError: true);

                if (authState.IsConnected)
                {
                    StartPeriodicSync();
                    startAutoSyncAfterGateRelease = true;
                }

                return authState;
            }
            finally
            {
                lock (_ctsLock)
                {
                    if (ReferenceEquals(_activeNetworkCts, linkedCts))
                    {
                        _activeNetworkCts = null;
                    }
                }
                linkedCts.Dispose();
            }
        }
        finally
        {
            _operationGate.Release();
            if (startAutoSyncAfterGateRelease)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await SyncAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        AppDiagnosticsLog.Record("TraktSync", $"Auto-sync on connect failed: {ex.Message}");
                    }
                });
            }
        }
    }

    /// <summary>
    /// Clears every offline pending queue (watched/watchlist/rating/custom-list rows,
    /// settings-JSON favorites, limit-blocked favorites). Pending rows carry no account
    /// id, so this is the only barrier against draining one account's queued actions
    /// into another account. Used on Disconnect and when a verified sync finds the
    /// account changed (or the queue owner is unknown) before any drain runs.
    /// </summary>
    private void ClearAllPendingTraktQueues()
    {
        lock (_pendingRegistrationLock)
        {
            _pendingRegistrations.Clear();
            _latestConsumedSequenceByKey.Clear();
        }
        _personalLibraryRepository?.ClearTraktPendingActions();
        // Persisted unprotected members belong to the previous account's
        // lists; never replay their protective ADDs into another account.
        SavePersistedUnprotectedListMembers(
            new HashSet<(long TraktListId, CustomListMediaKind Kind, int TmdbId)>());
        SavePendingFavoriteActions(new List<TraktPendingFavoriteAction>());
        ClearLimitBlockedFavorites();
        Interlocked.Exchange(ref _favoriteSlotFreedSinceSync, 0);
    }

    // ---------------------------------------------------------------------
    // Click-time pending registration (review 2026-12-27 M2)
    //
    // The details/lists pages serialize Trakt pushes in click order, so a push
    // may not start until an earlier push's network call finishes. Pending
    // registration used to happen inside the push, so closing the app (or the
    // push being superseded) before its turn lost the last click entirely:
    // add-to-watchlist (push in flight) -> remove (queued) -> exit left only
    // the ADD pending, and the next sync resurrected the removed item.
    //
    // RegisterPending* writes exactly the pending payload the matching push
    // would write, synchronously at click time, and records it here. The push
    // later consumes its registration: it must not re-enqueue (that would
    // overwrite a newer click's pending row — watchlist/favorite/rating
    // queues replace per key) and its success cleanup deletes only its own
    // row (by id / exact favorite tuple), never a newer registration's row.
    //
    // Latest click wins (review 2026-12-28 R1): registrations carry a
    // sequence, and a push whose registration is no longer the newest for
    // its key is superseded — it skips the network call entirely (the newer
    // click's pending row/push carries the final state; executing the older
    // action after the newer one landed would resurrect it). A single push
    // with NO matching registration (a surface that never registers, e.g.
    // TV details) is treated as the newest intent: it enqueues its own
    // pending row instead of being suppressed by someone else's registration
    // (the old HasOther suppression lost that click entirely), and it
    // supersedes the outstanding registrations so their queued pushes skip.
    // Batch items are the opposite: the batch caller always registers, so a
    // batch item with no matching registration but another outstanding was
    // overtaken by a newer click and must not overwrite it.
    // Disconnect/account-change clearing (ClearAllPendingTraktQueues) also
    // clears this registry, so a queued push cannot resurrect a cleared
    // queue through onError.
    // ---------------------------------------------------------------------

    private sealed class PendingRegistration
    {
        public required string Key { get; init; }
        public required string Fingerprint { get; init; }
        public int? RowId { get; init; }
        public int? WatchlistRowId { get; init; }
        public DateTimeOffset? FavoriteCreatedAt { get; init; }
        // Assigned under _pendingRegistrationLock in AddPendingRegistration.
        public long Sequence { get; set; }
        // Set when an unregistered push arrives as the newest intent.
        public bool Superseded { get; set; }
    }

    private readonly object _pendingRegistrationLock = new();
    private readonly List<PendingRegistration> _pendingRegistrations = new();
    private long _pendingRegistrationSequence;
    // Newest consumed intent per key: consuming a registration removes the
    // evidence that a newer click existed, so an older queued push arriving
    // afterwards compares against this instead of resurrecting its action.
    private readonly Dictionary<string, long> _latestConsumedSequenceByKey = new();

    private static string WatchlistRegistrationKey(string mediaKind, int tmdbId) =>
        $"watchlist:{mediaKind}:{tmdbId}";

    private static string FavoriteRegistrationKey(string mediaKind, int tmdbId) =>
        $"favorite:{mediaKind}:{tmdbId}";

    private static string RatingRegistrationKey(string mediaKind, int tmdbId, int? seasonNumber, int? episodeNumber) =>
        $"rating:{mediaKind}:{tmdbId}:{seasonNumber}:{episodeNumber}";

    private static string WatchedRegistrationKey(string mediaKind, int tmdbId, int? seasonNumber, int? episodeNumber) =>
        $"watched:{mediaKind}:{tmdbId}:{seasonNumber}:{episodeNumber}";

    private static string RatingFingerprint(int? rating, DateTimeOffset ratedAt) =>
        $"{rating?.ToString() ?? "null"}@{ratedAt.UtcTicks}";

    private static string WatchedFingerprint(bool isWatched, DateTimeOffset watchedAt) =>
        $"{isWatched}@{watchedAt.UtcTicks}";

    private void AddPendingRegistration(PendingRegistration registration)
    {
        lock (_pendingRegistrationLock)
        {
            registration.Sequence = ++_pendingRegistrationSequence;
            _pendingRegistrations.Add(registration);
        }
    }

    /// <summary>
    /// Claims the oldest click-time registration matching this push, if any.
    /// <c>HasOther</c> reports another registration still outstanding for the
    /// same key. <c>SupersededByNewer</c> means a newer intent for the key
    /// exists, so this push must not execute (latest click wins, R1):
    /// either its own registration was overtaken by a newer registration or
    /// marked superseded by an unregistered push, or — for batch items,
    /// whose caller always registers (<paramref name="unmatchedIsNewest"/>
    /// false) — no registration matched while another is outstanding.
    /// A single push with no matching registration
    /// (<paramref name="unmatchedIsNewest"/> true) is the newest intent: the
    /// outstanding registrations are marked superseded so their queued
    /// pushes skip instead of landing after this one.
    /// </summary>
    private (PendingRegistration? Registration, bool HasOther, bool SupersededByNewer) ConsumePendingRegistration(
        string key, string fingerprint, bool unmatchedIsNewest = true)
    {
        lock (_pendingRegistrationLock)
        {
            var index = _pendingRegistrations.FindIndex(
                entry => entry.Key == key && entry.Fingerprint == fingerprint);
            if (index < 0)
            {
                var hasOther = _pendingRegistrations.Any(entry => entry.Key == key);
                if (unmatchedIsNewest)
                {
                    foreach (var entry in _pendingRegistrations)
                    {
                        if (entry.Key == key)
                        {
                            entry.Superseded = true;
                        }
                    }

                    // Virtual sequence for this unregistered intent, so any
                    // older registration arriving later is superseded even
                    // if it was not outstanding (hence not marked) above.
                    _latestConsumedSequenceByKey[key] = ++_pendingRegistrationSequence;
                }

                return (null, hasOther, hasOther && !unmatchedIsNewest);
            }

            var registration = _pendingRegistrations[index];
            _pendingRegistrations.RemoveAt(index);
            var superseded = registration.Superseded
                || _pendingRegistrations.Any(entry =>
                    entry.Key == key && entry.Sequence > registration.Sequence)
                || (_latestConsumedSequenceByKey.TryGetValue(key, out var latestConsumed)
                    && latestConsumed > registration.Sequence);
            if (!_latestConsumedSequenceByKey.TryGetValue(key, out var previous)
                || registration.Sequence > previous)
            {
                _latestConsumedSequenceByKey[key] = registration.Sequence;
            }

            return (registration,
                _pendingRegistrations.Any(entry => entry.Key == key),
                superseded);
        }
    }

    /// <summary>
    /// True when a pending watched row belongs to a still-live registration
    /// (its push is queued behind the sync gate and will execute it). The
    /// drain must not replay such a row first or the play lands twice (R1).
    /// </summary>
    private bool HasLiveWatchedRegistration(int rowId, string mediaKind, int tmdbId,
        int? seasonNumber, int? episodeNumber, bool isWatched, DateTimeOffset watchedAt)
    {
        var key = WatchedRegistrationKey(mediaKind, tmdbId, seasonNumber, episodeNumber);
        var fingerprint = WatchedFingerprint(isWatched, watchedAt);
        lock (_pendingRegistrationLock)
        {
            return _pendingRegistrations.Any(entry =>
                entry.RowId == rowId
                || (entry.Key == key && entry.Fingerprint == fingerprint));
        }
    }

    /// <summary>
    /// Retires one pending watched row matching this action when the
    /// registration's row id is unknown (identity lookup failed at register
    /// time). Deleting exactly one identical row prevents a duplicate replay
    /// without touching a newer click's different row.
    /// </summary>
    private void DeleteOneMatchingPendingWatched(string mediaKind, int tmdbId,
        bool isWatched, DateTimeOffset watchedAt)
    {
        var rowId = _personalLibraryRepository?.ListTraktPendingWatched()
            .Where(row => row.MediaKind == mediaKind && row.TmdbId == tmdbId
                && row.SeasonNumber is null && row.EpisodeNumber is null
                && row.IsWatched == isWatched && row.WatchedAt == watchedAt)
            .Select(row => (int?)row.Id)
            .Max();
        if (rowId is int id)
        {
            _personalLibraryRepository?.DeleteTraktPendingWatched(id);
        }
    }

    /// <summary>
    /// A registration that can still claim the pending row for its key.
    /// Registrations marked superseded by an unregistered newer push cannot:
    /// that push already replaced the row with its own action.
    /// </summary>
    private bool HasLiveRegistration(string key)
    {
        lock (_pendingRegistrationLock)
        {
            return _pendingRegistrations.Any(entry => entry.Key == key && !entry.Superseded);
        }
    }

    /// <summary>
    /// Success cleanup for a watchlist push whose own row id is unknown
    /// (unregistered push that enqueued upfront, or identity lookup failed):
    /// delete the pending row only when it still carries this push's action
    /// and no registration is live for the key — otherwise the row belongs
    /// to a newer click and must survive for its push/drain.
    /// </summary>
    private void DeleteOwnPendingWatchlistRow(string mediaKind, int tmdbId, string action)
    {
        if (HasLiveRegistration(WatchlistRegistrationKey(mediaKind, tmdbId)))
        {
            return;
        }

        var rowId = _personalLibraryRepository?.ListTraktPendingWatchlist()
            .Where(row => row.MediaKind == mediaKind && row.TmdbId == tmdbId && row.Action == action)
            .Select(row => (int?)row.Id)
            .FirstOrDefault();
        if (rowId is int id)
        {
            _personalLibraryRepository?.DeleteTraktPendingWatchlist(id);
        }
    }

    /// <summary>
    /// Registration identity lookups run after the pending row is written; a
    /// lookup failure must not lose the registration itself, or the push
    /// would enqueue a second row and the drain would replay it (review
    /// should-fix, LibraryPage RegisterPendingQuietly). A null identity is
    /// handled by the push cleanup fallbacks.
    /// </summary>
    private static T? RegistrationIdentityOrNull<T>(Func<T?> lookup) where T : struct
    {
        try
        {
            return lookup();
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Record("TraktSync",
                $"Pending registration identity lookup failed; registration kept without row identity: {ex.Message}");
            return null;
        }
    }

    private int? FindPendingWatchlistRowId(string mediaKind, int tmdbId, string action) =>
        _personalLibraryRepository?.ListTraktPendingWatchlist()
            .Where(row => row.MediaKind == mediaKind && row.TmdbId == tmdbId && row.Action == action)
            .Select(row => (int?)row.Id)
            .FirstOrDefault();

    /// <summary>
    /// Registers the pending watchlist action for a movie click synchronously,
    /// before the serialized push runs. Returns false when no Trakt account is
    /// linked (the push would be a no-op too).
    /// </summary>
    public bool RegisterPendingMovieWatchlist(long tmdbId, bool inWatchlist) =>
        RegisterPendingWatchlist("MOVIE", tmdbId, inWatchlist);

    /// <summary>Show counterpart of <see cref="RegisterPendingMovieWatchlist"/>.</summary>
    public bool RegisterPendingShowWatchlist(long tmdbId, bool inWatchlist) =>
        RegisterPendingWatchlist("SHOW", tmdbId, inWatchlist);

    private bool RegisterPendingWatchlist(string mediaKind, long tmdbId, bool inWatchlist)
    {
        if (!IsValidTmdbId(tmdbId)) return false;
        var tmdbInt = (int)tmdbId;
        if (!HasLinkedTraktAccount(_authService.GetAuthState())) return false;
        var action = inWatchlist ? "ADD" : "REMOVE";
        _personalLibraryRepository?.EnqueueTraktPendingWatchlist(
            mediaKind, tmdbInt, action, _timeProvider.GetUtcNow());
        AddPendingRegistration(new PendingRegistration
        {
            Key = WatchlistRegistrationKey(mediaKind, tmdbInt),
            Fingerprint = action,
            RowId = RegistrationIdentityOrNull(() => FindPendingWatchlistRowId(mediaKind, tmdbInt, action)),
        });
        return true;
    }

    /// <summary>
    /// Registers the pending favorite action for a movie click synchronously,
    /// before the serialized push runs.
    /// </summary>
    public bool RegisterPendingMovieFavorite(long tmdbId, bool isFavorite) =>
        RegisterPendingFavorite("MOVIE", tmdbId, isFavorite);

    /// <summary>Show counterpart of <see cref="RegisterPendingMovieFavorite"/>.</summary>
    public bool RegisterPendingShowFavorite(long tmdbId, bool isFavorite) =>
        RegisterPendingFavorite("SHOW", tmdbId, isFavorite);

    private bool RegisterPendingFavorite(string mediaKind, long tmdbId, bool isFavorite)
    {
        if (!IsValidTmdbId(tmdbId)) return false;
        var tmdbInt = (int)tmdbId;
        if (!HasLinkedTraktAccount(_authService.GetAuthState())) return false;
        var action = isFavorite ? "ADD" : "REMOVE";
        EnqueuePendingFavoriteAction(mediaKind, tmdbInt, action);
        if (!isFavorite)
        {
            RemoveLimitBlockedFavorites(new[] { (mediaKind, tmdbInt) });
        }
        AddPendingRegistration(new PendingRegistration
        {
            Key = FavoriteRegistrationKey(mediaKind, tmdbInt),
            Fingerprint = action,
            FavoriteCreatedAt = RegistrationIdentityOrNull(() => LoadPendingFavoriteActions()
                .Where(row => row.MediaKind == mediaKind && row.TmdbId == tmdbInt && row.Action == action)
                .Select(row => (DateTimeOffset?)row.CreatedAt)
                .FirstOrDefault()),
        });
        return true;
    }

    /// <summary>
    /// Registers the pending rating action for a movie click synchronously,
    /// before the serialized push runs. The payload (rating + rated-at) is
    /// exactly what the push would queue offline/on error.
    /// </summary>
    public bool RegisterPendingMovieRating(int tmdbId, int? rating, DateTimeOffset ratedAt) =>
        RegisterPendingRating("MOVIE", tmdbId, rating, ratedAt);

    /// <summary>Show counterpart of <see cref="RegisterPendingMovieRating"/>.</summary>
    public bool RegisterPendingShowRating(int tmdbId, int? rating, DateTimeOffset ratedAt) =>
        RegisterPendingRating("SHOW", tmdbId, rating, ratedAt);

    private bool RegisterPendingRating(string mediaKind, int tmdbId, int? rating, DateTimeOffset ratedAt)
    {
        if (tmdbId <= 0) return false;
        if (rating.HasValue && rating.Value is < 1 or > 10) return false;
        if (!HasLinkedTraktAccount(_authService.GetAuthState())) return false;
        _personalLibraryRepository?.EnqueueTraktPendingRating(
            mediaKind, tmdbId, null, null, rating, ratedAt, _timeProvider.GetUtcNow());
        AddPendingRegistration(new PendingRegistration
        {
            Key = RatingRegistrationKey(mediaKind, tmdbId, null, null),
            Fingerprint = RatingFingerprint(rating, ratedAt),
            RowId = RegistrationIdentityOrNull(() => _personalLibraryRepository?.ListTraktPendingRatings()
                .Where(row => row.MediaKind == mediaKind && row.TmdbId == tmdbId
                    && row.SeasonNumber is null && row.EpisodeNumber is null
                    && row.Rating == rating && row.RatedAt == ratedAt)
                .Select(row => (int?)row.Id)
                .FirstOrDefault()),
        });
        return true;
    }

    /// <summary>
    /// Registers the pending watched action for a movie click synchronously,
    /// before the serialized push runs — including the watchlist REMOVE a
    /// watched push queues, so both survive an exit before the push's turn.
    /// </summary>
    public bool RegisterPendingMovieWatched(int tmdbId, DateTimeOffset watchedAt, bool isWatched)
    {
        if (tmdbId <= 0) return false;
        if (!HasLinkedTraktAccount(_authService.GetAuthState())) return false;
        var now = _timeProvider.GetUtcNow();
        _personalLibraryRepository?.EnqueueTraktPendingWatched(
            "MOVIE", tmdbId, null, null, watchedAt, isWatched, now);
        int? watchlistRowId = null;
        if (isWatched)
        {
            _personalLibraryRepository?.EnqueueTraktPendingWatchlist("MOVIE", tmdbId, "REMOVE", now);
            watchlistRowId = RegistrationIdentityOrNull(() => FindPendingWatchlistRowId("MOVIE", tmdbId, "REMOVE"));
        }
        AddPendingRegistration(new PendingRegistration
        {
            Key = WatchedRegistrationKey("MOVIE", tmdbId, null, null),
            Fingerprint = WatchedFingerprint(isWatched, watchedAt),
            // The watched queue appends, so the newest matching row is this click's.
            RowId = RegistrationIdentityOrNull(() => _personalLibraryRepository?.ListTraktPendingWatched()
                .Where(row => row.MediaKind == "MOVIE" && row.TmdbId == tmdbId
                    && row.SeasonNumber is null && row.EpisodeNumber is null
                    && row.IsWatched == isWatched && row.WatchedAt == watchedAt)
                .Select(row => (int?)row.Id)
                .Max()),
            WatchlistRowId = watchlistRowId,
        });
        return true;
    }

    /// <summary>
    /// Registers the pending watched action for a show click synchronously,
    /// before the serialized push runs (audit 2026-12-28 Library H2: batch
    /// show pushes had no click-time registration at all, so exiting before
    /// the push task ran lost the change with no pending row to drain).
    /// Unlike the movie variant there is no watchlist REMOVE to queue —
    /// <see cref="PushShowWatchedAsync"/> never removes from the watchlist.
    /// </summary>
    public bool RegisterPendingShowWatched(int tmdbId, DateTimeOffset watchedAt, bool isWatched)
    {
        if (tmdbId <= 0) return false;
        if (!HasLinkedTraktAccount(_authService.GetAuthState())) return false;
        var now = _timeProvider.GetUtcNow();
        _personalLibraryRepository?.EnqueueTraktPendingWatched(
            "SHOW", tmdbId, null, null, watchedAt, isWatched, now);
        AddPendingRegistration(new PendingRegistration
        {
            Key = WatchedRegistrationKey("SHOW", tmdbId, null, null),
            Fingerprint = WatchedFingerprint(isWatched, watchedAt),
            // The watched queue appends, so the newest matching row is this click's.
            RowId = RegistrationIdentityOrNull(() => _personalLibraryRepository?.ListTraktPendingWatched()
                .Where(row => row.MediaKind == "SHOW" && row.TmdbId == tmdbId
                    && row.SeasonNumber is null && row.EpisodeNumber is null
                    && row.IsWatched == isWatched && row.WatchedAt == watchedAt)
                .Select(row => (int?)row.Id)
                .Max()),
        });
        return true;
    }

    /// <inheritdoc />
    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        StopPeriodicSync();

        // 1. Immediately invalidate generation and capture CTS atomically under _ctsLock, then cancel outside lock
        CancelActiveNetwork();

        // 2. Wait for gate
        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            // 3. Disconnect credentials in auth service
            await _authService.DisconnectAsync(cancellationToken);

            // 4. Update in-memory state:
            // Clear current account connection, but retain explicit last account ID for offline cache browsing.
            var activeId = _currentAccountId ?? _authService.GetAuthState().AccountId;
            _currentAccountId = null;
            UpdateState(auth: _authService.GetAuthState(), isSyncing: false, clearError: true, favoritesLimitReached: false);

            // 5. Clear pending offline actions to prevent cross-account leak
            ClearAllPendingTraktQueues();

            if (!string.IsNullOrWhiteSpace(activeId) && _settingsRepository != null)
            {
                _settingsRepository.Delete($"trakt_initial_sync_v2_{activeId}_favorites");
                _settingsRepository.Delete($"trakt_initial_sync_{activeId}_watchlist");
            }
        }
        finally
        {
            _operationGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<TraktSyncResult> SyncAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var authState = _authService.GetAuthState();
        if (!authState.IsConnected || authState.RequiresReconnect)
        {
            UpdateState(isSyncing: false, error: "Trakt account is not connected or requires reconnection.", failureKind: TraktSyncFailureKind.Unauthorized);
            return TraktSyncResult.Aborted(null, "Trakt account is not connected.", TraktSyncFailureKind.Unauthorized);
        }

        // Blocker 7: Reject busy if already syncing or gate is held; do not queue unlimited duplicates
        if (_syncState.IsSyncing)
        {
            return TraktSyncResult.Aborted(_currentAccountId, "Sync is already in progress.", TraktSyncFailureKind.Busy);
        }

        // Capture generation before waiting for or acquiring operation gate
        var currentGen = Interlocked.Read(ref _generation);

        if (!await _operationGate.WaitAsync(0, cancellationToken))
        {
            return TraktSyncResult.Aborted(_currentAccountId, "Coordinator is busy with another operation.", TraktSyncFailureKind.Busy);
        }

        var fireSyncCompleted = false;
        var enteredSyncing = false;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (BeforeSyncRegistrationAsync != null)
            {
                await BeforeSyncRegistrationAsync();
            }

            // Blocker 3: Active operation owns linkedCts creation, registration, and disposal.
            // Atomic operation-registration/invalidation boundary under _ctsLock:
            // Recheck generation captured before gate to prevent Disconnect race before CTS installation.
            CancellationTokenSource linkedCts;
            lock (_ctsLock)
            {
                if (_disposed || Interlocked.Read(ref _generation) != currentGen)
                {
                    throw new OperationCanceledException("Sync superseded or disconnected before registration.");
                }

                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                _activeNetworkCts = linkedCts;
            }

            try
            {
                var opToken = linkedCts.Token;
                opToken.ThrowIfCancellationRequested();
                if (Interlocked.Read(ref _generation) != currentGen)
                {
                    throw new OperationCanceledException("Sync superseded before execution.");
                }

                var startTime = _timeProvider.GetUtcNow();
                UpdateState(isSyncing: true, lastAttempt: startTime, clearError: true);
                enteredSyncing = true;
                ReportProgress(1, 8, "Checking Trakt authorization...");

                // Step 1: Obtain users/settings UUID first without holding any database lock
                // Blocker 1: FetchWithAuthRetryAsync returns exact token used with account response
                JsonElement accountJson;
                string boundToken;
                try
                {
                    (accountJson, boundToken) = await FetchWithAuthRetryAsync(
                        token => _dataClient.GetAccountAsync(_config.ClientId, token, opToken),
                        opToken,
                        isAccountEndpoint: true);
                }
                catch (Exception ex) when (
                    ex is TraktAuthException ||
                    ex is TraktInvalidGrantException ||
                    (ex is TraktClientException tex && tex.FailureKind == TraktFailureKind.Unauthorized))
                {
                    // Blocker 9: Second 401 or auth failure aborts sync with sanitized error
                    var sanitized = "Trakt authorization expired or rejected. Reconnection required.";
                    UpdateState(isSyncing: false, error: sanitized, failureKind: TraktSyncFailureKind.Unauthorized);
                    return TraktSyncResult.Aborted(_currentAccountId ?? authState.AccountId, sanitized, TraktSyncFailureKind.Unauthorized);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    UpdateState(isSyncing: false, error: "Failed to fetch account profile: " + ex.Message, failureKind: TraktSyncFailureKind.NetworkError);
                    return TraktSyncResult.Aborted(_currentAccountId, "Account profile fetch failed.", TraktSyncFailureKind.NetworkError);
                }

                var profile = TraktDataProjections.ParseAccountProfile(accountJson);
                var uuid = profile.Uuid;
                if (string.IsNullOrWhiteSpace(uuid))
                {
                    UpdateState(isSyncing: false, error: "Invalid account UUID returned from Trakt.", failureKind: TraktSyncFailureKind.InvalidResponse);
                    return TraktSyncResult.Aborted(_currentAccountId, "Invalid account UUID.", TraktSyncFailureKind.InvalidResponse);
                }

                opToken.ThrowIfCancellationRequested();
                if (Interlocked.Read(ref _generation) != currentGen)
                {
                    throw new OperationCanceledException("Sync superseded after account verification.");
                }

                // Step 2: Prevent silent account change (Blocker 11: fail mismatch with typed fail state)
                authState = _authService.GetAuthState();
                var knownAccountId = _currentAccountId ?? authState.AccountId;
                if (knownAccountId != null && !string.Equals(knownAccountId, uuid, StringComparison.Ordinal))
                {
                    UpdateState(
                        isSyncing: false,
                        error: $"Account ID mismatch: expected {knownAccountId}, got {uuid}. Reconnect required.",
                        failureKind: TraktSyncFailureKind.AccountMismatch);
                    return TraktSyncResult.AccountMismatch(knownAccountId, uuid);
                }

                // Step 2b: Cross-account pending-queue guard. Device auth completes with
                // AccountId null, so the mismatch check above cannot see a switch from
                // account A to B when no successful Disconnect cleared A's queues.
                // Pending rows carry no account id; if there is no bound current account
                // and the last known account differs from the verified uuid — or the
                // queue owner is unknown (no last account ever recorded) — the queues
                // cannot be proven to belong to this account, so clear them BEFORE any
                // drain below replays them into the wrong account. Clearing happens
                // before RecordVerifiedAccountAsync/_lastAccountId are updated, so a
                // crash in between re-runs this guard instead of leaking. A bound
                // current account equal to uuid (normal connected sync) never clears,
                // and a same-account reconnect (_lastAccountId == uuid) keeps its queues.
                if (knownAccountId == null &&
                    !string.Equals(_lastAccountId, uuid, StringComparison.Ordinal))
                {
                    AppDiagnosticsLog.Record(
                        "TraktSync",
                        _lastAccountId == null
                            ? "Clearing pending Trakt queues with unknown owner before first verified sync drain."
                            : "Trakt account changed since pending queues were created; clearing them before drain to prevent cross-account leak.");
                    ClearAllPendingTraktQueues();
                }

                // Step 3: RecordVerifiedAccountAsync must succeed using exact boundToken (Blocker 1)
                opToken.ThrowIfCancellationRequested();
                if (Interlocked.Read(ref _generation) != currentGen)
                {
                    throw new OperationCanceledException("Sync superseded before account recording.");
                }

                var recordSuccess = await _authService.RecordVerifiedAccountAsync(uuid, boundToken, opToken);
                if (!recordSuccess)
                {
                    UpdateState(isSyncing: false, error: "Failed to record verified account.", failureKind: TraktSyncFailureKind.RecordAccountFailed);
                    return TraktSyncResult.Aborted(uuid, "RecordVerifiedAccountAsync failed.", TraktSyncFailureKind.RecordAccountFailed);
                }

                // Blocker 8: Recheck cancel and generation before writing last-account settings
                opToken.ThrowIfCancellationRequested();
                if (Interlocked.Read(ref _generation) != currentGen)
                {
                    throw new OperationCanceledException("Sync superseded before writing account settings.");
                }

                _currentAccountId = uuid;
                _lastAccountId = uuid;
                _settingsRepository?.Set(LastAccountIdSettingsKey, uuid, startTime);
                UpdateState(isSyncing: true, auth: _authService.GetAuthState());
                ReportProgress(2, 8, "Fetching remote library data...");

                // Step 4: Fetch and sync all independent resources
                var outcomes = new List<TraktResourceSyncOutcome>();
                int completedCount = 0;
                int failedCount = 0;

                // Resource A: Drain upstream custom-list mutations (create unlinked lists, replay pending ADD/REMOVE, delete PENDING_DELETE lists)
                // BEFORE fetching users/me/lists and list:{id}:items so the fetched cache reflects all local mutations (C1, C2, H2).
                EnsureOperationValid(currentGen, uuid, opToken);
                HashSet<long> newlyCreatedTraktListIds;
                IReadOnlySet<(long TraktListId, CustomListMediaKind Kind, int TmdbId)> unprotectedListMembers;
                try
                {
                    // Audit 2026-12-31 B-H1: drain failures must fail the sync
                    // instead of reporting success with a stalled queue.
                    int customListDrainFailures;
                    (newlyCreatedTraktListIds, customListDrainFailures, unprotectedListMembers) =
                        await DrainUpstreamCustomListMutationsAsync(opToken).ConfigureAwait(false);
                    failedCount += customListDrainFailures;
                }
                catch (Exception ex) when (
                    ex is TraktAuthException ||
                    ex is TraktInvalidGrantException ||
                    (ex is TraktClientException tex && tex.FailureKind == TraktFailureKind.Unauthorized))
                {
                    var sanitized = "Trakt authorization expired or rejected. Reconnection required.";
                    UpdateState(isSyncing: false, error: sanitized, failureKind: TraktSyncFailureKind.Unauthorized);
                    return TraktSyncResult.Aborted(uuid, sanitized, TraktSyncFailureKind.Unauthorized);
                }

                // Resource A: UserLists (Blocker 6: validate required array and list IDs before commit)
                var activeListIds = new HashSet<long>();
                bool userListsSuccess;
                try
                {
                    userListsSuccess = await SyncResourceAsync(
                        uuid,
                        TraktCacheResourceKeys.Lists,
                        TraktResourceSpec.UserLists(),
                        currentGen,
                        opToken,
                        outcomes,
                        validateAndProcess: root =>
                        {
                            foreach (var item in root.EnumerateArray())
                            {
                                if (item.ValueKind != JsonValueKind.Object)
                                {
                                    throw new TraktClientException(
                                        TraktFailureKind.InvalidResponse,
                                        "Malformed list catalog entry: item is not a JSON object.",
                                        "users/me/lists");
                                }

                                if (!item.TryGetProperty("ids", out var idsEl) ||
                                    idsEl.ValueKind != JsonValueKind.Object ||
                                    !idsEl.TryGetProperty("trakt", out var traktProp) ||
                                    traktProp.ValueKind != JsonValueKind.Number ||
                                    !traktProp.TryGetInt64(out var listId) ||
                                    listId <= 0)
                                {
                                    throw new TraktClientException(
                                        TraktFailureKind.InvalidResponse,
                                        "Malformed list catalog entry: missing or non-positive trakt list ID.",
                                        "users/me/lists");
                                }

                                activeListIds.Add(listId);
                            }
                        });
                }
                catch (Exception ex) when (
                    ex is TraktAuthException ||
                    ex is TraktInvalidGrantException ||
                    (ex is TraktClientException tex && tex.FailureKind == TraktFailureKind.Unauthorized))
                {
                    // Blocker 9: Second 401 aborts sync immediately, does not continue
                    var sanitized = "Trakt authorization expired or rejected. Reconnection required.";
                    UpdateState(isSyncing: false, error: sanitized, failureKind: TraktSyncFailureKind.Unauthorized);
                    return TraktSyncResult.Aborted(uuid, sanitized, TraktSyncFailureKind.Unauthorized);
                }

                if (userListsSuccess) completedCount++; else failedCount++;

                // If lists succeeded, fetch each positive numeric list items resource
                var listItemsFetchSuccess = new Dictionary<long, bool>();
                if (userListsSuccess)
                {
                    foreach (var listId in activeListIds)
                    {
                        var listKey = TraktCacheResourceKeys.ListItems(listId.ToString());
                        bool itemSuccess;
                        try
                        {
                            itemSuccess = await SyncResourceAsync(
                                uuid,
                                listKey,
                                TraktResourceSpec.ListItems(listId),
                                currentGen,
                                opToken,
                                outcomes);
                        }
                        catch (Exception ex) when (
                            ex is TraktAuthException ||
                            ex is TraktInvalidGrantException ||
                            (ex is TraktClientException tex && tex.FailureKind == TraktFailureKind.Unauthorized))
                        {
                            var sanitized = "Trakt authorization expired or rejected. Reconnection required.";
                            UpdateState(isSyncing: false, error: sanitized, failureKind: TraktSyncFailureKind.Unauthorized);
                            return TraktSyncResult.Aborted(uuid, sanitized, TraktSyncFailureKind.Unauthorized);
                        }

                        listItemsFetchSuccess[listId] = itemSuccess;
                        if (itemSuccess) completedCount++; else failedCount++;
                    }
                }

                // Resource B: Drain pending watchlist actions BEFORE a single Watchlist fetch so cache is fresh (H5)
                EnsureOperationValid(currentGen, uuid, opToken);
                bool watchlistSuccess;
                try
                {
                    failedCount += await DrainPendingWatchlistActionsAsync(opToken).ConfigureAwait(false);
                    watchlistSuccess = await SyncResourceAsync(
                        uuid,
                        TraktResourceSpec.Watchlist().ToCacheResourceKey(),
                        TraktResourceSpec.Watchlist(),
                        currentGen,
                        opToken,
                        outcomes);
                    if (watchlistSuccess) completedCount++; else failedCount++;
                }
                catch (Exception ex) when (
                    ex is TraktAuthException ||
                    ex is TraktInvalidGrantException ||
                    (ex is TraktClientException tex && tex.FailureKind == TraktFailureKind.Unauthorized))
                {
                    var sanitized = "Trakt authorization expired or rejected. Reconnection required.";
                    UpdateState(isSyncing: false, error: sanitized, failureKind: TraktSyncFailureKind.Unauthorized);
                    return TraktSyncResult.Aborted(uuid, sanitized, TraktSyncFailureKind.Unauthorized);
                }

                // Resource C/D/E: Drain pending watched/unwatched actions BEFORE fetching WatchedMovies/WatchedShows/History (H1)
                EnsureOperationValid(currentGen, uuid, opToken);
                try
                {
                    failedCount += await DrainPendingWatchedActionsAsync(opToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (
                    ex is TraktAuthException ||
                    ex is TraktInvalidGrantException ||
                    (ex is TraktClientException tex && tex.FailureKind == TraktFailureKind.Unauthorized))
                {
                    var sanitized = "Trakt authorization expired or rejected. Reconnection required.";
                    UpdateState(isSyncing: false, error: sanitized, failureKind: TraktSyncFailureKind.Unauthorized);
                    return TraktSyncResult.Aborted(uuid, sanitized, TraktSyncFailureKind.Unauthorized);
                }

                // Resource C: WatchedMovies
                var watchedMoviesSuccess = false;
                try
                {
                    var moviesSuccess = await SyncResourceAsync(
                        uuid,
                        TraktResourceSpec.WatchedMovies().ToCacheResourceKey(),
                        TraktResourceSpec.WatchedMovies(),
                        currentGen,
                        opToken,
                        outcomes);
                    watchedMoviesSuccess = moviesSuccess;
                    if (moviesSuccess) completedCount++; else failedCount++;
                }
                catch (Exception ex) when (
                    ex is TraktAuthException ||
                    ex is TraktInvalidGrantException ||
                    (ex is TraktClientException tex && tex.FailureKind == TraktFailureKind.Unauthorized))
                {
                    var sanitized = "Trakt authorization expired or rejected. Reconnection required.";
                    UpdateState(isSyncing: false, error: sanitized, failureKind: TraktSyncFailureKind.Unauthorized);
                    return TraktSyncResult.Aborted(uuid, sanitized, TraktSyncFailureKind.Unauthorized);
                }

                // Resource D: WatchedShows
                var watchedShowsSuccess = false;
                try
                {
                    var showsSuccess = await SyncResourceAsync(
                        uuid,
                        TraktResourceSpec.WatchedShows().ToCacheResourceKey(),
                        TraktResourceSpec.WatchedShows(),
                        currentGen,
                        opToken,
                        outcomes);
                    watchedShowsSuccess = showsSuccess;
                    if (showsSuccess) completedCount++; else failedCount++;
                }
                catch (Exception ex) when (
                    ex is TraktAuthException ||
                    ex is TraktInvalidGrantException ||
                    (ex is TraktClientException tex && tex.FailureKind == TraktFailureKind.Unauthorized))
                {
                    var sanitized = "Trakt authorization expired or rejected. Reconnection required.";
                    UpdateState(isSyncing: false, error: sanitized, failureKind: TraktSyncFailureKind.Unauthorized);
                    return TraktSyncResult.Aborted(uuid, sanitized, TraktSyncFailureKind.Unauthorized);
                }

                // Resource E: History
                try
                {
                    var historySuccess = await SyncResourceAsync(
                        uuid,
                        TraktResourceSpec.History().ToCacheResourceKey(),
                        TraktResourceSpec.History(),
                        currentGen,
                        opToken,
                        outcomes);
                    if (historySuccess) completedCount++; else failedCount++;
                }
                catch (Exception ex) when (
                    ex is TraktAuthException ||
                    ex is TraktInvalidGrantException ||
                    (ex is TraktClientException tex && tex.FailureKind == TraktFailureKind.Unauthorized))
                {
                    var sanitized = "Trakt authorization expired or rejected. Reconnection required.";
                    UpdateState(isSyncing: false, error: sanitized, failureKind: TraktSyncFailureKind.Unauthorized);
                    return TraktSyncResult.Aborted(uuid, sanitized, TraktSyncFailureKind.Unauthorized);
                }

                // Build the local catalog snapshot once for the entire sync cycle instead of rebuilding 5 times.
                var syncSnapshot = _snapshotBuilder is not null
                    ? await _snapshotBuilder.BuildSnapshotAsync(opToken).ConfigureAwait(false)
                    : null;

                // Steps 5-12: Uniform Unauthorized handling across all reconciliation and best-effort steps (H4)
                try
                {
                    // Step 5: Downstream Watched Reconciliation (Trakt -> Local) strictly for available local media
                    EnsureOperationValid(currentGen, uuid, opToken);
                    ReportProgress(3, 8, "Reconciling watch history...");
                    if (!await ReconcileDownstreamWatchedAsync(uuid, watchedMoviesSuccess, watchedShowsSuccess, opToken, syncSnapshot).ConfigureAwait(false)) failedCount++;

                    // Step 6: Downstream Custom Lists Reconciliation (Trakt -> Local; upstream mutations already drained before Resource A)
                    EnsureOperationValid(currentGen, uuid, opToken);
                    ReportProgress(4, 8, "Synchronizing custom lists...");
                    var step6Success = await ReconcileCustomListsAsync(uuid, userListsSuccess, listItemsFetchSuccess, newlyCreatedTraktListIds, opToken, syncSnapshot, unprotectedListMembers).ConfigureAwait(false);
                    if (!step6Success) failedCount++;

                    // Step 7: Favorites Reconciliation (Trakt <-> Local)
                    EnsureOperationValid(currentGen, uuid, opToken);
                    ReportProgress(5, 8, "Reconciling favorites...");
                    var step7Success = await ReconcileFavoritesAsync(uuid, opToken, syncSnapshot).ConfigureAwait(false);
                    if (!step7Success) failedCount++;

                    // Step 8: Watchlist Reconciliation (Trakt <-> Local; pending drained and Watchlist cached in Resource B)
                    EnsureOperationValid(currentGen, uuid, opToken);
                    ReportProgress(6, 8, "Reconciling watchlist...");
                    var step8Success = await ReconcileWatchlistAsync(uuid, watchlistSuccess, opToken, syncSnapshot).ConfigureAwait(false);
                    if (!step8Success) failedCount++;

                    // Step 9: Local Library Collection Upstream Reconciliation (Local -> Trakt Collection)
                    EnsureOperationValid(currentGen, uuid, opToken);
                    ReportProgress(7, 8, "Reconciling collection...");
                    var step9Success = await ReconcileCollectionAsync(uuid, opToken, syncSnapshot).ConfigureAwait(false);
                    if (!step9Success) failedCount++;

                    // Step 10: Personal Ratings Reconciliation (Trakt <-> Local)
                    EnsureOperationValid(currentGen, uuid, opToken);
                    var step10Success = await ReconcileRatingsAsync(uuid, opToken, syncSnapshot).ConfigureAwait(false);
                    if (!step10Success) failedCount++;

                    // Step 11: Upcoming Shows Calendar (best-effort cache refresh)
                    EnsureOperationValid(currentGen, uuid, opToken);
                    var calendarDate = _timeProvider.GetUtcNow().UtcDateTime.Date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                    var calendarSpec = TraktResourceSpec.CalendarMyShows(calendarDate, 30);
                    await SyncResourceAsync(uuid, calendarSpec.ToCacheResourceKey(), calendarSpec, currentGen, opToken, new List<TraktResourceSyncOutcome>()).ConfigureAwait(false);

                    // Step 12: Cross-Device Playback Resume Progress (best-effort downstream sync)
                    EnsureOperationValid(currentGen, uuid, opToken);
                    if (!await ReconcilePlaybackProgressAsync(opToken, syncSnapshot).ConfigureAwait(false)) failedCount++;
                }
                catch (Exception ex) when (IsUnauthorizedException(ex))
                {
                    var sanitized = "Trakt authorization expired or rejected. Reconnection required.";
                    UpdateState(isSyncing: false, error: sanitized, failureKind: TraktSyncFailureKind.Unauthorized);
                    return TraktSyncResult.Aborted(uuid, sanitized, TraktSyncFailureKind.Unauthorized);
                }

                // Blocker 8: Recheck cancel and generation before publishing success state
                EnsureOperationValid(currentGen, uuid, opToken);
                ReportProgress(8, 8, "Finalizing sync...");

                var overallSuccess = failedCount == 0;
                var finishTime = _timeProvider.GetUtcNow();
                UpdateState(
                    isSyncing: false,
                    lastSuccess: overallSuccess ? finishTime : _syncState.LastSyncSuccessAt,
                    error: overallSuccess ? null : $"Sync completed with {failedCount} failed item(s)/resource(s).",
                    clearError: overallSuccess,
                    failureKind: overallSuccess ? TraktSyncFailureKind.None : TraktSyncFailureKind.NetworkError);

                fireSyncCompleted = overallSuccess || completedCount > 0;

                return new TraktSyncResult(overallSuccess, uuid, completedCount, failedCount, outcomes);
            }
            finally
            {
                // Blocker 4: finally must reset IsSyncing after cancellation or unhandled errors
                if (_syncState.IsSyncing)
                {
                    UpdateState(isSyncing: false);
                }

                // Blocker 3: clear pointer iff reference same, active op disposes linkedCts
                lock (_ctsLock)
                {
                    if (ReferenceEquals(_activeNetworkCts, linkedCts))
                    {
                        _activeNetworkCts = null;
                    }
                }
                linkedCts.Dispose();
            }
        }
        finally
        {
            _operationGate.Release();
            if (fireSyncCompleted)
            {
                try { SyncCompleted?.Invoke(this, EventArgs.Empty); } catch { }
            }
            if (enteredSyncing)
            {
                try { SyncStateChanged?.Invoke(this, EventArgs.Empty); } catch { }
            }
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<TraktCacheSummary> GetCacheSummaries(string? accountId = null)
    {
        var targetAccount = ResolveTargetAccount(accountId);
        if (string.IsNullOrWhiteSpace(targetAccount)) return Array.Empty<TraktCacheSummary>();

        // Blocker 10: repository calls are outside try-catch to propagate DB/programmer errors
        var allSummaries = _cacheRepository.List(targetAccount);
        var activeListIds = GetActiveListIds(targetAccount);

        if (activeListIds is null)
        {
            return allSummaries;
        }

        var filtered = new List<TraktCacheSummary>(allSummaries.Count);
        foreach (var summary in allSummaries)
        {
            if (TryParseListIdFromKey(summary.ResourceKey, out var listId))
            {
                // Hide orphan deleted-list rows
                if (activeListIds.Contains(listId))
                {
                    filtered.Add(summary);
                }
            }
            else
            {
                filtered.Add(summary);
            }
        }

        return filtered;
    }

    /// <inheritdoc />
    public IReadOnlyList<TraktCustomList> GetLists(string? accountId = null)
    {
        var targetAccount = ResolveTargetAccount(accountId);
        if (string.IsNullOrWhiteSpace(targetAccount)) return Array.Empty<TraktCustomList>();

        var entry = _cacheRepository.Get(targetAccount, TraktCacheResourceKeys.Lists);
        if (entry?.PayloadJson is null) return Array.Empty<TraktCustomList>();

        // Blocker 10: catch only JsonException on corrupted payload, not DB/programmer errors
        try
        {
            using var doc = JsonDocument.Parse(entry.PayloadJson);
            return TraktDataProjections.ParseLists(doc.RootElement.Clone());
        }
        catch (JsonException)
        {
            return Array.Empty<TraktCustomList>();
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<TraktListItem> GetListItems(long listId, string? accountId = null)
    {
        if (listId <= 0) return Array.Empty<TraktListItem>();
        var targetAccount = ResolveTargetAccount(accountId);
        if (string.IsNullOrWhiteSpace(targetAccount)) return Array.Empty<TraktListItem>();

        var activeListIds = GetActiveListIds(targetAccount);
        if (activeListIds != null && !activeListIds.Contains(listId))
        {
            // Orphan or deleted list: do not display
            return Array.Empty<TraktListItem>();
        }

        var entry = _cacheRepository.Get(targetAccount, TraktCacheResourceKeys.ListItems(listId.ToString()));
        if (entry?.PayloadJson is null) return Array.Empty<TraktListItem>();

        // Blocker 10: catch only JsonException on corrupted payload
        try
        {
            using var doc = JsonDocument.Parse(entry.PayloadJson);
            return TraktDataProjections.ParseListItems(doc.RootElement.Clone());
        }
        catch (JsonException)
        {
            return Array.Empty<TraktListItem>();
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<TraktWatchlistItem> GetWatchlist(string? accountId = null)
    {
        var targetAccount = ResolveTargetAccount(accountId);
        if (string.IsNullOrWhiteSpace(targetAccount)) return Array.Empty<TraktWatchlistItem>();

        var entry = _cacheRepository.Get(targetAccount, TraktResourceSpec.Watchlist().ToCacheResourceKey());
        if (entry?.PayloadJson is null) return Array.Empty<TraktWatchlistItem>();

        try
        {
            using var doc = JsonDocument.Parse(entry.PayloadJson);
            return TraktDataProjections.ParseWatchlist(doc.RootElement.Clone());
        }
        catch (JsonException)
        {
            return Array.Empty<TraktWatchlistItem>();
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<TraktWatchedMovie> GetWatchedMovies(string? accountId = null)
    {
        var targetAccount = ResolveTargetAccount(accountId);
        if (string.IsNullOrWhiteSpace(targetAccount)) return Array.Empty<TraktWatchedMovie>();

        var entry = _cacheRepository.Get(targetAccount, TraktResourceSpec.WatchedMovies().ToCacheResourceKey());
        if (entry?.PayloadJson is null) return Array.Empty<TraktWatchedMovie>();

        try
        {
            using var doc = JsonDocument.Parse(entry.PayloadJson);
            return TraktDataProjections.ParseWatchedMovies(doc.RootElement.Clone());
        }
        catch (JsonException)
        {
            return Array.Empty<TraktWatchedMovie>();
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<TraktWatchedShow> GetWatchedShows(string? accountId = null)
    {
        var targetAccount = ResolveTargetAccount(accountId);
        if (string.IsNullOrWhiteSpace(targetAccount)) return Array.Empty<TraktWatchedShow>();

        var entry = _cacheRepository.Get(targetAccount, TraktResourceSpec.WatchedShows().ToCacheResourceKey());
        if (entry?.PayloadJson is null) return Array.Empty<TraktWatchedShow>();

        try
        {
            using var doc = JsonDocument.Parse(entry.PayloadJson);
            return TraktDataProjections.ParseWatchedShows(doc.RootElement.Clone());
        }
        catch (JsonException)
        {
            return Array.Empty<TraktWatchedShow>();
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<TraktHistoryItem> GetHistory(string? accountId = null)
    {
        var targetAccount = ResolveTargetAccount(accountId);
        if (string.IsNullOrWhiteSpace(targetAccount)) return Array.Empty<TraktHistoryItem>();

        var entry = _cacheRepository.Get(targetAccount, TraktResourceSpec.History().ToCacheResourceKey());
        if (entry?.PayloadJson is null) return Array.Empty<TraktHistoryItem>();

        try
        {
            using var doc = JsonDocument.Parse(entry.PayloadJson);
            return TraktDataProjections.ParseHistory(doc.RootElement.Clone());
        }
        catch (JsonException)
        {
            return Array.Empty<TraktHistoryItem>();
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<TraktCalendarEpisodeItem> GetCalendarEpisodes(string? accountId = null)
    {
        var targetAccount = ResolveTargetAccount(accountId);
        if (string.IsNullOrWhiteSpace(targetAccount)) return Array.Empty<TraktCalendarEpisodeItem>();

        var entry = _cacheRepository.Get(targetAccount, TraktResourceSpec.CalendarMyShows().ToCacheResourceKey());
        if (entry?.PayloadJson is null) return Array.Empty<TraktCalendarEpisodeItem>();

        try
        {
            using var doc = JsonDocument.Parse(entry.PayloadJson);
            return TraktDataProjections.ParseCalendarShows(doc.RootElement.Clone());
        }
        catch (JsonException)
        {
            return Array.Empty<TraktCalendarEpisodeItem>();
        }
    }

    /// <inheritdoc />
    public TraktCacheEntry? GetRawResource(string resourceKey, string? accountId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceKey);
        var targetAccount = ResolveTargetAccount(accountId);
        if (string.IsNullOrWhiteSpace(targetAccount)) return null;

        return _cacheRepository.Get(targetAccount, resourceKey);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _disposed = true;
        StopPeriodicSync();
        // Blocker 5: cancel network operations and avoid disposing _operationGate
        // while active operations unwind to prevent ObjectDisposedException on Release().
        CancelActiveNetwork();
    }

    private async Task<bool> SyncResourceAsync(
        string accountId,
        string resourceKey,
        TraktResourceSpec spec,
        long boundGen,
        CancellationToken opToken,
        List<TraktResourceSyncOutcome> outcomes,
        Action<JsonElement>? validateAndProcess = null)
    {
        EnsureOperationValid(boundGen, accountId, opToken);

        try
        {
            // Execute HTTP fetch outside of any database transaction or write gate
            var (element, _) = await FetchWithAuthRetryAsync(
                token => _dataClient.GetResourceAsync(spec, _config.ClientId, token, opToken),
                opToken);

            // Blocker 6: Validate array format before commit
            if (element.ValueKind != JsonValueKind.Array)
            {
                throw new TraktClientException(
                    TraktFailureKind.InvalidResponse,
                    $"Expected JSON array for resource '{resourceKey}', but got {element.ValueKind}.",
                    spec.GetRelativePath());
            }

            // Blocker 6: Validate required IDs and parsed structure before writing payload to cache
            validateAndProcess?.Invoke(element);

            var payloadJson = element.GetRawText();

            // Recheck cancel, generation, and account before writing
            EnsureOperationValid(boundGen, accountId, opToken);

            // SaveComplete only after whole resource complete and validated
            _cacheRepository.SaveComplete(accountId, resourceKey, payloadJson, _timeProvider.GetUtcNow(), opToken);
            outcomes.Add(new TraktResourceSyncOutcome(resourceKey, true));
            return true;
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
            {
                throw;
            }

            // Blocker 9: Second 401 or auth failure must abort sync, not continue other resources
            if (ex is TraktInvalidGrantException ||
                ex is TraktAuthException ||
                (ex is TraktClientException tex && tex.FailureKind == TraktFailureKind.Unauthorized))
            {
                throw;
            }

            var errorCode = MapToErrorCode(ex);

            // Recheck cancel, generation, and account before failure recording
            if (Interlocked.Read(ref _generation) == boundGen &&
                string.Equals(_currentAccountId, accountId, StringComparison.Ordinal) &&
                !opToken.IsCancellationRequested)
            {
                _cacheRepository.RecordFailure(accountId, resourceKey, errorCode, _timeProvider.GetUtcNow(), opToken);
            }

            outcomes.Add(new TraktResourceSyncOutcome(resourceKey, false, errorCode));
            return false;
        }
    }

    private async Task<T> MutateWithAuthRetryAsync<T>(
        Func<string, Task<T>> mutateFunc,
        CancellationToken cancellationToken,
        bool retryAfterRefresh = true)
    {
        var (result, _) = await FetchWithAuthRetryAsync(
            mutateFunc, cancellationToken, retryAfterRefresh: retryAfterRefresh).ConfigureAwait(false);
        return result;
    }

    private async Task MutateWithAuthRetryAsync(
        Func<string, Task> mutateFunc,
        CancellationToken cancellationToken)
    {
        await FetchWithAuthRetryAsync(
            async token =>
            {
                await mutateFunc(token).ConfigureAwait(false);
                return true;
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs <paramref name="fetchFunc" /> with the current token; on HTTP 401 it force-refreshes
    /// once and retries. Two guards keep a 401 from doing more damage than the failed call:
    /// <list type="bullet">
    /// <item>The session is destroyed (credentials wiped, reconnect forced) only when
    /// <paramref name="isAccountEndpoint" /> is set - i.e. the account endpoint itself rejects
    /// the refreshed token. An endpoint-specific 401 (per-endpoint or app-approval rejection)
    /// on any other call surfaces as Unauthorized for that operation and leaves the session
    /// intact. A refresh that fails with invalid_grant still destroys the session inside the
    /// auth service, which is auth-endpoint evidence.</item>
    /// <item>With <paramref name="retryAfterRefresh" /> false the call is never re-issued: for
    /// non-idempotent POSTs (history add) whose first attempt may have landed before the 401
    /// surfaced, re-POSTing would duplicate the play. The token is still refreshed so the
    /// queued retry runs with fresh credentials, then the original 401 is rethrown and the
    /// caller queues the action offline.</item>
    /// </list>
    /// </summary>
    private async Task<(T Result, string AccessToken)> FetchWithAuthRetryAsync<T>(
        Func<string, Task<T>> fetchFunc,
        CancellationToken cancellationToken,
        bool isAccountEndpoint = false,
        bool retryAfterRefresh = true)
    {
        var token = await _authService.GetAccessTokenAsync(forceRefresh: false, cancellationToken: cancellationToken);
        try
        {
            var result = await fetchFunc(token);
            return (result, token);
        }
        catch (Exception ex) when (
            (ex is TraktClientException tex && tex.FailureKind == TraktFailureKind.Unauthorized) ||
            (ex is HttpRequestException hex && hex.StatusCode == System.Net.HttpStatusCode.Unauthorized))
        {
            // HTTP 401: refresh once using GetAccessTokenAsync(forceRefresh: true, rejectedAccessToken: token)
            var refreshedToken = await _authService.GetAccessTokenAsync(
                forceRefresh: true,
                rejectedAccessToken: token,
                cancellationToken: cancellationToken);

            if (!retryAfterRefresh)
            {
                throw;
            }

            try
            {
                var result = await fetchFunc(refreshedToken);
                return (result, refreshedToken);
            }
            catch (Exception secondEx) when (
                (secondEx is TraktClientException tex2 && tex2.FailureKind == TraktFailureKind.Unauthorized) ||
                (secondEx is HttpRequestException hex2 && hex2.StatusCode == System.Net.HttpStatusCode.Unauthorized))
            {
                if (!isAccountEndpoint)
                {
                    // Endpoint-specific 401 after a successful refresh is not evidence the
                    // session is dead; fail this operation only, keep the credentials.
                    throw;
                }

                await _authService.RejectAccessTokenAsync(refreshedToken, cancellationToken);
                // Blocker 9: Second 401 after refresh must abort sync as Unauthorized/reconnect
                throw new TraktAuthException("Trakt authorization rejected refreshed token. Reconnection required.", secondEx);
            }
        }
    }

    private void EnsureOperationValid(long boundGen, string expectedAccountId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.Read(ref _generation) != boundGen)
        {
            throw new OperationCanceledException("Trakt sync generation changed or superseded.");
        }
        if (_currentAccountId == null || !string.Equals(_currentAccountId, expectedAccountId, StringComparison.Ordinal))
        {
            throw new OperationCanceledException("Trakt account changed or disconnected during sync operation.");
        }
    }

    private string? ResolveTargetAccount(string? explicitAccountId)
    {
        var authState = _authService.GetAuthState();
        if (authState.IsConnected)
        {
            // Blocker 2: When connected with unknown UUID, return no cache (never leak old account)
            if (string.IsNullOrWhiteSpace(_currentAccountId))
            {
                return null;
            }

            // Blocker 2: Explicit accountId cannot bypass active-session isolation: must match current UUID
            if (!string.IsNullOrWhiteSpace(explicitAccountId) &&
                !string.Equals(explicitAccountId.Trim(), _currentAccountId, StringComparison.Ordinal))
            {
                return null;
            }

            return _currentAccountId;
        }

        // Blocker 2: Permit last account ONLY while disconnected.
        // Explicit arbitrary accountId must only permit lastAccount while disconnected.
        if (string.IsNullOrWhiteSpace(_lastAccountId))
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(explicitAccountId) &&
            !string.Equals(explicitAccountId.Trim(), _lastAccountId, StringComparison.Ordinal))
        {
            return null;
        }

        return _lastAccountId;
    }

    private HashSet<long>? GetActiveListIds(string accountId)
    {
        var entry = _cacheRepository.Get(accountId, TraktCacheResourceKeys.Lists);
        if (entry?.PayloadJson is null) return null;

        try
        {
            using var doc = JsonDocument.Parse(entry.PayloadJson);
            // MF1: a skipped-but-present entry (blank name) is still an
            // active remote list; hiding its items as "orphan" is wrong.
            var (_, rawTraktIds, _, isArray) =
                TraktDataProjections.ParseListsWithRawIds(doc.RootElement);
            return isArray ? new HashSet<long>(rawTraktIds) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool TryParseListIdFromKey(string resourceKey, out long listId)
    {
        listId = 0;
        if (resourceKey.StartsWith("list:", StringComparison.Ordinal) &&
            resourceKey.EndsWith(":items", StringComparison.Ordinal))
        {
            var middle = resourceKey.Substring(5, resourceKey.Length - 11);
            return long.TryParse(middle, out listId);
        }
        return false;
    }

    private static TraktCacheErrorCode MapToErrorCode(Exception ex) => ex switch
    {
        TraktClientException tex => tex.FailureKind switch
        {
            TraktFailureKind.Unauthorized => TraktCacheErrorCode.Unauthorized,
            TraktFailureKind.RateLimited => TraktCacheErrorCode.RateLimited,
            TraktFailureKind.Network => TraktCacheErrorCode.NetworkError,
            TraktFailureKind.InvalidResponse => TraktCacheErrorCode.InvalidResponse,
            TraktFailureKind.HttpError => TraktCacheErrorCode.HttpError,
            _ => TraktCacheErrorCode.Unknown
        },
        TimeoutException => TraktCacheErrorCode.Timeout,
        OperationCanceledException => TraktCacheErrorCode.Cancelled,
        _ => TraktCacheErrorCode.Unknown
    };

    private long CancelActiveNetwork()
    {
        CancellationTokenSource? cts;
        long invalidationGeneration;
        lock (_ctsLock)
        {
            invalidationGeneration = Interlocked.Increment(ref _generation);
            cts = _activeNetworkCts;
        }

        if (cts != null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        OnCancelActiveNetworkFinished?.Invoke();
        return invalidationGeneration;
    }

    private void UpdateState(
        TraktAuthState? auth = null,
        bool? isSyncing = null,
        DateTimeOffset? lastAttempt = null,
        DateTimeOffset? lastSuccess = null,
        string? error = null,
        bool clearError = false,
        TraktSyncFailureKind failureKind = TraktSyncFailureKind.None,
        bool? favoritesLimitReached = null)
    {
        var prev = _syncState;

        // Blocker 4: Successful error=null or clearError must clear old errors rather than ?? preserving previous
        string? nextError;
        TraktSyncFailureKind nextFailureKind;

        if (clearError || (lastSuccess.HasValue && error == null))
        {
            nextError = null;
            nextFailureKind = TraktSyncFailureKind.None;
        }
        else if (error != null)
        {
            nextError = error;
            nextFailureKind = failureKind;
        }
        else if (isSyncing == true)
        {
            nextError = null;
            nextFailureKind = TraktSyncFailureKind.None;
        }
        else
        {
            nextError = prev.LastSyncError;
            nextFailureKind = prev.LastFailureKind;
        }

        _syncState = new TraktSyncState(
            auth ?? prev.AuthState,
            isSyncing ?? prev.IsSyncing,
            _currentAccountId,
            _lastAccountId,
            lastAttempt ?? prev.LastSyncAttemptAt,
            lastSuccess ?? prev.LastSyncSuccessAt,
            nextError,
            nextFailureKind,
            favoritesLimitReached ?? prev.FavoritesLimitReached);
    }

    private bool HasLinkedTraktAccount(TraktAuthState auth) =>
        auth.IsConnected || auth.RequiresReconnect || !string.IsNullOrWhiteSpace(_currentAccountId) || !string.IsNullOrWhiteSpace(auth.AccountId);

    private static bool IsValidTmdbId(long tmdbId) => tmdbId > 0 && tmdbId <= int.MaxValue;

    private static bool IsUnauthorizedException(Exception ex) =>
        ex is TraktAuthException ||
        ex is TraktInvalidGrantException ||
        (ex is TraktClientException tex && tex.FailureKind == TraktFailureKind.Unauthorized) ||
        (ex is HttpRequestException hex && hex.StatusCode == System.Net.HttpStatusCode.Unauthorized);

    /// <summary>
    /// True when an offline-queued retry of a push bound to <paramref name="boundAccountId"/>
    /// cannot leak into a different account: an account is still linked (Disconnect
    /// unlinks and intentionally clears queues, so nothing may be re-queued after it)
    /// and the currently known account is either unknown yet (fresh device-auth
    /// reconnect; the sync-time account-change guard clears foreign queues before
    /// draining) or still the bound account. A known different account means the
    /// push belongs to the previous account and must be dropped, not queued.
    /// </summary>
    private bool ShouldQueueOfflineRetry(string? boundAccountId)
    {
        var auth = _authService.GetAuthState();
        if (!HasLinkedTraktAccount(auth)) return false;
        var currentAccount = _currentAccountId ?? auth.AccountId;
        return string.IsNullOrWhiteSpace(boundAccountId) ||
               string.IsNullOrWhiteSpace(currentAccount) ||
               string.Equals(boundAccountId, currentAccount, StringComparison.Ordinal);
    }

    private async Task<bool> ExecuteGatedPushAsync(
        long boundGen,
        string? boundAccountId,
        Func<CancellationToken, Task<bool>> pushAction,
        Action? onSuccess,
        Action<Exception>? onError,
        CancellationToken ct)
    {
        if (_disposed) return false;

        await _operationGate.WaitAsync(ct).ConfigureAwait(false);
        var succeeded = false;
        try
        {
            if (_disposed) return false;

            // Superseded before execution (generation bumped by Begin/Complete/
            // Disconnect, connection lost, or account switched while waiting on the
            // gate): never execute against the new session, but do not silently drop
            // the push either. Route it through onError — the same offline-enqueue
            // path as a network failure — unless queueing could leak it into a
            // different account or resurrect it after Disconnect
            // (ShouldQueueOfflineRetry). Upfront-queued pushes (favorites/watchlist/
            // custom-list) only log in onError; their pending row already exists and
            // drains on the next sync.
            string? supersededReason = null;
            CancellationTokenSource? linkedCts = null;
            lock (_ctsLock)
            {
                if (_disposed)
                {
                    return false;
                }

                if (Interlocked.Read(ref _generation) != boundGen)
                {
                    supersededReason = "Push superseded before execution.";
                }
                else
                {
                    var currentAuth = _authService.GetAuthState();
                    if (!currentAuth.IsConnected || currentAuth.RequiresReconnect)
                    {
                        supersededReason = "Trakt connection lost before push execution.";
                    }
                    else
                    {
                        var currentAccount = _currentAccountId ?? currentAuth.AccountId;
                        if (!string.IsNullOrWhiteSpace(boundAccountId) &&
                            !string.IsNullOrWhiteSpace(currentAccount) &&
                            !string.Equals(boundAccountId, currentAccount, StringComparison.Ordinal))
                        {
                            supersededReason = "Trakt account changed before push execution.";
                        }
                        else
                        {
                            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            _activeNetworkCts = linkedCts;
                        }
                    }
                }
            }

            if (supersededReason != null)
            {
                ct.ThrowIfCancellationRequested();
                if (ShouldQueueOfflineRetry(boundAccountId))
                {
                    onError?.Invoke(new OperationCanceledException(supersededReason));
                }
                return false;
            }

            try
            {
                var opToken = linkedCts!.Token;
                if (opToken.IsCancellationRequested || Interlocked.Read(ref _generation) != boundGen)
                {
                    ct.ThrowIfCancellationRequested();
                    if (ShouldQueueOfflineRetry(boundAccountId))
                    {
                        onError?.Invoke(new OperationCanceledException("Push superseded before execution."));
                    }
                    return false;
                }

                var result = await pushAction(opToken).ConfigureAwait(false);

                if (result)
                {
                    // The remote write already landed, even if the generation moved
                    // on while it was in flight. Always run onSuccess cleanup:
                    // skipping it would leave the upfront-queued pending row to
                    // drain again later — into the new account after a switch.
                    onSuccess?.Invoke();
                    succeeded = true;
                }

                return result;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                // Cancelled internally by Begin/Complete/Disconnect. Queue offline
                // for retry unless Disconnect unlinked the account (queues were
                // intentionally cleared) or a different account is now known.
                if (ShouldQueueOfflineRetry(boundAccountId))
                {
                    onError?.Invoke(ex);
                }
                return false;
            }
            catch (Exception ex)
            {
                if (ShouldQueueOfflineRetry(boundAccountId))
                {
                    onError?.Invoke(ex);
                }
                return false;
            }
            finally
            {
                lock (_ctsLock)
                {
                    if (ReferenceEquals(_activeNetworkCts, linkedCts))
                    {
                        _activeNetworkCts = null;
                    }
                }
                linkedCts!.Dispose();
            }
        }
        finally
        {
            _operationGate.Release();
            if (succeeded)
            {
                try { SyncCompleted?.Invoke(this, EventArgs.Empty); } catch { }
            }
        }
    }


    /// <summary>
    /// A history/list ADD whose item Trakt could not match comes back HTTP 201 with the
    /// item under <c>not_found</c>; discarding that response reports success for a
    /// play that never landed (and deletes the pending row on drain). Throw so the
    /// push queues offline / the drain keeps the row. REMOVE stays exempt: removing
    /// something Trakt does not have is already the desired end state.
    /// </summary>
    /// <summary>
    /// Audit 2026-12-30 (A-S5): a create-list response links the local list
    /// whenever <c>ids.trakt &gt; 0</c>. The slug is optional in the response:
    /// absent/null/empty/non-string slug falls back to the derived slug
    /// instead of leaving the list unlinked (which created a duplicate
    /// remote list on the next sync). Returns false only when there is no
    /// usable Trakt id to link.
    /// </summary>
    internal static bool TryParseCreatedListLink(
        JsonElement createdElement, string localListName, out long traktListId, out string traktSlug)
    {
        traktListId = 0;
        traktSlug = string.Empty;
        if (createdElement.ValueKind != JsonValueKind.Object ||
            !createdElement.TryGetProperty("ids", out var idsObj) ||
            idsObj.ValueKind != JsonValueKind.Object ||
            !idsObj.TryGetProperty("trakt", out var traktIdProp) ||
            traktIdProp.ValueKind != JsonValueKind.Number ||
            !traktIdProp.TryGetInt64(out traktListId) ||
            traktListId <= 0)
        {
            traktListId = 0;
            return false;
        }

        // Review S1: trim a present slug; a derived slug that is still
        // blank (legacy blank local name) falls back to a stable
        // id-based slug instead of making LinkTraktCustomList throw and
        // leaving the list unlinked (duplicate remote list next sync).
        var presentSlug = idsObj.TryGetProperty("slug", out var slugProp) &&
                          slugProp.ValueKind == JsonValueKind.String
            ? slugProp.GetString()?.Trim()
            : null;
        if (!string.IsNullOrEmpty(presentSlug))
        {
            traktSlug = presentSlug;
        }
        else
        {
            var derived = (localListName ?? string.Empty).Trim().ToLowerInvariant().Replace(' ', '-');
            traktSlug = string.IsNullOrWhiteSpace(derived) ? $"list-{traktListId}" : derived;
        }
        return true;
    }

    private static void ThrowIfWriteNotFound(JsonElement response)
    {
        if (response.ValueKind != JsonValueKind.Object) return;
        if (!response.TryGetProperty("not_found", out var notFound) ||
            notFound.ValueKind != JsonValueKind.Object) return;

        var count = 0;
        foreach (var key in new[] { "movies", "shows", "episodes", "seasons" })
        {
            if (notFound.TryGetProperty(key, out var items) && items.ValueKind == JsonValueKind.Array)
                count += items.GetArrayLength();
        }

        if (count > 0)
            throw new InvalidOperationException($"Trakt could not match {count} history item(s) (not_found).");
    }

    /// <inheritdoc />
    public async Task<bool> PushMovieWatchedAsync(int tmdbId, DateTimeOffset watchedAt, bool isWatched, CancellationToken ct = default)
    {
        if (tmdbId <= 0) return false;
        var auth = _authService.GetAuthState();
        if (!HasLinkedTraktAccount(auth)) return false;

        // Click-time registration (M2/R1): a matched registration means the
        // pending rows already exist, so this push must not enqueue
        // duplicates. No match means this surface never registered (or the
        // registration is gone): this push is the newest intent and must
        // enqueue its own row on offline/failure — another registration
        // outstanding must not suppress it (that lost the click, R1). A
        // registration overtaken by a newer click is superseded: skip the
        // network call and retire this click's watched row and its watchlist
        // REMOVE row (a newer watched click carries its own removal; a
        // newer unwatched click cancels this click's removal side effect).
        var (registration, _, supersededByNewer) = ConsumePendingRegistration(
            WatchedRegistrationKey("MOVIE", tmdbId, null, null),
            WatchedFingerprint(isWatched, watchedAt));
        var pendingAlreadyRegistered = registration is not null;
        if (supersededByNewer)
        {
            if (registration?.RowId is int supersededRowId)
            {
                _personalLibraryRepository?.DeleteTraktPendingWatched(supersededRowId);
            }
            else if (registration is not null)
            {
                DeleteOneMatchingPendingWatched("MOVIE", tmdbId, isWatched, watchedAt);
            }
            if (registration?.WatchlistRowId is int supersededWatchlistRowId)
            {
                _personalLibraryRepository?.DeleteTraktPendingWatchlist(supersededWatchlistRowId);
            }
            return true;
        }

        if (!auth.IsConnected || auth.RequiresReconnect)
        {
            if (!pendingAlreadyRegistered)
            {
                var now = _timeProvider.GetUtcNow();
                _personalLibraryRepository?.EnqueueTraktPendingWatched("MOVIE", tmdbId, null, null, watchedAt, isWatched, now);
                if (isWatched)
                {
                    _personalLibraryRepository?.EnqueueTraktPendingWatchlist("MOVIE", tmdbId, "REMOVE", now);
                }
            }
            return false;
        }

        var watchlistRemovalConfirmed = false;

        var boundGen = Interlocked.Read(ref _generation);
        var boundAccountId = _currentAccountId ?? auth.AccountId;

        return await ExecuteGatedPushAsync(
            boundGen,
            boundAccountId,
            async opToken =>
            {
                var payload = new TraktSyncHistoryPayload(
                    Movies: new[]
                    {
                        new TraktSyncMovieItem(
                            Ids: new TraktSyncIds(Tmdb: tmdbId),
                            WatchedAt: isWatched ? watchedAt : null)
                    });

                if (isWatched)
                {
                    ThrowIfWriteNotFound(await MutateWithAuthRetryAsync(token => _dataClient.AddHistoryAsync(payload, _config.ClientId, token, opToken), opToken, retryAfterRefresh: false).ConfigureAwait(false));
                    try
                    {
                        var removeRes = await MutateWithAuthRetryAsync(token => _dataClient.RemoveWatchlistAsync(tmdbId, TraktMediaKind.Movie, token, _config.ClientId, opToken), opToken).ConfigureAwait(false);
                        watchlistRemovalConfirmed = removeRes.Success;
                        if (!removeRes.Success && !pendingAlreadyRegistered && ShouldQueueOfflineRetry(boundAccountId))
                        {
                            _personalLibraryRepository?.EnqueueTraktPendingWatchlist("MOVIE", tmdbId, "REMOVE", _timeProvider.GetUtcNow());
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (OperationCanceledException)
                    {
                        return false;
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[TraktSyncService] Best-effort watchlist removal after watch failed: {ex.Message}");
                        if (!pendingAlreadyRegistered && ShouldQueueOfflineRetry(boundAccountId))
                        {
                            _personalLibraryRepository?.EnqueueTraktPendingWatchlist("MOVIE", tmdbId, "REMOVE", _timeProvider.GetUtcNow());
                        }
                    }
                }
                else
                {
                    await MutateWithAuthRetryAsync(token => _dataClient.RemoveHistoryAsync(payload, _config.ClientId, token, opToken), opToken).ConfigureAwait(false);
                }
                return true;
            },
            onSuccess: () =>
            {
                // Delete only this click's pre-registered rows (by id): a newer
                // click's pending rows must survive for its own push/drain. The
                // watchlist REMOVE row stays when the best-effort removal did
                // not confirm, so the drain retries it.
                if (registration?.RowId is int watchedRowId)
                {
                    _personalLibraryRepository?.DeleteTraktPendingWatched(watchedRowId);
                }
                else if (registration is not null)
                {
                    // Identity lookup failed at register time: retire one
                    // identical row so the drain does not replay this play.
                    DeleteOneMatchingPendingWatched("MOVIE", tmdbId, isWatched, watchedAt);
                }
                if (watchlistRemovalConfirmed && registration?.WatchlistRowId is int watchlistRowId)
                {
                    _personalLibraryRepository?.DeleteTraktPendingWatchlist(watchlistRowId);
                }
            },
            onError: ex =>
            {
                System.Diagnostics.Debug.WriteLine($"[TraktSyncService] PushMovieWatchedAsync failed, enqueued offline: {ex.Message}");
                if (pendingAlreadyRegistered) return;
                var now = _timeProvider.GetUtcNow();
                _personalLibraryRepository?.EnqueueTraktPendingWatched("MOVIE", tmdbId, null, null, watchedAt, isWatched, now);
                if (isWatched)
                {
                    _personalLibraryRepository?.EnqueueTraktPendingWatchlist("MOVIE", tmdbId, "REMOVE", now);
                }
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> PushMovieWatchDateEditAsync(int tmdbId, DateTimeOffset previousWatchedAt, DateTimeOffset newWatchedAt, CancellationToken ct = default)
    {
        if (tmdbId <= 0 || previousWatchedAt == newWatchedAt) return false;
        var auth = _authService.GetAuthState();
        if (!HasLinkedTraktAccount(auth)) return false;
        if (!auth.IsConnected || auth.RequiresReconnect)
        {
            // The pending-watched queue replays unwatches timestamp-less (and
            // drops them while local events remain), so it cannot carry a
            // timestamped remove. Queueing only the add would duplicate the
            // play on Trakt; leave the edit local until a future sync/edit.
            AppDiagnosticsLog.Record("TraktSync", "Watch-date edit not pushed: Trakt offline/reconnect required; no offline queue entry created.");
            return false;
        }

        var boundGen = Interlocked.Read(ref _generation);
        var boundAccountId = _currentAccountId ?? auth.AccountId;
        var removedOldPlay = false;
        var addConfirmed = false;
        var compensatingQueued = false;

        // Once the old play is gone remotely, the edited play MUST be restored
        // somehow: ExecuteGatedPushAsync suppresses onError on disconnect /
        // account switch and rethrows caller cancellation without invoking it,
        // so queueing cannot live only in onError. This runs from the gated
        // delegate's catch, from onError, and from the outer finally — exactly
        // once (compensatingQueued), and never after a confirmed add. The
        // sync-time cross-account guard clears foreign-owner queues before
        // drain, so queueing unconditionally cannot leak into a new account.
        void QueueCompensatingAddOnce(string reason)
        {
            if (!removedOldPlay || addConfirmed || compensatingQueued) return;
            try
            {
                _personalLibraryRepository?.EnqueueTraktPendingWatched(
                    "MOVIE", tmdbId, null, null, newWatchedAt, true, _timeProvider.GetUtcNow());
                compensatingQueued = true;
                AppDiagnosticsLog.Record("TraktSync",
                    $"Watch-date edit: old play removed but new play not confirmed ({reason}); queued pending add for TMDB {tmdbId}.");
            }
            catch (Exception queueEx)
            {
                // Leave compensatingQueued false so a later path can retry.
                AppDiagnosticsLog.Record("TraktSync",
                    $"Watch-date edit: FAILED to queue compensating add for TMDB {tmdbId} ({reason}): {queueEx.Message}");
            }
        }

        try
        {
            return await ExecuteGatedPushAsync(
                boundGen,
                boundAccountId,
                async opToken =>
                {
                    try
                    {
                        var removePayload = new TraktSyncHistoryPayload(
                            Movies: new[]
                            {
                                new TraktSyncMovieItem(
                                    Ids: new TraktSyncIds(Tmdb: tmdbId),
                                    WatchedAt: previousWatchedAt)
                            });
                        var removeResponse = await MutateWithAuthRetryAsync(
                            token => _dataClient.RemoveHistoryAsync(removePayload, _config.ClientId, token, opToken),
                            opToken).ConfigureAwait(false);

                        // Validate remove accounting before adding: if Trakt's
                        // stored timestamp differs from local, deleted.movies is
                        // 0 and adding anyway would duplicate the play.
                        var deleted = ReadHistoryMovieCount(removeResponse, "deleted", out _);
                        if (deleted is null)
                        {
                            // 2xx but no usable accounting: the remove most
                            // likely landed, so treat the old play as gone and
                            // let the compensating queue restore the edited
                            // play instead of adding blind or losing it.
                            removedOldPlay = true;
                            throw new InvalidOperationException(
                                "Trakt history/remove response did not account for the removed play (missing/malformed deleted.movies).");
                        }
                        if (deleted.Value == 0)
                        {
                            AppDiagnosticsLog.Record("TraktSync",
                                $"Watch-date edit aborted for TMDB {tmdbId}: Trakt deleted 0 plays at the previous timestamp (stored timestamp likely differs); new play NOT added to avoid a duplicate.");
                            return false;
                        }
                        removedOldPlay = true;

                        var addPayload = new TraktSyncHistoryPayload(
                            Movies: new[]
                            {
                                new TraktSyncMovieItem(
                                    Ids: new TraktSyncIds(Tmdb: tmdbId),
                                    WatchedAt: newWatchedAt)
                            });
                        var addResponse = await MutateWithAuthRetryAsync(
                            token => _dataClient.AddHistoryAsync(addPayload, _config.ClientId, token, opToken),
                            opToken, retryAfterRefresh: false).ConfigureAwait(false);
                        ThrowIfWriteNotFound(addResponse);

                        // An empty/zero add body after a successful remove
                        // would report success while the play is lost
                        // remotely; throw so the compensating queue fires.
                        var added = ReadHistoryMovieCount(addResponse, "added", out var addedMalformed);
                        var existing = ReadHistoryMovieCount(addResponse, "existing", out var existingMalformed);
                        if (addedMalformed || existingMalformed ||
                            (added ?? 0) + (existing ?? 0) < 1)
                        {
                            throw new InvalidOperationException(
                                "Trakt history add response did not account for the edited play (added/existing movies < 1).");
                        }

                        addConfirmed = true;
                        return true;
                    }
                    catch
                    {
                        // Covers add failure, disconnect/supersede cancellation
                        // and caller cancellation alike — all before
                        // ExecuteGatedPushAsync decides whether onError runs.
                        QueueCompensatingAddOnce("push failed or was cancelled after remove");
                        throw;
                    }
                },
                onSuccess: null,
                onError: ex =>
                {
                    System.Diagnostics.Debug.WriteLine($"[TraktSyncService] PushMovieWatchDateEditAsync failed: {ex.Message}");
                    QueueCompensatingAddOnce(ex.Message);
                },
                ct).ConfigureAwait(false);
        }
        finally
        {
            // Caller cancellation rethrows out of ExecuteGatedPushAsync; the
            // delegate catch normally queued already, this is the backstop.
            QueueCompensatingAddOnce("push ended without a confirmed add");
        }
    }

    /// <summary>
    /// Reads <c>{section}.movies</c> from a Trakt history write response.
    /// Returns null when the section/count is absent; <paramref name="malformed"/>
    /// is true when it is present but not a non-negative integer count (the same
    /// accounting rule as the batch writers' ValidateBatchItemWriteResponse).
    /// </summary>
    private static int? ReadHistoryMovieCount(JsonElement response, string section, out bool malformed)
    {
        malformed = false;
        if (response.ValueKind != JsonValueKind.Object ||
            !response.TryGetProperty(section, out var sectionEl))
        {
            return null;
        }
        if (sectionEl.ValueKind != JsonValueKind.Object ||
            !sectionEl.TryGetProperty("movies", out var countEl))
        {
            malformed = sectionEl.ValueKind != JsonValueKind.Object;
            return null;
        }
        if (countEl.ValueKind != JsonValueKind.Number ||
            !countEl.TryGetInt32(out var value) ||
            value < 0)
        {
            malformed = true;
            return null;
        }
        return value;
    }

    /// <inheritdoc />
    public async Task<bool> PushEpisodeWatchedAsync(int showTmdbId, int seasonNumber, int episodeNumber, DateTimeOffset watchedAt, bool isWatched, CancellationToken ct = default)
    {
        if (showTmdbId <= 0 || seasonNumber < 0 || episodeNumber <= 0) return false;
        var auth = _authService.GetAuthState();
        if (!HasLinkedTraktAccount(auth)) return false;
        if (!auth.IsConnected || auth.RequiresReconnect)
        {
            _personalLibraryRepository?.EnqueueTraktPendingWatched("EPISODE", showTmdbId, seasonNumber, episodeNumber, watchedAt, isWatched, _timeProvider.GetUtcNow());
            return false;
        }

        var boundGen = Interlocked.Read(ref _generation);
        var boundAccountId = _currentAccountId ?? auth.AccountId;

        return await ExecuteGatedPushAsync(
            boundGen,
            boundAccountId,
            async opToken =>
            {
                var episodeItem = new TraktSyncEpisodeItem(
                    Number: episodeNumber,
                    WatchedAt: isWatched ? watchedAt : null);

                var seasonItem = new TraktSyncSeasonItem(
                    Number: seasonNumber,
                    Episodes: new[] { episodeItem });

                var payload = new TraktSyncHistoryPayload(
                    Shows: new[]
                    {
                        new TraktSyncShowItem(
                            Ids: new TraktSyncIds(Tmdb: showTmdbId),
                            Seasons: new[] { seasonItem })
                    });

                if (isWatched)
                {
                    ThrowIfWriteNotFound(await MutateWithAuthRetryAsync(token => _dataClient.AddHistoryAsync(payload, _config.ClientId, token, opToken), opToken, retryAfterRefresh: false).ConfigureAwait(false));
                }
                else
                {
                    await MutateWithAuthRetryAsync(token => _dataClient.RemoveHistoryAsync(payload, _config.ClientId, token, opToken), opToken).ConfigureAwait(false);
                }
                return true;
            },
            onSuccess: null,
            onError: ex =>
            {
                System.Diagnostics.Debug.WriteLine($"[TraktSyncService] PushEpisodeWatchedAsync failed, enqueued offline: {ex.Message}");
                _personalLibraryRepository?.EnqueueTraktPendingWatched("EPISODE", showTmdbId, seasonNumber, episodeNumber, watchedAt, isWatched, _timeProvider.GetUtcNow());
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> PushShowWatchedAsync(int showTmdbId, DateTimeOffset watchedAt, bool isWatched, CancellationToken ct = default)
    {
        if (showTmdbId <= 0) return false;
        var auth = _authService.GetAuthState();
        if (!HasLinkedTraktAccount(auth)) return false;

        // Click-time registration (Library H2/R1): as in PushMovieWatchedAsync
        // — a matched registration must not enqueue a duplicate (the drain
        // would replay it as a second play), an unmatched push is the newest
        // intent and enqueues its own row (context-menu/TV-details pushes
        // never register; suppressing them behind a Library batch
        // registration lost the click), and a registration overtaken by a
        // newer click skips instead of landing after it.
        var (registration, _, supersededByNewer) = ConsumePendingRegistration(
            WatchedRegistrationKey("SHOW", showTmdbId, null, null),
            WatchedFingerprint(isWatched, watchedAt));
        var pendingAlreadyRegistered = registration is not null;
        if (supersededByNewer)
        {
            if (registration?.RowId is int supersededRowId)
            {
                _personalLibraryRepository?.DeleteTraktPendingWatched(supersededRowId);
            }
            else if (registration is not null)
            {
                DeleteOneMatchingPendingWatched("SHOW", showTmdbId, isWatched, watchedAt);
            }
            return true;
        }

        if (!auth.IsConnected || auth.RequiresReconnect)
        {
            if (!pendingAlreadyRegistered)
            {
                _personalLibraryRepository?.EnqueueTraktPendingWatched("SHOW", showTmdbId, null, null, watchedAt, isWatched, _timeProvider.GetUtcNow());
            }
            return false;
        }

        var boundGen = Interlocked.Read(ref _generation);
        var boundAccountId = _currentAccountId ?? auth.AccountId;

        return await ExecuteGatedPushAsync(
            boundGen,
            boundAccountId,
            async opToken =>
            {
                var payload = new TraktSyncHistoryPayload(
                    Shows: new[]
                    {
                        new TraktSyncShowItem(
                            Ids: new TraktSyncIds(Tmdb: showTmdbId),
                            WatchedAt: isWatched ? watchedAt : null)
                    });

                if (isWatched)
                {
                    ThrowIfWriteNotFound(await MutateWithAuthRetryAsync(token => _dataClient.AddHistoryAsync(payload, _config.ClientId, token, opToken), opToken, retryAfterRefresh: false).ConfigureAwait(false));
                }
                else
                {
                    await MutateWithAuthRetryAsync(token => _dataClient.RemoveHistoryAsync(payload, _config.ClientId, token, opToken), opToken).ConfigureAwait(false);
                }
                return true;
            },
            onSuccess: () =>
            {
                // Delete only this click's pre-registered row (by id): a newer
                // click's pending row must survive for its own push/drain.
                if (registration?.RowId is int watchedRowId)
                {
                    _personalLibraryRepository?.DeleteTraktPendingWatched(watchedRowId);
                }
                else if (registration is not null)
                {
                    DeleteOneMatchingPendingWatched("SHOW", showTmdbId, isWatched, watchedAt);
                }
            },
            onError: ex =>
            {
                System.Diagnostics.Debug.WriteLine($"[TraktSyncService] PushShowWatchedAsync failed, enqueued offline: {ex.Message}");
                if (pendingAlreadyRegistered) return;
                _personalLibraryRepository?.EnqueueTraktPendingWatched("SHOW", showTmdbId, null, null, watchedAt, isWatched, _timeProvider.GetUtcNow());
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> PushMovieWatchlistAsync(long tmdbId, bool inWatchlist, CancellationToken ct = default)
    {
        if (!IsValidTmdbId(tmdbId)) return false;
        var tmdbInt = (int)tmdbId;
        var auth = _authService.GetAuthState();
        if (!HasLinkedTraktAccount(auth)) return false;
        var action = inWatchlist ? "ADD" : "REMOVE";
        var now = _timeProvider.GetUtcNow();

        // Click-time registration (M2/R1): a matched registration already
        // queued the row; an unmatched push is the newest intent and queues
        // its own row (replacing an older click's, whose push now skips as
        // superseded) instead of being suppressed by that registration. A
        // registration overtaken by a newer click skips entirely.
        var (registration, _, supersededByNewer) = ConsumePendingRegistration(
            WatchlistRegistrationKey("MOVIE", tmdbInt), action);
        if (supersededByNewer)
        {
            return true;
        }
        if (registration is null)
        {
            // Upfront queueing protects from pruning race while waiting on gate
            _personalLibraryRepository?.EnqueueTraktPendingWatchlist("MOVIE", tmdbInt, action, now);
        }

        if (!auth.IsConnected || auth.RequiresReconnect)
        {
            return false;
        }

        var boundGen = Interlocked.Read(ref _generation);
        var boundAccountId = _currentAccountId ?? auth.AccountId;

        return await ExecuteGatedPushAsync(
            boundGen,
            boundAccountId,
            async opToken =>
            {
                var result = inWatchlist
                    ? await MutateWithAuthRetryAsync(token => _dataClient.AddWatchlistAsync(tmdbId, TraktMediaKind.Movie, token, _config.ClientId, opToken), opToken).ConfigureAwait(false)
                    : await MutateWithAuthRetryAsync(token => _dataClient.RemoveWatchlistAsync(tmdbId, TraktMediaKind.Movie, token, _config.ClientId, opToken), opToken).ConfigureAwait(false);

                if (!result.Success)
                {
                    AppDiagnosticsLog.Record("TraktWatchlist", $"PushMovieWatchlistAsync failed: {result.Error}");
                    return false;
                }

                return true;
            },
            onSuccess: () =>
            {
                // Delete only this click's row: a newer click's pending row
                // (registered while this push was queued/in flight) must
                // survive for its own push/drain (M2).
                if (registration?.RowId is int rowId)
                {
                    _personalLibraryRepository?.DeleteTraktPendingWatchlist(rowId);
                }
                else
                {
                    // Unregistered push (row queued upfront above) or unknown
                    // row identity: retire the row only if it is still this
                    // push's action with no live registration behind it.
                    DeleteOwnPendingWatchlistRow("MOVIE", tmdbInt, action);
                }
            },
            onError: ex => AppDiagnosticsLog.Record("TraktWatchlist", $"PushMovieWatchlistAsync error: {ex.Message}"),
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> PushShowWatchlistAsync(long tmdbId, bool inWatchlist, CancellationToken ct = default)
    {
        if (!IsValidTmdbId(tmdbId)) return false;
        var tmdbInt = (int)tmdbId;
        var auth = _authService.GetAuthState();
        if (!HasLinkedTraktAccount(auth)) return false;
        var action = inWatchlist ? "ADD" : "REMOVE";
        var now = _timeProvider.GetUtcNow();

        // Click-time registration (M2/R1): a matched registration already
        // queued the row; an unmatched push is the newest intent and queues
        // its own row (replacing an older click's, whose push now skips as
        // superseded) instead of being suppressed by that registration. A
        // registration overtaken by a newer click skips entirely.
        var (registration, _, supersededByNewer) = ConsumePendingRegistration(
            WatchlistRegistrationKey("SHOW", tmdbInt), action);
        if (supersededByNewer)
        {
            return true;
        }
        if (registration is null)
        {
            // Upfront queueing protects from pruning race while waiting on gate
            _personalLibraryRepository?.EnqueueTraktPendingWatchlist("SHOW", tmdbInt, action, now);
        }

        if (!auth.IsConnected || auth.RequiresReconnect)
        {
            return false;
        }

        var boundGen = Interlocked.Read(ref _generation);
        var boundAccountId = _currentAccountId ?? auth.AccountId;

        return await ExecuteGatedPushAsync(
            boundGen,
            boundAccountId,
            async opToken =>
            {
                var result = inWatchlist
                    ? await MutateWithAuthRetryAsync(token => _dataClient.AddWatchlistAsync(tmdbId, TraktMediaKind.Show, token, _config.ClientId, opToken), opToken).ConfigureAwait(false)
                    : await MutateWithAuthRetryAsync(token => _dataClient.RemoveWatchlistAsync(tmdbId, TraktMediaKind.Show, token, _config.ClientId, opToken), opToken).ConfigureAwait(false);

                if (!result.Success)
                {
                    AppDiagnosticsLog.Record("TraktWatchlist", $"PushShowWatchlistAsync failed: {result.Error}");
                    return false;
                }

                return true;
            },
            onSuccess: () =>
            {
                // Delete only this click's row: a newer click's pending row
                // (registered while this push was queued/in flight) must
                // survive for its own push/drain (M2).
                if (registration?.RowId is int rowId)
                {
                    _personalLibraryRepository?.DeleteTraktPendingWatchlist(rowId);
                }
                else
                {
                    // Unregistered push (row queued upfront above) or unknown
                    // row identity: retire the row only if it is still this
                    // push's action with no live registration behind it.
                    DeleteOwnPendingWatchlistRow("SHOW", tmdbInt, action);
                }
            },
            onError: ex => AppDiagnosticsLog.Record("TraktWatchlist", $"PushShowWatchlistAsync error: {ex.Message}"),
            ct).ConfigureAwait(false);
    }

    internal void StartPeriodicSync()
    {
        lock (_periodicLock)
        {
            if (_disposed) return;
            StopPeriodicSync();
            _periodicSyncCts = new CancellationTokenSource();
            var token = _periodicSyncCts.Token;
            _periodicSyncTask = Task.Run(() => RunPeriodicSyncLoopAsync(token), token);
        }
    }

    internal void StopPeriodicSync()
    {
        lock (_periodicLock)
        {
            if (_periodicSyncCts != null)
            {
                var cts = _periodicSyncCts;
                var loop = _periodicSyncTask;
                _periodicSyncCts = null;
                _periodicSyncTask = null;
                try { cts.Cancel(); } catch { }
                // Audit 2026-12-31: do not dispose the CTS while the loop may
                // still use its token (e.g. inside SyncAsync(ct) creating
                // linked sources); dispose once the loop has exited.
                if (loop is null)
                {
                    cts.Dispose();
                }
                else
                {
                    _ = loop.ContinueWith(
                        static (_, state) => ((CancellationTokenSource)state!).Dispose(),
                        cts,
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
            }
        }
    }

    private async Task RunPeriodicSyncLoopAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);

            while (!ct.IsCancellationRequested && !_disposed)
            {
                var auth = _authService.GetAuthState();
                if (auth.IsConnected && !auth.RequiresReconnect && !_syncState.IsSyncing)
                {
                    if (_operationGate.CurrentCount > 0)
                    {
                        try
                        {
                            await SyncAsync(ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            break;
                        }
                        catch (Exception ex)
                        {
                            AppDiagnosticsLog.Record("TraktSync", $"Periodic sync failed: {ex.Message}");
                        }
                    }
                }

                await Task.Delay(TimeSpan.FromMinutes(3), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on cancellation/shutdown
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Record("TraktSync", $"Periodic sync loop error: {ex.Message}");
        }
    }

    // Audit 2026-12-31 B-H1: returns false when the step failed so SyncAsync
    // does not report success over a silently skipped reconciliation.
    private async Task<bool> ReconcileDownstreamWatchedAsync(string accountId, bool watchedMoviesFetchSucceeded, bool watchedShowsFetchSucceeded, CancellationToken cancellationToken, TraktLocalSnapshot? prebuiltSnapshot = null)
    {
        if (_snapshotBuilder is null || (_personalLibraryRepository is null && _watchHistoryRepository is null))
        {
            return true;
        }

        try
        {
            var snapshot = prebuiltSnapshot ?? await _snapshotBuilder.BuildSnapshotAsync(cancellationToken).ConfigureAwait(false);
            if (snapshot is null || snapshot.Candidates.Count == 0) return true;

            var now = _timeProvider.GetUtcNow();

            // Defense-in-depth (H1): if any pending unwatched action survived drain (e.g., transient error),
            // do not resurrect those movies/shows/episodes locally from remote watched cache.
            var survivingUnwatchedMovies = new HashSet<int>();
            var survivingUnwatchedShows = new HashSet<int>();
            var survivingUnwatchedEpisodes = new HashSet<(int ShowTmdbId, int SeasonNumber, int EpisodeNumber)>();
            if (_personalLibraryRepository is not null)
            {
                var survivingWatched = _personalLibraryRepository.ListTraktPendingWatched();
                foreach (var group in survivingWatched.GroupBy(a => (Kind: a.MediaKind.Trim().ToUpperInvariant(), a.TmdbId, a.SeasonNumber, a.EpisodeNumber)))
                {
                    var latest = group.OrderBy(a => a.CreatedAt).ThenBy(a => a.Id).Last();
                    if (latest.IsWatched) continue;

                    if (group.Key.Kind == "MOVIE")
                    {
                        survivingUnwatchedMovies.Add(group.Key.TmdbId);
                    }
                    else if (group.Key.Kind == "SHOW")
                    {
                        survivingUnwatchedShows.Add(group.Key.TmdbId);
                    }
                    else if (group.Key.Kind == "EPISODE" && group.Key.SeasonNumber.HasValue && group.Key.EpisodeNumber.HasValue)
                    {
                        survivingUnwatchedEpisodes.Add((group.Key.TmdbId, group.Key.SeasonNumber.Value, group.Key.EpisodeNumber.Value));
                    }
                }
            }

            // 1. Reconcile Watched Movies. Only from a snapshot fetched THIS sync:
            // applying the stale cache after a failed fetch resurrects movies the
            // user unwatched online (no pending row survives to guard them).
            if (watchedMoviesFetchSucceeded && _personalLibraryRepository is not null)
            {
                var watchedMovies = GetWatchedMovies(accountId);
                foreach (var remoteMovie in watchedMovies)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    int? tmdbId = remoteMovie.TmdbId is > 0 and <= int.MaxValue ? (int)remoteMovie.TmdbId.Value : null;
                    if (tmdbId.HasValue && survivingUnwatchedMovies.Contains(tmdbId.Value)) continue;

                    var remoteIdentity = new TraktIdentity(
                        TraktMediaKind.Movie,
                        TraktId: remoteMovie.TraktId,
                        TmdbId: tmdbId,
                        ImdbId: remoteMovie.ImdbId);

                    if (!remoteIdentity.IsValid) continue;

                    var match = snapshot.Match(remoteIdentity);
                    if (match.Status == TraktMatchStatus.Matched &&
                        match.Candidate is { } candidate &&
                        candidate.LocalId > 0 &&
                        candidate.Availability == TraktAvailability.Available)
                    {
                        var events = _personalLibraryRepository.GetWatchEvents(candidate.LocalId);
                        if (events == null || events.Count == 0)
                        {
                            // Audit 2026-12-26 A-H1: AddWatchEvent rejects future
                            // dates; a skewed/future Trakt timestamp must clamp
                            // to now instead of aborting the whole sync.
                            var watchedAt = remoteMovie.LastWatchedAt is { } remoteWatched && remoteWatched < now
                                ? remoteWatched
                                : now;
                            _personalLibraryRepository.AddWatchEvent(candidate.LocalId, watchedAt, now);
                        }
                    }
                    // CRITICAL: If candidate == null or candidate.Availability != Available, do nothing!
                    // Zero Ghost Media Invariant: Never create, synthesize, or register movies for remote watched items.
                }
            }

            // 2. Reconcile Watched Shows and Episodes (same fresh-fetch gate)
            if (watchedShowsFetchSucceeded && _watchHistoryRepository is not null)
            {
                var watchedShows = GetWatchedShows(accountId);
                foreach (var remoteShow in watchedShows)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    int? showTmdbId = remoteShow.TmdbId is > 0 and <= int.MaxValue ? (int)remoteShow.TmdbId.Value : null;
                    if (showTmdbId.HasValue && survivingUnwatchedShows.Contains(showTmdbId.Value)) continue;

                    var showIdentity = new TraktIdentity(
                        TraktMediaKind.Show,
                        TraktId: remoteShow.TraktId,
                        TmdbId: showTmdbId,
                        ImdbId: remoteShow.ImdbId);

                    if (!showIdentity.IsValid) continue;

                    var showMatch = snapshot.Match(showIdentity);
                    if (showMatch.Status != TraktMatchStatus.Matched || showMatch.Candidate is not { } showCandidate || showCandidate.LocalId <= 0)
                    {
                        // No local show matched. Strictly ignore (Zero Ghost Media).
                        continue;
                    }

                    var localWatchedEpisodeIds = new HashSet<int>(_watchHistoryRepository.GetWatchedEpisodeIds(showCandidate.LocalId));

                    foreach (var season in remoteShow.Seasons)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        foreach (var ep in season.Episodes)
                        {
                            cancellationToken.ThrowIfCancellationRequested();

                            if (showTmdbId.HasValue && survivingUnwatchedEpisodes.Contains((showTmdbId.Value, season.Number, ep.Number)))
                            {
                                continue;
                            }

                            var epIdentity = new TraktIdentity(
                                TraktMediaKind.Episode,
                                ShowTraktId: remoteShow.TraktId,
                                ShowTmdbId: showTmdbId,
                                ShowImdbId: remoteShow.ImdbId,
                                SeasonNumber: season.Number,
                                EpisodeNumber: ep.Number);

                            var epMatch = snapshot.Match(epIdentity);
                            if (epMatch.Status == TraktMatchStatus.Matched &&
                                epMatch.Candidate is { } epCandidate &&
                                epCandidate.LocalId > 0 &&
                                epCandidate.Availability == TraktAvailability.Available)
                            {
                                if (localWatchedEpisodeIds.Add(epCandidate.LocalId))
                                {
                                    // Mirror the movie clamp above: AddEpisodeWatchEvent
                                    // rejects future dates, so a skewed/future Trakt
                                    // timestamp must clamp to now instead of aborting
                                    // watched reconciliation on every sync.
                                    var watchedAt = ep.LastWatchedAt is { } remoteWatched && remoteWatched < now
                                        ? remoteWatched
                                        : now;
                                    _watchHistoryRepository.AddEpisodeWatchEvent(epCandidate.LocalId, watchedAt, now);
                                }
                            }
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (!IsUnauthorizedException(ex))
        {
            AppDiagnosticsLog.Record("TraktSync", $"Downstream watched reconciliation failed: {ex.Message}");
            return false;
        }

        return true;
    }

    // Review 2026-12-31 MUST-FIX 2: members whose protective pending ADD
    // could not be enqueued are persisted (settings JSON, same pattern as
    // the pending-favorites queue) so protection survives the cycle that
    // discovered it. Without this the next sync saw a linked list, no
    // pending row and an empty in-memory set, and pruned the member as
    // remotely absent — deferring the data loss by one cycle.
    private const string UnprotectedListMembersSettingsKey = "trakt_unprotected_list_members";
    private readonly object _unprotectedListMembersLock = new();

    private sealed record PersistedUnprotectedListMember(long TraktListId, string Kind, int TmdbId);

    private HashSet<(long TraktListId, CustomListMediaKind Kind, int TmdbId)>
        LoadPersistedUnprotectedListMembers()
    {
        lock (_unprotectedListMembersLock)
        {
            var result = new HashSet<(long TraktListId, CustomListMediaKind Kind, int TmdbId)>();
            var raw = _settingsRepository?.Get(UnprotectedListMembersSettingsKey);
            if (string.IsNullOrWhiteSpace(raw)) return result;
            try
            {
                var loaded = JsonSerializer.Deserialize<List<PersistedUnprotectedListMember>>(raw)
                             ?? new List<PersistedUnprotectedListMember>();
                foreach (var entry in loaded)
                {
                    if (entry is null || entry.TraktListId <= 0 || entry.TmdbId <= 0) continue;
                    if (Enum.TryParse<CustomListMediaKind>(entry.Kind, ignoreCase: true, out var kind) &&
                        Enum.IsDefined(kind))
                    {
                        result.Add((entry.TraktListId, kind, entry.TmdbId));
                    }
                }
                return result;
            }
            catch
            {
                QuarantineCorruptSettingsJson(UnprotectedListMembersSettingsKey, raw);
                return result;
            }
        }
    }

    private void SavePersistedUnprotectedListMembers(
        IReadOnlySet<(long TraktListId, CustomListMediaKind Kind, int TmdbId)> members)
    {
        lock (_unprotectedListMembersLock)
        {
            try
            {
                if (_settingsRepository is null) return;
                if (members.Count == 0)
                {
                    _settingsRepository.Delete(UnprotectedListMembersSettingsKey);
                    return;
                }
                var persisted = members
                    .OrderBy(m => m.TraktListId).ThenBy(m => m.Kind).ThenBy(m => m.TmdbId)
                    .Select(m => new PersistedUnprotectedListMember(m.TraktListId, m.Kind.ToString(), m.TmdbId))
                    .ToList();
                _settingsRepository.Set(
                    UnprotectedListMembersSettingsKey,
                    JsonSerializer.Serialize(persisted),
                    _timeProvider.GetUtcNow());
            }
            catch (Exception ex)
            {
                // Best effort: the in-memory set still protects this cycle,
                // and a stale persisted entry is re-validated (pending-row /
                // member / list checks) before it can enqueue anything.
                AppDiagnosticsLog.Record("TraktSync",
                    $"Failed to persist unprotected list members: {ex.Message}");
            }
        }
    }

    private void RecordPersistedUnprotectedListMember(
        (long TraktListId, CustomListMediaKind Kind, int TmdbId) member)
    {
        try
        {
            var members = LoadPersistedUnprotectedListMembers();
            if (members.Add(member))
            {
                SavePersistedUnprotectedListMembers(members);
            }
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Record("TraktSync",
                $"Failed to record unprotected list member {member.TmdbId} on list {member.TraktListId}: {ex.Message}");
        }
    }

    // Re-attempt the protective enqueue for members persisted by earlier
    // cycles, BEFORE the pending-action drain below so a recovered enqueue
    // is pushed in this same cycle. An entry is dropped only when
    // protection is definitively unnecessary: the list/member is gone
    // locally, or a pending row already exists for the member (an ADD row
    // is the persistent protection itself and drains honestly — push
    // failure keeps the row and counts there; a REMOVE row is newer user
    // intent that an ADD must not fight). If the enqueue still fails the
    // entry stays persisted, joins this cycle's prune-skip set, and counts
    // as a sync failure. Returns (failures, enqueued).
    private (int Failures, int Enqueued) RetryPersistedUnprotectedListMembers(
        HashSet<(long TraktListId, CustomListMediaKind Kind, int TmdbId)> unprotectedMembers,
        CancellationToken cancellationToken)
    {
        if (_personalLibraryRepository is null) return (0, 0);
        var persisted = LoadPersistedUnprotectedListMembers();
        if (persisted.Count == 0) return (0, 0);

        var failures = 0;
        var enqueued = 0;
        var remaining = new HashSet<(long TraktListId, CustomListMediaKind Kind, int TmdbId)>();
        var localLists = _personalLibraryRepository.ListCustomLists();

        foreach (var entry in persisted)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var localList = localLists.FirstOrDefault(l =>
                l.TraktListId == entry.TraktListId &&
                !string.Equals(l.SyncStatus, "PENDING_DELETE", StringComparison.OrdinalIgnoreCase));
            if (localList is null) continue;

            var stillLocalMember = _personalLibraryRepository
                .ListLocalMembersWithTmdb(localList.Id)
                .Any(m => m.Kind == entry.Kind && m.TmdbId == entry.TmdbId);
            if (!stillLocalMember) continue;

            var hasPendingRow = _personalLibraryRepository.ListPendingActions(localList.Id)
                .Any(a => a.MediaKind == entry.Kind && a.TmdbId == entry.TmdbId);
            if (hasPendingRow) continue;

            try
            {
                _personalLibraryRepository.EnqueuePendingAction(
                    localList.Id, entry.Kind, entry.TmdbId, "ADD", _timeProvider.GetUtcNow());
                enqueued++;
            }
            catch (Exception ex)
            {
                failures++;
                remaining.Add(entry);
                unprotectedMembers.Add(entry);
                AppDiagnosticsLog.Record("TraktSync",
                    $"Retry of protective pending ADD for member {entry.TmdbId} on list {entry.TraktListId} still failing: {ex.Message}");
            }
        }

        if (!remaining.SetEquals(persisted))
        {
            SavePersistedUnprotectedListMembers(remaining);
        }
        return (failures, enqueued);
    }

    // Audit 2026-12-31 B-H1: returns the per-item failure count so SyncAsync
    // folds it into failedCount, plus the members whose protective pending
    // ADD could not be enqueued — downstream pruning must skip those this
    // cycle instead of removing them as remotely absent. Review MUST-FIX 2:
    // those members are also persisted and retried on later cycles (see
    // RetryPersistedUnprotectedListMembers), so the skip is not one-cycle.
    private async Task<(HashSet<long> NewlyCreatedTraktListIds, int FailureCount, HashSet<(long TraktListId, CustomListMediaKind Kind, int TmdbId)> UnprotectedMembers)>
        DrainUpstreamCustomListMutationsAsync(CancellationToken cancellationToken)
    {
        var newlyCreatedTraktListIds = new HashSet<long>();
        var unprotectedMembers = new HashSet<(long TraktListId, CustomListMediaKind Kind, int TmdbId)>();
        var failures = 0;
        if (_personalLibraryRepository is null)
        {
            return (newlyCreatedTraktListIds, failures, unprotectedMembers);
        }

        // Protective-enqueue retry needs no list writer; run it even when
        // the writer is unavailable so the pending row (prune protection)
        // exists. Without a writer the row cannot drain this cycle, which
        // is an undrained queue and counts as failure.
        var (retryFailures, retryEnqueued) =
            RetryPersistedUnprotectedListMembers(unprotectedMembers, cancellationToken);
        failures += retryFailures;

        if (_dataClient is not ITraktListWriter listWriter)
        {
            failures += retryEnqueued;
            return (newlyCreatedTraktListIds, failures, unprotectedMembers);
        }

        var now = _timeProvider.GetUtcNow();

        // 0. Upstream List Creation (Local Lists without trakt_list_id -> Trakt)
        var unlinkedLists = _personalLibraryRepository.ListUnlinkedCustomLists();
        if (unlinkedLists.Count > 0)
        {
            foreach (var unlinked in unlinkedLists)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var createdElement = await MutateWithAuthRetryAsync(
                        token => listWriter.CreateCustomListAsync(
                            unlinked.Name, null, "private", _config.ClientId, token, cancellationToken),
                        cancellationToken).ConfigureAwait(false);

                    // A-S5: link on ids.trakt alone; slug falls back to the
                    // derived form when absent/empty (see TryParseCreatedListLink).
                    if (!TryParseCreatedListLink(createdElement, unlinked.Name, out var traktListId, out var traktSlug))
                    {
                        failures++;
                        AppDiagnosticsLog.Record("TraktSync", $"Create-list response for local list {unlinked.Id} '{unlinked.Name}' had no usable ids.trakt; list stays unlinked.");
                    }
                    else
                    {
                        _personalLibraryRepository.LinkTraktCustomList(unlinked.Id, traktListId, traktSlug, now);
                        newlyCreatedTraktListIds.Add(traktListId);

                        // Delete any pending CREATE_LIST action for this list
                        var listPending = _personalLibraryRepository.ListPendingActions(unlinked.Id);
                        foreach (var pa in listPending.Where(a => string.Equals(a.ActionType, "CREATE_LIST", StringComparison.OrdinalIgnoreCase)))
                        {
                            _personalLibraryRepository.DeletePendingAction(pa.Id);
                        }

                        // Push any existing local items with tmdb_id to Trakt
                        var localMembers = _personalLibraryRepository.ListLocalMembersWithTmdb(unlinked.Id);
                        foreach (var member in localMembers)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            try
                            {
                                // A not_found ADD must not look like success (audit
                                // 2026-12-26 C-H2): ThrowIfWriteNotFound routes it to
                                // the catch below, which queues a pending ADD so the
                                // downstream reconcile keeps the local membership
                                // instead of pruning it as remotely absent.
                                if (member.Kind == CustomListMediaKind.Movie)
                                {
                                    var addResult = await MutateWithAuthRetryAsync(
                                        token => listWriter.AddMovieToListAsync(traktListId, member.TmdbId, _config.ClientId, token, cancellationToken),
                                        cancellationToken).ConfigureAwait(false);
                                    ThrowIfWriteNotFound(addResult);
                                }
                                else if (member.Kind == CustomListMediaKind.Show)
                                {
                                    var addResult = await MutateWithAuthRetryAsync(
                                        token => listWriter.AddShowToListAsync(traktListId, member.TmdbId, _config.ClientId, token, cancellationToken),
                                        cancellationToken).ConfigureAwait(false);
                                    ThrowIfWriteNotFound(addResult);
                                }
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException && !IsUnauthorizedException(ex))
                            {
                                failures++;
                                AppDiagnosticsLog.Record("TraktSync", $"Failed to push existing member {member.TmdbId} to Trakt list {traktListId}: {ex.Message}");
                                // Keep a pending ADD so reconcile protects the local
                                // member until the push actually lands. Guarded
                                // (review 2026-12-26): an enqueue failure must not
                                // abort the remaining members' pushes.
                                try
                                {
                                    _personalLibraryRepository.EnqueuePendingAction(
                                        unlinked.Id, member.Kind, member.TmdbId, "ADD", _timeProvider.GetUtcNow());
                                }
                                catch (Exception enqueueEx)
                                {
                                    // B-H1 worst case: without the protective
                                    // pending row the downstream reconcile
                                    // would prune this member as remotely
                                    // absent. Record it as unprotected so
                                    // pruning skips it this cycle, and
                                    // persist it (review MUST-FIX 2) so
                                    // later cycles retry the enqueue
                                    // instead of pruning it then.
                                    failures++;
                                    unprotectedMembers.Add((traktListId, member.Kind, member.TmdbId));
                                    RecordPersistedUnprotectedListMember(
                                        (traktListId, member.Kind, member.TmdbId));
                                    AppDiagnosticsLog.Record("TraktSync", $"Failed to queue pending ADD for member {member.TmdbId} on list {traktListId}: {enqueueEx.Message}");
                                }
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException && !IsUnauthorizedException(ex))
                {
                    failures++;
                    AppDiagnosticsLog.Record("TraktSync", $"Failed to create Trakt list for local list {unlinked.Id} '{unlinked.Name}': {ex.Message}");
                }
            }
        }

        // 1. Drain offline pending actions queue (Upstream Sync Local -> Trakt)
        var pendingActions = _personalLibraryRepository.ListPendingActions();
        if (pendingActions.Count > 0)
        {
            // Filter out any standalone CREATE_LIST actions that were already fulfilled
            var itemActions = pendingActions.Where(a => !string.Equals(a.ActionType, "CREATE_LIST", StringComparison.OrdinalIgnoreCase)).ToList();

            // Queue Compaction (H2): always preserve and replay the chronologically last action per (ListId, MediaKind, TmdbId).
            // Never drop trailing REMOVE actions as "pure no-op", because the item may already exist remotely on Trakt.
            var grouped = itemActions.GroupBy(a => (a.ListId, a.MediaKind, a.TmdbId)).ToList();
            var compactedToReplay = new List<CustomListPendingAction>();

            foreach (var group in grouped)
            {
                var ordered = group.OrderBy(a => a.CreatedAt).ThenBy(a => a.Id).ToList();
                var last = ordered[ordered.Count - 1];

                for (var i = 0; i < ordered.Count - 1; i++)
                {
                    _personalLibraryRepository.DeletePendingAction(ordered[i].Id);
                }

                compactedToReplay.Add(last);
            }

            if (compactedToReplay.Count > 0)
            {
                // Strict Chronological FIFO replay for surviving actions
                compactedToReplay.Sort((x, y) =>
                {
                    var cmp = x.CreatedAt.CompareTo(y.CreatedAt);
                    return cmp != 0 ? cmp : x.Id.CompareTo(y.Id);
                });

                var localLists = _personalLibraryRepository.ListCustomLists().ToDictionary(l => l.Id);

                foreach (var action in compactedToReplay)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (!localLists.TryGetValue(action.ListId, out var localList) || !localList.TraktListId.HasValue || !action.TmdbId.HasValue || !action.MediaKind.HasValue)
                    {
                        // List deleted, unlinked, or action lacks tmdb identity; discard action
                        _personalLibraryRepository.DeletePendingAction(action.Id);
                        continue;
                    }

                    if (!string.Equals(action.ActionType, "ADD", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(action.ActionType, "REMOVE", StringComparison.OrdinalIgnoreCase))
                    {
                        // Unknown action: quarantine the row (keep it, count
                        // the failure) instead of falling through to the
                        // delete below as if it had replayed successfully.
                        failures++;
                        AppDiagnosticsLog.Record("TraktSync", $"Quarantining pending custom-list action {action.Id}: unknown action '{action.ActionType}'.");
                        continue;
                    }

                    try
                    {
                        var traktListId = localList.TraktListId.Value;
                        var tmdbId = action.TmdbId.Value;
                        // ADDs must check not_found (audit 2026-12-26 C-H2): Trakt
                        // answers an unmatched ADD with HTTP 201 + not_found, and
                        // deleting the pending row here let the downstream
                        // reconcile prune the local membership. ThrowIfWriteNotFound
                        // keeps the pending row (catch below) so the member stays
                        // protected. REMOVEs stay exempt: already-absent is success.
                        if (action.MediaKind.Value == CustomListMediaKind.Movie)
                        {
                            if (string.Equals(action.ActionType, "ADD", StringComparison.OrdinalIgnoreCase))
                            {
                                var addResult = await MutateWithAuthRetryAsync(
                                    token => listWriter.AddMovieToListAsync(traktListId, tmdbId, _config.ClientId, token, cancellationToken),
                                    cancellationToken).ConfigureAwait(false);
                                ThrowIfWriteNotFound(addResult);
                            }
                            else if (string.Equals(action.ActionType, "REMOVE", StringComparison.OrdinalIgnoreCase))
                            {
                                await MutateWithAuthRetryAsync(
                                    token => listWriter.RemoveMovieFromListAsync(traktListId, tmdbId, _config.ClientId, token, cancellationToken),
                                    cancellationToken).ConfigureAwait(false);
                            }
                        }
                        else if (action.MediaKind.Value == CustomListMediaKind.Show)
                        {
                            if (string.Equals(action.ActionType, "ADD", StringComparison.OrdinalIgnoreCase))
                            {
                                var addResult = await MutateWithAuthRetryAsync(
                                    token => listWriter.AddShowToListAsync(traktListId, tmdbId, _config.ClientId, token, cancellationToken),
                                    cancellationToken).ConfigureAwait(false);
                                ThrowIfWriteNotFound(addResult);
                            }
                            else if (string.Equals(action.ActionType, "REMOVE", StringComparison.OrdinalIgnoreCase))
                            {
                                await MutateWithAuthRetryAsync(
                                    token => listWriter.RemoveShowFromListAsync(traktListId, tmdbId, _config.ClientId, token, cancellationToken),
                                    cancellationToken).ConfigureAwait(false);
                            }
                        }

                        _personalLibraryRepository.DeletePendingAction(action.Id);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex) when (!IsUnauthorizedException(ex))
                    {
                        failures++;
                        AppDiagnosticsLog.Record("TraktSync", $"Pending action replay failed for action {action.Id}: {ex.Message}");
                    }
                }
            }
        }

        // 1.5 Handle locally deleted lists (is_deleted = 1 / PENDING_DELETE)
        var deletedLocalLists = _personalLibraryRepository.ListDeletedCustomLists();
        var locallyDeleted = deletedLocalLists.Where(l => string.Equals(l.SyncStatus, "PENDING_DELETE", StringComparison.OrdinalIgnoreCase) && l.TraktListId.HasValue).ToList();
        if (locallyDeleted.Count > 0)
        {
            foreach (var del in locallyDeleted)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var remoteDeletedSuccessfully = false;
                try
                {
                    var traktListId = del.TraktListId!.Value;
                    await MutateWithAuthRetryAsync(
                        token => listWriter.DeleteCustomListAsync(traktListId, _config.ClientId, token, cancellationToken),
                        cancellationToken).ConfigureAwait(false);
                    remoteDeletedSuccessfully = true;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (TraktClientException tex) when (tex.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    // 404 Not Found means the list is already deleted on Trakt
                    remoteDeletedSuccessfully = true;
                }
                catch (Exception ex) when (!IsUnauthorizedException(ex))
                {
                    failures++;
                    AppDiagnosticsLog.Record("TraktSync", $"Failed to delete remote list {del.TraktListId}: {ex.Message}");
                }

                if (remoteDeletedSuccessfully)
                {
                    _personalLibraryRepository.DeleteCustomListCascade(del.Id);
                }
            }
        }

        return (newlyCreatedTraktListIds, failures, unprotectedMembers);
    }

    // Internal (not private) so the MF1 reconcile-level regression test can drive it directly.
    internal async Task<bool> ReconcileCustomListsAsync(
        string accountId,
        bool userListsSuccess,
        IReadOnlyDictionary<long, bool> listItemsFetchSuccess,
        IReadOnlySet<long> newlyCreatedTraktListIds,
        CancellationToken cancellationToken,
        TraktLocalSnapshot? prebuiltSnapshot = null,
        IReadOnlySet<(long TraktListId, CustomListMediaKind Kind, int TmdbId)>? unprotectedListMembers = null)
    {
        if (_personalLibraryRepository is null)
        {
            return true;
        }

        try
        {
            var now = _timeProvider.GetUtcNow();
            TraktLocalSnapshot? snapshot = prebuiltSnapshot;
            if (snapshot is null && _snapshotBuilder != null)
            {
                snapshot = await _snapshotBuilder.BuildSnapshotAsync(cancellationToken).ConfigureAwait(false);
            }

            // 2. Downstream Lists Reconciliation (Trakt -> Local)
            if (!userListsSuccess)
            {
                System.Diagnostics.Debug.WriteLine("[TraktSyncService] Skipping downstream lists reconciliation: user lists fetch did not succeed.");
                return true;
            }

            var entry = _cacheRepository.Get(accountId, TraktCacheResourceKeys.Lists);
            if (entry?.PayloadJson is null)
            {
                System.Diagnostics.Debug.WriteLine("[TraktSyncService] No lists cache payload found; skipping downstream lists reconciliation.");
                return true;
            }

            IReadOnlyList<TraktCustomList> remoteLists;
            IReadOnlySet<long> rawRemoteTraktIds;
            int rawEntryCount;
            bool payloadIsArray;
            try
            {
                using var doc = JsonDocument.Parse(entry.PayloadJson);
                (remoteLists, rawRemoteTraktIds, rawEntryCount, payloadIsArray) =
                    TraktDataProjections.ParseListsWithRawIds(doc.RootElement.Clone());
            }
            catch (JsonException ex)
            {
                System.Diagnostics.Debug.WriteLine($"[TraktSyncService] Aborting downstream lists reconciliation due to corrupt lists cache: {ex.Message}");
                return false;
            }

            // Audit 2026-12-30 review MF1 (belt-and-braces): a non-array
            // payload, or a non-empty array where NOTHING parses (payload
            // shape changed upstream), must not reach the remotely-deleted
            // sweep below — it would cascade-delete every linked local
            // list in one sync. An empty array is a genuine "no lists".
            if (!payloadIsArray || (rawEntryCount > 0 && remoteLists.Count == 0))
            {
                System.Diagnostics.Debug.WriteLine("[TraktSyncService] Aborting downstream lists reconciliation: lists payload shape unrecognized.");
                return false;
            }

            // MF1: the sweep keys on ids present in the RAW payload,
            // including skipped malformed entries — a blank-name remote
            // list still exists and must not delete its local copy.
            var remoteTraktIds = new HashSet<long>(rawRemoteTraktIds);
            // Preserve lists created earlier in this same sync cycle even if users/me/lists lags momentarily (C1)
            foreach (var createdId in newlyCreatedTraktListIds)
            {
                remoteTraktIds.Add(createdId);
            }

            // Detect remotely deleted lists: local lists with trakt_list_id that no longer exist on Trakt
            var localLinkedLists = _personalLibraryRepository.ListCustomLists()
                .Where(l => l.TraktListId.HasValue && !string.Equals(l.SyncStatus, "PENDING_DELETE", StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (var local in localLinkedLists)
            {
                if (!remoteTraktIds.Contains(local.TraktListId!.Value))
                {
                    _personalLibraryRepository.DeleteCustomListCascade(local.Id);
                }
            }

            // Review MUST-FIX 2: merge persisted unprotected members (from
            // earlier cycles whose protective enqueue failed) into this
            // cycle's prune-skip set, so protection does not depend on the
            // drain having run — or succeeded — in this same cycle.
            // Failure accounting stays in the drain (creation/retry), so a
            // prune-skip here does not double-count.
            var persistedUnprotected = LoadPersistedUnprotectedListMembers();
            var effectiveUnprotected =
                new HashSet<(long TraktListId, CustomListMediaKind Kind, int TmdbId)>(persistedUnprotected);
            if (unprotectedListMembers is not null)
            {
                effectiveUnprotected.UnionWith(unprotectedListMembers);
            }
            var resolvedPersistedUnprotected =
                new HashSet<(long TraktListId, CustomListMediaKind Kind, int TmdbId)>();

            foreach (var remoteList in remoteLists)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var localListId = _personalLibraryRepository.UpsertTraktCustomList(
                    remoteList.Name, remoteList.TraktId, remoteList.Slug, now);

                var pendingActionsForList = _personalLibraryRepository.ListPendingActions(localListId);
                var survivingRemoveKeys = pendingActionsForList
                    .Where(a => a.MediaKind.HasValue && a.TmdbId.HasValue && string.Equals(a.ActionType, "REMOVE", StringComparison.OrdinalIgnoreCase))
                    .Select(a => (a.MediaKind!.Value, a.TmdbId!.Value))
                    .ToHashSet();

                var listItemsSuccess = listItemsFetchSuccess.TryGetValue(remoteList.TraktId, out var s) && s;
                var remoteItems = GetListItems(remoteList.TraktId, accountId);
                var remoteMediaKeys = new HashSet<(CustomListMediaKind Kind, int TmdbId)>();

                foreach (var item in remoteItems)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var type = item.Type?.ToLowerInvariant();
                    if (type != "movie" && type != "show") continue;

                    var kind = type == "movie" ? CustomListMediaKind.Movie : CustomListMediaKind.Show;

                    // Extract TMDB ID from raw element
                    int? tmdbId = null;
                    if (item.RawElement.ValueKind == JsonValueKind.Object &&
                        item.RawElement.TryGetProperty(type!, out var mediaObj) &&
                        mediaObj.ValueKind == JsonValueKind.Object &&
                        mediaObj.TryGetProperty("ids", out var idsObj) &&
                        idsObj.ValueKind == JsonValueKind.Object &&
                        idsObj.TryGetProperty("tmdb", out var tmdbProp) &&
                        tmdbProp.ValueKind == JsonValueKind.Number &&
                        tmdbProp.TryGetInt32(out var parsedTmdb) &&
                        parsedTmdb > 0)
                    {
                        tmdbId = parsedTmdb;
                    }

                    if (tmdbId.HasValue && tmdbId.Value > 0)
                    {
                        remoteMediaKeys.Add((kind, tmdbId.Value));
                        if (survivingRemoveKeys.Contains((kind, tmdbId.Value))) continue;

                        var localId = FindLocalMediaId(snapshot, kind, tmdbId.Value);
                        if (localId > 0)
                        {
                            _personalLibraryRepository.UpsertLocalMediaInCustomList(
                                localListId, kind, localId, tmdbId.Value, now);
                        }
                        else
                        {
                            // D-B6: pulled FROM Trakt — do not queue a pending ADD back.
                            _personalLibraryRepository.AddCloudMediaToCustomList(
                                localListId, kind, tmdbId.Value, now, item.Title, item.Year,
                                recordPending: false);
                        }
                    }
                }

                // Safe Item Pruning: Only prune if list items were successfully fetched this cycle!
                if (listItemsSuccess)
                {
                    var localMembers = _personalLibraryRepository.ListLocalMembersWithTmdb(localListId);
                    var pendingKeys = pendingActionsForList
                        .Where(a => a.MediaKind.HasValue && a.TmdbId.HasValue)
                        .Select(a => (a.MediaKind!.Value, a.TmdbId!.Value))
                        .ToHashSet();

                    foreach (var member in localMembers)
                    {
                        if (pendingKeys.Contains((member.Kind, member.TmdbId))) continue;

                        // B-H1 + review MUST-FIX 2: member whose protective
                        // pending ADD could not be enqueued (this cycle or
                        // an earlier persisted one) — never prune it as
                        // remotely absent.
                        if (effectiveUnprotected.Contains(
                                (remoteList.TraktId, member.Kind, member.TmdbId))) continue;

                        if (!remoteMediaKeys.Contains((member.Kind, member.TmdbId)))
                        {
                            _personalLibraryRepository.RemoveMemberByTmdbDirect(localListId, member.Kind, member.TmdbId);
                        }
                    }
                }

                // Persisted protection is definitively unnecessary once the
                // member is remotely present (fresh fetch only) or a pending
                // ADD row exists to carry the protection itself.
                foreach (var persistedEntry in persistedUnprotected)
                {
                    if (persistedEntry.TraktListId != remoteList.TraktId) continue;
                    var remotelyPresent = listItemsSuccess &&
                        remoteMediaKeys.Contains((persistedEntry.Kind, persistedEntry.TmdbId));
                    var pendingAddExists = pendingActionsForList.Any(a =>
                        a.MediaKind == persistedEntry.Kind && a.TmdbId == persistedEntry.TmdbId &&
                        string.Equals(a.ActionType, "ADD", StringComparison.OrdinalIgnoreCase));
                    if (remotelyPresent || pendingAddExists)
                    {
                        resolvedPersistedUnprotected.Add(persistedEntry);
                    }
                }

                _personalLibraryRepository.SetListLastSynced(localListId, now);
            }

            if (resolvedPersistedUnprotected.Count > 0)
            {
                var remaining = LoadPersistedUnprotectedListMembers();
                remaining.ExceptWith(resolvedPersistedUnprotected);
                SavePersistedUnprotectedListMembers(remaining);
            }

            _personalLibraryRepository.DeduplicateCustomListMembers();
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (!IsUnauthorizedException(ex))
        {
            System.Diagnostics.Debug.WriteLine($"[TraktSyncService] Custom lists reconciliation failed: {ex.Message}");
            return false;
        }
    }

    private const string PendingFavoriteActionsSettingsKey = "trakt_pending_favorite_actions";
    private const string LimitBlockedFavoritesSettingsKey = "trakt_favorites_limit_blocked";
    private readonly object _pendingFavoritesLock = new();
    private int _favoriteSlotFreedSinceSync;

    private sealed record TraktLimitBlockedFavorite(string MediaKind, int TmdbId);

    /// <summary>
    /// Audit 2026-12-26 C-M2: an unparseable settings JSON must never be silently
    /// treated as empty, because the next save would overwrite every queued item
    /// permanently. Quarantine the raw value under a backup key first; the
    /// caller still gets an empty list so sync can proceed.
    /// Audit 2026-12-27 S12: capped at two slots — the first corrupt payload
    /// under {key}_corrupt_backup and the most recent different one under
    /// {key}_corrupt_backup_latest (overwritten). The previous timestamped-key
    /// scheme minted a new settings row + log line on every load once the
    /// primary slot held a different payload, growing without bound. These
    /// are diagnostics evidence, not user data, so two slots suffice.
    /// </summary>
    private void QuarantineCorruptSettingsJson(string key, string raw)
    {
        if (_settingsRepository is null) return;
        try
        {
            var backupKey = key + "_corrupt_backup";
            var existingBackup = _settingsRepository.Get(backupKey);
            if (string.Equals(existingBackup, raw, StringComparison.Ordinal)) return;
            if (!string.IsNullOrWhiteSpace(existingBackup))
            {
                backupKey = key + "_corrupt_backup_latest";
                if (string.Equals(_settingsRepository.Get(backupKey), raw, StringComparison.Ordinal)) return;
            }
            _settingsRepository.Set(backupKey, raw, _timeProvider.GetUtcNow());
            AppDiagnosticsLog.Record("TraktFavorites",
                $"Corrupt JSON in settings key '{key}' quarantined to '{backupKey}'; queued items in it were not applied.");
        }
        catch
        {
            // Quarantine is best-effort; never fault sync over diagnostics storage.
        }
    }

    private List<TraktLimitBlockedFavorite> LoadLimitBlockedFavorites()
    {
        lock (_pendingFavoritesLock)
        {
            var raw = _settingsRepository?.Get(LimitBlockedFavoritesSettingsKey);
            if (string.IsNullOrWhiteSpace(raw)) return new List<TraktLimitBlockedFavorite>();
            try
            {
                return JsonSerializer.Deserialize<List<TraktLimitBlockedFavorite>>(raw) ?? new List<TraktLimitBlockedFavorite>();
            }
            catch
            {
                QuarantineCorruptSettingsJson(LimitBlockedFavoritesSettingsKey, raw);
                return new List<TraktLimitBlockedFavorite>();
            }
        }
    }

    private void SaveLimitBlockedFavorites(List<TraktLimitBlockedFavorite> items)
    {
        lock (_pendingFavoritesLock)
        {
            if (items.Count == 0)
            {
                _settingsRepository?.Delete(LimitBlockedFavoritesSettingsKey);
                return;
            }
            var json = JsonSerializer.Serialize(items);
            _settingsRepository?.Set(LimitBlockedFavoritesSettingsKey, json, _timeProvider.GetUtcNow());
        }
    }

    private void AddLimitBlockedFavorites(IEnumerable<(string MediaKind, int TmdbId)> items)
    {
        if (items == null) return;
        lock (_pendingFavoritesLock)
        {
            var blocked = LoadLimitBlockedFavorites();
            var existing = blocked.Select(b => (b.MediaKind.Trim().ToUpperInvariant(), b.TmdbId)).ToHashSet();
            var changed = false;
            foreach (var item in items)
            {
                if (item.TmdbId <= 0) continue;
                var key = (item.MediaKind.Trim().ToUpperInvariant(), item.TmdbId);
                if (existing.Add(key))
                {
                    blocked.Add(new TraktLimitBlockedFavorite(key.Item1, key.Item2));
                    changed = true;
                }
            }
            if (changed) SaveLimitBlockedFavorites(blocked);
        }
    }

    private bool RemoveLimitBlockedFavorites(IEnumerable<(string MediaKind, int TmdbId)> items)
    {
        if (items == null) return false;
        lock (_pendingFavoritesLock)
        {
            var blocked = LoadLimitBlockedFavorites();
            if (blocked.Count == 0) return false;
            var keys = items.Select(i => (i.MediaKind.Trim().ToUpperInvariant(), i.TmdbId)).ToHashSet();
            var removed = blocked.RemoveAll(b => keys.Contains((b.MediaKind.Trim().ToUpperInvariant(), b.TmdbId)));
            if (removed > 0) SaveLimitBlockedFavorites(blocked);
            return blocked.Count == 0;
        }
    }

    private void ClearLimitBlockedFavorites()
    {
        lock (_pendingFavoritesLock)
        {
            _settingsRepository?.Delete(LimitBlockedFavoritesSettingsKey);
        }
    }

    private void RemoveDrainedFavoriteActions(IReadOnlyList<TraktPendingFavoriteAction> drained)
    {
        if (drained == null || drained.Count == 0) return;
        lock (_pendingFavoritesLock)
        {
            var actions = LoadPendingFavoriteActions();
            if (actions.Count == 0) return;
            var drainedKeys = drained
                .Select(d => (d.MediaKind.Trim().ToUpperInvariant(), d.TmdbId, d.Action.Trim().ToUpperInvariant(), d.CreatedAt))
                .ToHashSet();
            actions.RemoveAll(a => drainedKeys.Contains((
                a.MediaKind.Trim().ToUpperInvariant(),
                a.TmdbId,
                a.Action.Trim().ToUpperInvariant(),
                a.CreatedAt)));
            SavePendingFavoriteActions(actions);
        }
    }

    private List<TraktPendingFavoriteAction> LoadPendingFavoriteActions()
    {
        lock (_pendingFavoritesLock)
        {
            var raw = _settingsRepository?.Get(PendingFavoriteActionsSettingsKey);
            if (string.IsNullOrWhiteSpace(raw)) return new List<TraktPendingFavoriteAction>();
            try
            {
                var loaded = JsonSerializer.Deserialize<List<TraktPendingFavoriteAction>>(raw)
                             ?? new List<TraktPendingFavoriteAction>();
                // Corrupt entries (null item/kind/action) must not NRE later on
                // Trim(); normalize them so strict drain validation quarantines them.
                return loaded
                    .Where(a => a is not null)
                    .Select(a => a with { MediaKind = a.MediaKind ?? string.Empty, Action = a.Action ?? string.Empty })
                    .ToList();
            }
            catch
            {
                QuarantineCorruptSettingsJson(PendingFavoriteActionsSettingsKey, raw);
                return new List<TraktPendingFavoriteAction>();
            }
        }
    }

    private void SavePendingFavoriteActions(List<TraktPendingFavoriteAction> actions)
    {
        lock (_pendingFavoritesLock)
        {
            var json = JsonSerializer.Serialize(actions);
            _settingsRepository?.Set(PendingFavoriteActionsSettingsKey, json, _timeProvider.GetUtcNow());
        }
    }

    private void EnqueuePendingFavoriteActionsBatch(IReadOnlyList<(string MediaKind, int TmdbId, string Action)> batch)
    {
        if (batch == null || batch.Count == 0) return;
        lock (_pendingFavoritesLock)
        {
            var actions = LoadPendingFavoriteActions();
            var batchKeys = new HashSet<(string Kind, int TmdbId)>();
            foreach (var item in batch)
            {
                if (item.TmdbId <= 0) continue;
                batchKeys.Add((item.MediaKind.Trim().ToUpperInvariant(), item.TmdbId));
            }
            actions.RemoveAll(a => batchKeys.Contains((a.MediaKind.Trim().ToUpperInvariant(), a.TmdbId)));
            var now = _timeProvider.GetUtcNow();
            foreach (var item in batch)
            {
                if (item.TmdbId <= 0) continue;
                actions.Add(new TraktPendingFavoriteAction(item.MediaKind.Trim().ToUpperInvariant(), item.TmdbId, item.Action.Trim().ToUpperInvariant(), now));
            }
            SavePendingFavoriteActions(actions);
        }
    }

    private void RemovePendingFavoriteActionsBatch(IReadOnlyList<(string MediaKind, int TmdbId)> items)
    {
        if (items == null || items.Count == 0) return;
        lock (_pendingFavoritesLock)
        {
            var actions = LoadPendingFavoriteActions();
            var keys = items.Select(i => (i.MediaKind.Trim().ToUpperInvariant(), i.TmdbId)).ToHashSet();
            actions.RemoveAll(a => keys.Contains((a.MediaKind.Trim().ToUpperInvariant(), a.TmdbId)));
            SavePendingFavoriteActions(actions);
        }
    }

    /// <summary>
    /// Removes this push's own pending favorite entry after it lands (or is
    /// limit-blocked): the exact click-time entry when its identity is
    /// known; otherwise (unregistered push that queued upfront, or identity
    /// lookup failed) the entry matching this action only when no
    /// registration is live for the key — a live registration means the
    /// entry may be a newer click's and must survive for its push/drain
    /// (M2/R1). <paramref name="hasOtherRegistration"/> is retained for
    /// call-site clarity; the live check at cleanup time supersedes it.
    /// </summary>
    private void RemoveOwnPendingFavoriteAction(
        PendingRegistration? registration, bool hasOtherRegistration,
        string mediaKind, int tmdbInt, string action)
    {
        if (registration?.FavoriteCreatedAt is DateTimeOffset createdAt)
        {
            // Replace-per-key: while a newer registration is live the sole
            // pending entry is that click's, and a same-tick CreatedAt with
            // the same action would make the exact tuple match it. Leave it
            // for the newer push/drain.
            if (!HasLiveRegistration(FavoriteRegistrationKey(mediaKind, tmdbInt)))
            {
                RemoveDrainedFavoriteActions(new[]
                {
                    new TraktPendingFavoriteAction(mediaKind, tmdbInt, action, createdAt),
                });
            }
            return;
        }

        if (HasLiveRegistration(FavoriteRegistrationKey(mediaKind, tmdbInt)))
        {
            return;
        }

        lock (_pendingFavoritesLock)
        {
            var actions = LoadPendingFavoriteActions();
            var removed = actions.RemoveAll(a =>
                string.Equals(a.MediaKind.Trim(), mediaKind, StringComparison.OrdinalIgnoreCase)
                && a.TmdbId == tmdbInt
                && string.Equals(a.Action.Trim(), action, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                SavePendingFavoriteActions(actions);
            }
        }
    }

    private void EnqueuePendingFavoriteAction(string mediaKind, int tmdbId, string action)
    {
        EnqueuePendingFavoriteActionsBatch(new[] { (mediaKind, tmdbId, action) });
    }

    /// <inheritdoc />
    public async Task<bool> PushMovieFavoriteAsync(long tmdbId, bool isFavorite, CancellationToken ct = default)
    {
        if (!IsValidTmdbId(tmdbId)) return false;
        var tmdbInt = (int)tmdbId;
        var auth = _authService.GetAuthState();
        if (!HasLinkedTraktAccount(auth)) return false;
        var action = isFavorite ? "ADD" : "REMOVE";

        // Click-time registration (M2/R1): as in the watchlist pushes — a
        // matched registration already queued the action, an unmatched push
        // is the newest intent and queues its own, and a registration
        // overtaken by a newer click skips instead of landing after it.
        var (registration, hasOtherRegistration, supersededByNewer) = ConsumePendingRegistration(
            FavoriteRegistrationKey("MOVIE", tmdbInt), action);
        if (supersededByNewer)
        {
            return true;
        }
        if (registration is null)
        {
            // Upfront queueing protects from pruning race while waiting on gate
            EnqueuePendingFavoriteAction("MOVIE", tmdbInt, action);
            if (!isFavorite)
            {
                RemoveLimitBlockedFavorites(new[] { ("MOVIE", tmdbInt) });
            }
        }

        if (!auth.IsConnected || auth.RequiresReconnect)
        {
            return false;
        }

        var boundGen = Interlocked.Read(ref _generation);
        var boundAccountId = _currentAccountId ?? auth.AccountId;

        return await ExecuteGatedPushAsync(
            boundGen,
            boundAccountId,
            async opToken =>
            {
                if (!isFavorite && LoadLimitBlockedFavorites().Count == 0 && _syncState.FavoritesLimitReached)
                {
                    UpdateState(favoritesLimitReached: false);
                }

                var result = isFavorite
                    ? await MutateWithAuthRetryAsync(token => _dataClient.AddFavoriteAsync(tmdbId, TraktMediaKind.Movie, token, _config.ClientId, opToken), opToken).ConfigureAwait(false)
                    : await MutateWithAuthRetryAsync(token => _dataClient.RemoveFavoriteAsync(tmdbId, TraktMediaKind.Movie, token, _config.ClientId, opToken), opToken).ConfigureAwait(false);

                if (!result.Success)
                {
                    if (result.IsAccountLimitExceeded && isFavorite && Interlocked.Read(ref _generation) == boundGen)
                    {
                        AddLimitBlockedFavorites(new[] { ("MOVIE", tmdbInt) });
                        RemoveOwnPendingFavoriteAction(registration, hasOtherRegistration, "MOVIE", tmdbInt, action);
                        UpdateState(favoritesLimitReached: true);
                        AppDiagnosticsLog.Record("TraktFavorites", $"PushMovieFavoriteAsync hit Trakt account limit (HTTP 420) for tmdb={tmdbId}; saved locally only.");
                        return false;
                    }

                    AppDiagnosticsLog.Record("TraktFavorites", $"PushMovieFavoriteAsync write failed: {result.Error}");
                    return false;
                }

                return true;
            },
            onSuccess: () =>
            {
                RemoveOwnPendingFavoriteAction(registration, hasOtherRegistration, "MOVIE", tmdbInt, action);
                if (!isFavorite && LoadLimitBlockedFavorites().Count > 0)
                {
                    Interlocked.Exchange(ref _favoriteSlotFreedSinceSync, 1);
                }
                if (isFavorite && RemoveLimitBlockedFavorites(new[] { ("MOVIE", tmdbInt) }))
                {
                    UpdateState(favoritesLimitReached: false);
                }
            },
            onError: ex => AppDiagnosticsLog.Record("TraktFavorites", $"PushMovieFavoriteAsync error, enqueued offline: {ex.Message}"),
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> PushShowFavoriteAsync(long tmdbId, bool isFavorite, CancellationToken ct = default)
    {
        if (!IsValidTmdbId(tmdbId)) return false;
        var tmdbInt = (int)tmdbId;
        var auth = _authService.GetAuthState();
        if (!HasLinkedTraktAccount(auth)) return false;
        var action = isFavorite ? "ADD" : "REMOVE";

        // Click-time registration (M2/R1): as in the watchlist pushes — a
        // matched registration already queued the action, an unmatched push
        // is the newest intent and queues its own, and a registration
        // overtaken by a newer click skips instead of landing after it.
        var (registration, hasOtherRegistration, supersededByNewer) = ConsumePendingRegistration(
            FavoriteRegistrationKey("SHOW", tmdbInt), action);
        if (supersededByNewer)
        {
            return true;
        }
        if (registration is null)
        {
            // Upfront queueing protects from pruning race while waiting on gate
            EnqueuePendingFavoriteAction("SHOW", tmdbInt, action);
            if (!isFavorite)
            {
                RemoveLimitBlockedFavorites(new[] { ("SHOW", tmdbInt) });
            }
        }

        if (!auth.IsConnected || auth.RequiresReconnect)
        {
            return false;
        }

        var boundGen = Interlocked.Read(ref _generation);
        var boundAccountId = _currentAccountId ?? auth.AccountId;

        return await ExecuteGatedPushAsync(
            boundGen,
            boundAccountId,
            async opToken =>
            {
                if (!isFavorite && LoadLimitBlockedFavorites().Count == 0 && _syncState.FavoritesLimitReached)
                {
                    UpdateState(favoritesLimitReached: false);
                }

                var result = isFavorite
                    ? await MutateWithAuthRetryAsync(token => _dataClient.AddFavoriteAsync(tmdbId, TraktMediaKind.Show, token, _config.ClientId, opToken), opToken).ConfigureAwait(false)
                    : await MutateWithAuthRetryAsync(token => _dataClient.RemoveFavoriteAsync(tmdbId, TraktMediaKind.Show, token, _config.ClientId, opToken), opToken).ConfigureAwait(false);

                if (!result.Success)
                {
                    if (result.IsAccountLimitExceeded && isFavorite && Interlocked.Read(ref _generation) == boundGen)
                    {
                        AddLimitBlockedFavorites(new[] { ("SHOW", tmdbInt) });
                        RemoveOwnPendingFavoriteAction(registration, hasOtherRegistration, "SHOW", tmdbInt, action);
                        UpdateState(favoritesLimitReached: true);
                        AppDiagnosticsLog.Record("TraktFavorites", $"PushShowFavoriteAsync hit Trakt account limit (HTTP 420) for tmdb={tmdbId}; saved locally only.");
                        return false;
                    }

                    AppDiagnosticsLog.Record("TraktFavorites", $"PushShowFavoriteAsync write failed: {result.Error}");
                    return false;
                }

                return true;
            },
            onSuccess: () =>
            {
                RemoveOwnPendingFavoriteAction(registration, hasOtherRegistration, "SHOW", tmdbInt, action);
                if (!isFavorite && LoadLimitBlockedFavorites().Count > 0)
                {
                    Interlocked.Exchange(ref _favoriteSlotFreedSinceSync, 1);
                }
                if (isFavorite && RemoveLimitBlockedFavorites(new[] { ("SHOW", tmdbInt) }))
                {
                    UpdateState(favoritesLimitReached: false);
                }
            },
            onError: ex => AppDiagnosticsLog.Record("TraktFavorites", $"PushShowFavoriteAsync error, enqueued offline: {ex.Message}"),
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> PushCustomListItemAsync(int localListId, TraktMediaKind kind, long tmdbId, bool isAdd, CancellationToken ct = default)
    {
        if (localListId <= 0 || !IsValidTmdbId(tmdbId)) return false;
        var tmdbInt = (int)tmdbId;
        var auth = _authService.GetAuthState();
        if (!HasLinkedTraktAccount(auth)) return false;

        if (_personalLibraryRepository == null) return false;
        var localList = _personalLibraryRepository.ListCustomLists().FirstOrDefault(l => l.Id == localListId);
        if (localList == null || !localList.TraktListId.HasValue || localList.TraktListId.Value <= 0) return false;
        var traktListId = localList.TraktListId.Value;

        if (_dataClient is not ITraktListWriter listWriter) return false;

        var actionType = isAdd ? "ADD" : "REMOVE";
        var mediaKind = kind == TraktMediaKind.Show ? CustomListMediaKind.Show : CustomListMediaKind.Movie;

        if (!auth.IsConnected || auth.RequiresReconnect)
        {
            return false;
        }

        var boundGen = Interlocked.Read(ref _generation);
        var boundAccountId = _currentAccountId ?? auth.AccountId;

        return await ExecuteGatedPushAsync(
            boundGen,
            boundAccountId,
            async opToken =>
            {
                if (kind == TraktMediaKind.Movie)
                {
                    if (isAdd)
                    {
                        await MutateWithAuthRetryAsync(token => listWriter.AddMovieToListAsync(traktListId, tmdbId, _config.ClientId, token, opToken), opToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await MutateWithAuthRetryAsync(token => listWriter.RemoveMovieFromListAsync(traktListId, tmdbId, _config.ClientId, token, opToken), opToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    if (isAdd)
                    {
                        await MutateWithAuthRetryAsync(token => listWriter.AddShowToListAsync(traktListId, tmdbId, _config.ClientId, token, opToken), opToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await MutateWithAuthRetryAsync(token => listWriter.RemoveShowFromListAsync(traktListId, tmdbId, _config.ClientId, token, opToken), opToken).ConfigureAwait(false);
                    }
                }

                return true;
            },
            onSuccess: () =>
            {
                var pending = _personalLibraryRepository.ListPendingActions(localListId);
                foreach (var p in pending)
                {
                    if (p.MediaKind == mediaKind && p.TmdbId == tmdbInt && string.Equals(p.ActionType, actionType, StringComparison.OrdinalIgnoreCase))
                    {
                        _personalLibraryRepository.DeletePendingAction(p.Id);
                    }
                }
            },
            onError: ex => AppDiagnosticsLog.Record("TraktCustomLists", $"PushCustomListItemAsync failed, queued for next sync: {ex.Message}"),
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> PushBatchFavoritesAsync(IReadOnlyList<long> movieTmdbIds, IReadOnlyList<long> showTmdbIds, bool isFavorite, CancellationToken ct = default)
    {
        var movies = movieTmdbIds?.Where(IsValidTmdbId).Distinct().ToList() ?? [];
        var shows = showTmdbIds?.Where(IsValidTmdbId).Distinct().ToList() ?? [];
        if (movies.Count == 0 && shows.Count == 0) return false;

        var auth = _authService.GetAuthState();
        if (!HasLinkedTraktAccount(auth)) return false;
        var action = isFavorite ? "ADD" : "REMOVE";

        var batch = new List<(string MediaKind, int TmdbId, string Action)>(movies.Count + shows.Count);
        var keys = new List<(string MediaKind, int TmdbId)>(movies.Count + shows.Count);
        foreach (var m in movies) { batch.Add(("MOVIE", (int)m, action)); keys.Add(("MOVIE", (int)m)); }
        foreach (var s in shows) { batch.Add(("SHOW", (int)s, action)); keys.Add(("SHOW", (int)s)); }

        // Click-time registration (audit 2026-12-28 Library H2/R1): the
        // batch caller registered every item at click time. An item whose
        // registration was overtaken by a newer click (context menu / TV
        // details / another batch) is superseded: it is neither re-enqueued
        // (the replace-per-key queue would overwrite the newer click's
        // pending action) nor sent in this batch (it would land after the
        // newer action and resurrect it). Only active items with no
        // registration (registration failed) get the upfront queueing that
        // protects from the pruning race while waiting on the gate.
        var registrations = new Dictionary<(string MediaKind, int TmdbId), (PendingRegistration? Registration, bool HasOther, bool SupersededByNewer)>();
        foreach (var key in keys)
        {
            registrations[key] = ConsumePendingRegistration(
                FavoriteRegistrationKey(key.MediaKind, key.TmdbId), action,
                unmatchedIsNewest: false);
        }
        var activeKeys = keys
            .Where(key => !registrations[key].SupersededByNewer)
            .ToList();
        if (activeKeys.Count == 0)
        {
            // Every item was overtaken by a newer click whose pending
            // action/push carries the final state.
            return true;
        }
        var activeMovies = activeKeys
            .Where(key => key.MediaKind == "MOVIE")
            .Select(key => (long)key.TmdbId)
            .ToList();
        var activeShows = activeKeys
            .Where(key => key.MediaKind == "SHOW")
            .Select(key => (long)key.TmdbId)
            .ToList();
        var unregisteredBatch = batch
            .Where(item => registrations[(item.MediaKind, item.TmdbId)] is (null, _, false))
            .ToList();
        EnqueuePendingFavoriteActionsBatch(unregisteredBatch);
        if (!isFavorite)
        {
            RemoveLimitBlockedFavorites(unregisteredBatch
                .Select(item => (item.MediaKind, item.TmdbId)).ToList());
        }

        if (!auth.IsConnected || auth.RequiresReconnect)
        {
            return false;
        }

        var boundGen = Interlocked.Read(ref _generation);
        var boundAccountId = _currentAccountId ?? auth.AccountId;

        return await ExecuteGatedPushAsync(
            boundGen,
            boundAccountId,
            async opToken =>
            {
                if (!isFavorite && LoadLimitBlockedFavorites().Count == 0 && _syncState.FavoritesLimitReached)
                {
                    UpdateState(favoritesLimitReached: false);
                }
                var result = isFavorite
                    ? await MutateWithAuthRetryAsync(token => _dataClient.AddFavoritesBatchAsync(activeMovies, activeShows, token, _config.ClientId, opToken), opToken).ConfigureAwait(false)
                    : await MutateWithAuthRetryAsync(token => _dataClient.RemoveFavoritesBatchAsync(activeMovies, activeShows, token, _config.ClientId, opToken), opToken).ConfigureAwait(false);

                if (!result.Success)
                {
                    if (result.IsAccountLimitExceeded && isFavorite && Interlocked.Read(ref _generation) == boundGen)
                    {
                        var blockedMovies = (result.UnprocessedMovieTmdbIds ?? activeMovies).Where(IsValidTmdbId);
                        var blockedShows = (result.UnprocessedShowTmdbIds ?? activeShows).Where(IsValidTmdbId);
                        var blockedItems = blockedMovies.Select(id => ("MOVIE", (int)id))
                            .Concat(blockedShows.Select(id => ("SHOW", (int)id)))
                            .ToList();
                        // Only this click's own pending entries are retired;
                        // a newer click's entry must survive (Library H2),
                        // and it must not be marked limit-blocked either —
                        // the newer click may be a REMOVE.
                        AddLimitBlockedFavorites(blockedItems
                            .Where(item => !registrations.TryGetValue(item, out var reg) || !reg.HasOther)
                            .ToList());
                        foreach (var item in blockedItems)
                        {
                            if (registrations.TryGetValue(item, out var reg))
                            {
                                RemoveOwnPendingFavoriteAction(
                                    reg.Registration, reg.HasOther, item.Item1, item.Item2, action);
                            }
                        }
                        UpdateState(favoritesLimitReached: true);
                        AppDiagnosticsLog.Record("TraktFavorites", $"PushBatchFavoritesAsync hit Trakt account limit (HTTP 420); {blockedItems.Count} item(s) saved locally only.");
                        return false;
                    }

                    AppDiagnosticsLog.Record("TraktFavorites", $"PushBatchFavoritesAsync failed: {result.Error}");
                    return false;
                }

                return true;
            },
            onSuccess: () =>
            {
                // Delete only this click's own pending entries; a newer
                // click's entry survives for its own push/drain (Library H2).
                foreach (var key in activeKeys)
                {
                    var reg = registrations[key];
                    RemoveOwnPendingFavoriteAction(
                        reg.Registration, reg.HasOther, key.MediaKind, key.TmdbId, action);
                }
                if (!isFavorite && LoadLimitBlockedFavorites().Count > 0)
                {
                    Interlocked.Exchange(ref _favoriteSlotFreedSinceSync, 1);
                }
                if (isFavorite && RemoveLimitBlockedFavorites(activeKeys))
                {
                    UpdateState(favoritesLimitReached: false);
                }
            },
            onError: ex => AppDiagnosticsLog.Record("TraktFavorites", $"PushBatchFavoritesAsync error: {ex.Message}"),
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> PushBatchWatchlistAsync(IReadOnlyList<long> movieTmdbIds, IReadOnlyList<long> showTmdbIds, bool isWatchlisted, CancellationToken ct = default)
    {
        var movies = movieTmdbIds?.Where(IsValidTmdbId).Distinct().ToList() ?? [];
        var shows = showTmdbIds?.Where(IsValidTmdbId).Distinct().ToList() ?? [];
        if (movies.Count == 0 && shows.Count == 0) return false;

        var auth = _authService.GetAuthState();
        if (!HasLinkedTraktAccount(auth)) return false;
        var action = isWatchlisted ? "ADD" : "REMOVE";

        var now = _timeProvider.GetUtcNow();
        var batch = new List<(string MediaKind, int TmdbId, string Action)>(movies.Count + shows.Count);
        var keys = new List<(string MediaKind, int TmdbId)>(movies.Count + shows.Count);
        foreach (var m in movies) { batch.Add(("MOVIE", (int)m, action)); keys.Add(("MOVIE", (int)m)); }
        foreach (var s in shows) { batch.Add(("SHOW", (int)s, action)); keys.Add(("SHOW", (int)s)); }

        // Click-time registration (audit 2026-12-28 Library H2/R1): as in
        // PushBatchFavoritesAsync, an item overtaken by a newer click is
        // superseded — neither re-enqueued (replace-per-key would overwrite
        // the newer row) nor sent in this batch. Only active unregistered
        // items get the upfront queueing that protects from the pruning
        // race while waiting on the gate.
        var registrations = new Dictionary<(string MediaKind, int TmdbId), (PendingRegistration? Registration, bool HasOther, bool SupersededByNewer)>();
        foreach (var key in keys)
        {
            registrations[key] = ConsumePendingRegistration(
                WatchlistRegistrationKey(key.MediaKind, key.TmdbId), action,
                unmatchedIsNewest: false);
        }
        var activeKeys = keys
            .Where(key => !registrations[key].SupersededByNewer)
            .ToList();
        if (activeKeys.Count == 0)
        {
            return true;
        }
        var activeMovies = activeKeys
            .Where(key => key.MediaKind == "MOVIE")
            .Select(key => (long)key.TmdbId)
            .ToList();
        var activeShows = activeKeys
            .Where(key => key.MediaKind == "SHOW")
            .Select(key => (long)key.TmdbId)
            .ToList();
        _personalLibraryRepository?.EnqueueTraktPendingWatchlistBatch(
            batch.Where(item => registrations[(item.MediaKind, item.TmdbId)] is (null, _, false)).ToList(),
            now);

        if (!auth.IsConnected || auth.RequiresReconnect)
        {
            return false;
        }

        var boundGen = Interlocked.Read(ref _generation);
        var boundAccountId = _currentAccountId ?? auth.AccountId;

        return await ExecuteGatedPushAsync(
            boundGen,
            boundAccountId,
            async opToken =>
            {
                var result = isWatchlisted
                    ? await MutateWithAuthRetryAsync(token => _dataClient.AddWatchlistBatchAsync(activeMovies, activeShows, token, _config.ClientId, opToken), opToken).ConfigureAwait(false)
                    : await MutateWithAuthRetryAsync(token => _dataClient.RemoveWatchlistBatchAsync(activeMovies, activeShows, token, _config.ClientId, opToken), opToken).ConfigureAwait(false);

                if (!result.Success)
                {
                    AppDiagnosticsLog.Record("TraktWatchlist", $"PushBatchWatchlistAsync failed: {result.Error}");
                    return false;
                }

                return true;
            },
            onSuccess: () =>
            {
                // Delete only this click's own rows; a newer click's row
                // survives for its own push/drain (Library H2).
                foreach (var key in activeKeys)
                {
                    var reg = registrations[key];
                    if (reg.Registration?.RowId is int rowId)
                    {
                        _personalLibraryRepository?.DeleteTraktPendingWatchlist(rowId);
                    }
                    else
                    {
                        DeleteOwnPendingWatchlistRow(key.MediaKind, key.TmdbId, action);
                    }
                }
            },
            onError: ex => AppDiagnosticsLog.Record("TraktWatchlist", $"PushBatchWatchlistAsync error: {ex.Message}"),
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> PushBatchCustomListItemsAsync(int localListId, IReadOnlyList<long> movieTmdbIds, IReadOnlyList<long> showTmdbIds, bool isAdd, CancellationToken ct = default)
    {
        if (localListId <= 0) return false;
        var movies = movieTmdbIds?.Where(IsValidTmdbId).Distinct().ToList() ?? [];
        var shows = showTmdbIds?.Where(IsValidTmdbId).Distinct().ToList() ?? [];
        if (movies.Count == 0 && shows.Count == 0) return false;

        var auth = _authService.GetAuthState();
        if (!HasLinkedTraktAccount(auth)) return false;

        if (_personalLibraryRepository == null) return false;
        var localList = _personalLibraryRepository.ListCustomLists().FirstOrDefault(l => l.Id == localListId);
        if (localList == null || !localList.TraktListId.HasValue || localList.TraktListId.Value <= 0) return false;
        var traktListId = localList.TraktListId.Value;

        if (_dataClient is not ITraktListWriter listWriter) return false;

        var actionType = isAdd ? "ADD" : "REMOVE";

        if (!auth.IsConnected || auth.RequiresReconnect)
        {
            return false;
        }

        var boundGen = Interlocked.Read(ref _generation);
        var boundAccountId = _currentAccountId ?? auth.AccountId;

        return await ExecuteGatedPushAsync(
            boundGen,
            boundAccountId,
            async opToken =>
            {
                if (isAdd)
                {
                    // not_found items never landed: fail so onSuccess does not
                    // delete their pending actions as if the batch succeeded.
                    ThrowIfWriteNotFound(await MutateWithAuthRetryAsync(token => listWriter.AddItemsToListAsync(traktListId, movies, shows, _config.ClientId, token, opToken), opToken).ConfigureAwait(false));
                }
                else
                {
                    await MutateWithAuthRetryAsync(token => listWriter.RemoveItemsFromListAsync(traktListId, movies, shows, _config.ClientId, token, opToken), opToken).ConfigureAwait(false);
                }

                return true;
            },
            onSuccess: () =>
            {
                var pending = _personalLibraryRepository.ListPendingActions(localListId);
                var movieSet = movies.Select(id => (int)id).ToHashSet();
                var showSet = shows.Select(id => (int)id).ToHashSet();

                foreach (var p in pending)
                {
                    if (!string.Equals(p.ActionType, actionType, StringComparison.OrdinalIgnoreCase)) continue;
                    if (p.MediaKind == CustomListMediaKind.Movie && p.TmdbId.HasValue && movieSet.Contains(p.TmdbId.Value))
                    {
                        _personalLibraryRepository.DeletePendingAction(p.Id);
                    }
                    else if (p.MediaKind == CustomListMediaKind.Show && p.TmdbId.HasValue && showSet.Contains(p.TmdbId.Value))
                    {
                        _personalLibraryRepository.DeletePendingAction(p.Id);
                    }
                }
            },
            onError: ex => AppDiagnosticsLog.Record("TraktCustomLists", $"PushBatchCustomListItemsAsync failed: {ex.Message}"),
            ct).ConfigureAwait(false);
    }

    private static int FindLocalMediaId(TraktLocalSnapshot? snapshot, CustomListMediaKind kind, int tmdbId)
    {
        if (snapshot == null) return 0;
        var targetKind = kind == CustomListMediaKind.Show ? TraktMediaKind.Show : TraktMediaKind.Movie;
        foreach (var cand in snapshot.ForKind(targetKind))
        {
            if (cand.Identity.TmdbId == tmdbId) return cand.LocalId;
        }
        return 0;
    }

    // Audit 2026-12-31 B-H1: returns the number of pending rows that did not
    // drain (per-item failures and quarantined unknown-kind/coordinate-less
    // rows, which otherwise stall the queue under a successful sync).
    private async Task<int> DrainPendingWatchedActionsAsync(CancellationToken cancellationToken)
    {
        if (_personalLibraryRepository is null) return 0;
        var pending = _personalLibraryRepository.ListTraktPendingWatched();
        if (pending.Count == 0) return 0;
        var failures = 0;

        // A pending MOVIE unwatch replays as a timestamp-less history/remove, which
        // deletes ALL plays for the movie on Trakt. That is only correct when no
        // local watch events remain (whole-state toggle / last entry removed).
        // Rows queued by single-entry history removal while other entries remained
        // must not wipe the remote history: drop them. If the local state cannot be
        // verified, keep the row for a later sync instead of guessing.
        var dropUnwatchIds = new HashSet<int>();
        var holdUnwatchIds = new HashSet<int>();
        var movieUnwatches = pending
            .Where(a => !a.IsWatched && string.Equals(a.MediaKind, "MOVIE", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (movieUnwatches.Count > 0 && _snapshotBuilder is not null)
        {
            try
            {
                var snapshot = await _snapshotBuilder.BuildSnapshotAsync(cancellationToken).ConfigureAwait(false);
                var localIdByTmdb = new Dictionary<int, int>();
                foreach (var candidate in snapshot.ForKind(TraktMediaKind.Movie))
                {
                    if (candidate.Identity.TmdbId.HasValue)
                    {
                        localIdByTmdb.TryAdd(candidate.Identity.TmdbId.Value, candidate.LocalId);
                    }
                }

                foreach (var action in movieUnwatches)
                {
                    if (localIdByTmdb.TryGetValue(action.TmdbId, out var localId) &&
                        _personalLibraryRepository.GetWatchEvents(localId).Count > 0)
                    {
                        dropUnwatchIds.Add(action.Id);
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                failures++;
                AppDiagnosticsLog.Record("TraktSync", $"Could not verify remaining local watch events before draining pending unwatches; holding them: {ex.Message}");
                foreach (var action in movieUnwatches) holdUnwatchIds.Add(action.Id);
            }
        }

        foreach (var action in pending)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A watched ADD whose click-time registration is still live has
            // its push queued behind this sync's gate; replaying it here and
            // deleting the row would make that push land the same play a
            // second time (R1). Leave the row for the push (or a later sync
            // if the push never runs). Unwatch rows still replay: removal is
            // idempotent and must land before the watched pull below.
            if (action.IsWatched && HasLiveWatchedRegistration(
                    action.Id, action.MediaKind, action.TmdbId,
                    action.SeasonNumber, action.EpisodeNumber,
                    action.IsWatched, action.WatchedAt))
            {
                continue;
            }
            if (holdUnwatchIds.Contains(action.Id)) continue;
            if (dropUnwatchIds.Contains(action.Id))
            {
                _personalLibraryRepository.DeleteTraktPendingWatched(action.Id);
                continue;
            }
            try
            {
                TraktSyncHistoryPayload? payload = null;
                if (string.Equals(action.MediaKind, "MOVIE", StringComparison.OrdinalIgnoreCase))
                {
                    payload = new TraktSyncHistoryPayload(
                        Movies: new[]
                        {
                            new TraktSyncMovieItem(
                                Ids: new TraktSyncIds(Tmdb: action.TmdbId),
                                WatchedAt: action.IsWatched ? action.WatchedAt : null)
                        });
                }
                else if (string.Equals(action.MediaKind, "EPISODE", StringComparison.OrdinalIgnoreCase) && action.SeasonNumber.HasValue && action.EpisodeNumber.HasValue)
                {
                    var episodeItem = new TraktSyncEpisodeItem(
                        Number: action.EpisodeNumber.Value,
                        WatchedAt: action.IsWatched ? action.WatchedAt : null);
                    var seasonItem = new TraktSyncSeasonItem(
                        Number: action.SeasonNumber.Value,
                        Episodes: new[] { episodeItem });
                    payload = new TraktSyncHistoryPayload(
                        Shows: new[]
                        {
                            new TraktSyncShowItem(
                                Ids: new TraktSyncIds(Tmdb: action.TmdbId),
                                Seasons: new[] { seasonItem })
                        });
                }
                else if (string.Equals(action.MediaKind, "SHOW", StringComparison.OrdinalIgnoreCase))
                {
                    payload = new TraktSyncHistoryPayload(
                        Shows: new[]
                        {
                            new TraktSyncShowItem(
                                Ids: new TraktSyncIds(Tmdb: action.TmdbId),
                                WatchedAt: action.IsWatched ? action.WatchedAt : null)
                        });
                }

                if (payload is null)
                {
                    // Unknown kind or episode row without coordinates: quarantine the
                    // row instead of silently deleting it (it may be legacy/corrupt
                    // data a human should see, not a completed action).
                    failures++;
                    AppDiagnosticsLog.Record("TraktSync", $"Quarantining pending watched action {action.Id}: unknown kind '{action.MediaKind}' or missing episode coordinates.");
                    continue;
                }

                {
                    if (action.IsWatched)
                        ThrowIfWriteNotFound(await MutateWithAuthRetryAsync(token => _dataClient.AddHistoryAsync(payload, _config.ClientId, token, cancellationToken), cancellationToken, retryAfterRefresh: false).ConfigureAwait(false));
                    else
                        await MutateWithAuthRetryAsync(token => _dataClient.RemoveHistoryAsync(payload, _config.ClientId, token, cancellationToken), cancellationToken).ConfigureAwait(false);
                }

                _personalLibraryRepository.DeleteTraktPendingWatched(action.Id);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (!IsUnauthorizedException(ex))
            {
                failures++;
                AppDiagnosticsLog.Record("TraktSync", $"Failed to drain pending watched action {action.Id}: {ex.Message}");
            }
        }

        return failures;
    }

    private async Task<bool> ReconcileFavoritesAsync(string accountId, CancellationToken cancellationToken, TraktLocalSnapshot? prebuiltSnapshot = null)
    {
        try
        {
            var now = _timeProvider.GetUtcNow();

            // 1. Drain offline pending favorites queue (Upstream FIFO replay)
            var pendingFavorites = LoadPendingFavoriteActions();
            var surviving = new List<TraktPendingFavoriteAction>();
            var drainedTerminal = new List<TraktPendingFavoriteAction>();
            var slotFreed = false;
            if (pendingFavorites.Count > 0)
            {
                try
                {
                    foreach (var action in pendingFavorites)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        try
                        {
                            // Strict validation: an unknown kind/action must never
                            // default to MOVIE/REMOVE and delete a favorite.
                            var kindValid = string.Equals(action.MediaKind, "SHOW", StringComparison.OrdinalIgnoreCase) ||
                                            string.Equals(action.MediaKind, "MOVIE", StringComparison.OrdinalIgnoreCase);
                            var actionValid = string.Equals(action.Action, "ADD", StringComparison.OrdinalIgnoreCase) ||
                                              string.Equals(action.Action, "REMOVE", StringComparison.OrdinalIgnoreCase);
                            if (!kindValid || !actionValid)
                            {
                                AppDiagnosticsLog.Record("TraktFavorites", $"Quarantining pending favorite action kind='{action.MediaKind}' action='{action.Action}' tmdb={action.TmdbId}.");
                                surviving.Add(action);
                                continue;
                            }
                            var isShow = string.Equals(action.MediaKind, "SHOW", StringComparison.OrdinalIgnoreCase);
                            var kindKey = isShow ? "SHOW" : "MOVIE";
                            var kind = isShow ? TraktMediaKind.Show : TraktMediaKind.Movie;
                            var isAdd = string.Equals(action.Action, "ADD", StringComparison.OrdinalIgnoreCase);
                            var res = isAdd
                                ? await MutateWithAuthRetryAsync(token => _dataClient.AddFavoriteAsync(action.TmdbId, kind, token, _config.ClientId, cancellationToken), cancellationToken).ConfigureAwait(false)
                                : await MutateWithAuthRetryAsync(token => _dataClient.RemoveFavoriteAsync(action.TmdbId, kind, token, _config.ClientId, cancellationToken), cancellationToken).ConfigureAwait(false);
                            if (res.Success)
                            {
                                drainedTerminal.Add(action);
                                RemoveLimitBlockedFavorites(new[] { (kindKey, action.TmdbId) });
                                if (!isAdd) slotFreed = true;
                            }
                            else if (res.IsAccountLimitExceeded && isAdd)
                            {
                                drainedTerminal.Add(action);
                                AddLimitBlockedFavorites(new[] { (kindKey, action.TmdbId) });
                                UpdateState(favoritesLimitReached: true);
                                AppDiagnosticsLog.Record("TraktFavorites", $"Drain favorite action hit Trakt account limit (HTTP 420) for {kindKey}:{action.TmdbId}; kept locally.");
                            }
                            else
                            {
                                surviving.Add(action);
                            }
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex) when (!IsUnauthorizedException(ex))
                        {
                            AppDiagnosticsLog.Record("TraktFavorites", $"Drain favorite action failed: {ex.Message}");
                            surviving.Add(action);
                        }
                    }
                }
                finally
                {
                    RemoveDrainedFavoriteActions(drainedTerminal);
                }
            }

            // Review MUST-FIX 3 (B-H1 completion): quarantined / failed /
            // Success=false pending favorites stay queued for retry, but
            // they must fail the step instead of hiding under success.
            // (HTTP 420 limit-blocked ADDs are terminal-drained above and
            // surfaced via FavoritesLimitReached, not counted here.)
            var pendingDrainSucceeded = surviving.Count == 0;
            var limitBlockedRetrySucceeded = true;

            var survivingAddSet = surviving
                .Where(a => string.Equals(a.Action, "ADD", StringComparison.OrdinalIgnoreCase))
                .Select(a => (Kind: a.MediaKind.Trim().ToUpperInvariant(), TmdbId: a.TmdbId))
                .ToHashSet();

            var survivingRemoveSet = surviving
                .Where(a => string.Equals(a.Action, "REMOVE", StringComparison.OrdinalIgnoreCase))
                .Select(a => (Kind: a.MediaKind.Trim().ToUpperInvariant(), TmdbId: a.TmdbId))
                .ToHashSet();

            // 2. Fetch remote favorites for Movies and Shows
            var movieSpec = TraktResourceSpec.FavoriteMovies();
            var showSpec = TraktResourceSpec.FavoriteShows();

            JsonElement remoteMoviesJson;
            JsonElement remoteShowsJson;
            try
            {
                remoteMoviesJson = await MutateWithAuthRetryAsync(token => _dataClient.GetResourceAsync(movieSpec, _config.ClientId, token, cancellationToken), cancellationToken).ConfigureAwait(false);
                remoteShowsJson = await MutateWithAuthRetryAsync(token => _dataClient.GetResourceAsync(showSpec, _config.ClientId, token, cancellationToken), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !IsUnauthorizedException(ex))
            {
                AppDiagnosticsLog.Record("TraktFavorites", $"Failed to fetch remote favorites: {ex.Message}");
                return false;
            }

            var remoteFavMovies = TraktDataProjections.ParseFavorites(remoteMoviesJson);
            var remoteFavShows = TraktDataProjections.ParseFavorites(remoteShowsJson);

            var remoteFavMovieTmdb = remoteFavMovies.Where(m => m.TmdbId is > 0 and <= int.MaxValue).Select(m => (int)m.TmdbId!.Value).ToHashSet();
            var remoteFavShowTmdb = remoteFavShows.Where(s => s.TmdbId is > 0 and <= int.MaxValue).Select(s => (int)s.TmdbId!.Value).ToHashSet();

            slotFreed = slotFreed || Interlocked.Exchange(ref _favoriteSlotFreedSinceSync, 0) == 1;

            // Remove any limit-blocked items that are now present on Trakt (e.g. VIP upgrade or external sync)
            var currentBlocked = LoadLimitBlockedFavorites();
            if (currentBlocked.Count > 0)
            {
                var alreadyRemote = currentBlocked
                    .Where(b => (string.Equals(b.MediaKind, "SHOW", StringComparison.OrdinalIgnoreCase)
                        ? remoteFavShowTmdb.Contains(b.TmdbId)
                        : remoteFavMovieTmdb.Contains(b.TmdbId)))
                    .Select(b => (b.MediaKind, b.TmdbId))
                    .ToList();
                if (alreadyRemote.Count > 0)
                {
                    RemoveLimitBlockedFavorites(alreadyRemote);
                    currentBlocked = LoadLimitBlockedFavorites();
                }

                // If a slot was freed by a REMOVE in this sync, retry remaining limit-blocked items once
                if (slotFreed && currentBlocked.Count > 0)
                {
                    var retryMovies = currentBlocked
                        .Where(b => !string.Equals(b.MediaKind, "SHOW", StringComparison.OrdinalIgnoreCase))
                        .Select(b => (long)b.TmdbId)
                        .ToList();
                    var retryShows = currentBlocked
                        .Where(b => string.Equals(b.MediaKind, "SHOW", StringComparison.OrdinalIgnoreCase))
                        .Select(b => (long)b.TmdbId)
                        .ToList();
                    try
                    {
                        var retryRes = await MutateWithAuthRetryAsync(
                            token => _dataClient.AddFavoritesBatchAsync(retryMovies, retryShows, token, _config.ClientId, cancellationToken),
                            cancellationToken).ConfigureAwait(false);
                        if (retryRes.Success)
                        {
                            RemoveLimitBlockedFavorites(currentBlocked.Select(b => (b.MediaKind, b.TmdbId)));
                            foreach (var m in retryMovies) remoteFavMovieTmdb.Add((int)m);
                            foreach (var s in retryShows) remoteFavShowTmdb.Add((int)s);
                        }
                        else if (retryRes.IsAccountLimitExceeded)
                        {
                            var stillBlockedMovies = retryRes.UnprocessedMovieTmdbIds?.ToHashSet() ?? retryMovies.ToHashSet();
                            var stillBlockedShows = retryRes.UnprocessedShowTmdbIds?.ToHashSet() ?? retryShows.ToHashSet();
                            var succeeded = retryMovies.Where(id => !stillBlockedMovies.Contains(id)).Select(id => ("MOVIE", (int)id))
                                .Concat(retryShows.Where(id => !stillBlockedShows.Contains(id)).Select(id => ("SHOW", (int)id)))
                                .ToList();
                            if (succeeded.Count > 0)
                            {
                                RemoveLimitBlockedFavorites(succeeded);
                                foreach (var item in succeeded)
                                {
                                    if (item.Item1 == "SHOW") remoteFavShowTmdb.Add(item.Item2);
                                    else remoteFavMovieTmdb.Add(item.Item2);
                                }
                            }
                        }
                        else
                        {
                            // Non-420 write failure: items stay limit-blocked
                            // for a later retry, but the step must not
                            // report success (review MUST-FIX 3).
                            limitBlockedRetrySucceeded = false;
                            AppDiagnosticsLog.Record("TraktFavorites",
                                $"Retry limit-blocked favorites not applied: {retryRes.Error}");
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) when (!IsUnauthorizedException(ex))
                    {
                        limitBlockedRetrySucceeded = false;
                        AppDiagnosticsLog.Record("TraktFavorites", $"Retry limit-blocked favorites failed: {ex.Message}");
                    }
                }
            }

            var limitBlockedSet = LoadLimitBlockedFavorites()
                .Select(b => (Kind: b.MediaKind.Trim().ToUpperInvariant(), TmdbId: b.TmdbId))
                .ToHashSet();
            UpdateState(favoritesLimitReached: limitBlockedSet.Count > 0);

            var isInitialSync = _settingsRepository?.Get($"trakt_initial_sync_v2_{accountId}_favorites") != "true";
            var initialUploadSucceeded = true;

            // 3. Downstream & Upstream Reconciliation
            if (_snapshotBuilder != null)
            {
                // Re-read pending queue after GetResourceAsync so concurrent UI toggles made during network fetch are protected
                var currentPending = LoadPendingFavoriteActions();
                foreach (var p in currentPending)
                {
                    var key = (p.MediaKind.Trim().ToUpperInvariant(), p.TmdbId);
                    if (string.Equals(p.Action, "ADD", StringComparison.OrdinalIgnoreCase))
                        survivingAddSet.Add(key);
                    else if (string.Equals(p.Action, "REMOVE", StringComparison.OrdinalIgnoreCase))
                        survivingRemoveSet.Add(key);
                }

                var snapshot = prebuiltSnapshot ?? await _snapshotBuilder.BuildSnapshotAsync(cancellationToken);

                // Movies
                if (_personalLibraryRepository != null)
                {
                    // Downstream: mark remote favorites as Liked in local DB (unless a local REMOVE failed to drain)
                    var snapshotMovieTmdb = new HashSet<int>();
                    foreach (var cand in snapshot.ForKind(TraktMediaKind.Movie))
                    {
                        if (cand.Identity.TmdbId.HasValue) snapshotMovieTmdb.Add(cand.Identity.TmdbId.Value);
                        if (cand.Identity.TmdbId.HasValue && remoteFavMovieTmdb.Contains(cand.Identity.TmdbId.Value))
                        {
                            if (survivingRemoveSet.Contains(("MOVIE", cand.Identity.TmdbId.Value))) continue;
                            try
                            {
                                var current = _personalLibraryRepository.GetState(cand.LocalId);
                                if (current.Preference != PersonalPreference.Liked)
                                {
                                    _personalLibraryRepository.SetPreference(cand.LocalId, PersonalPreference.Liked, now);
                                }
                            }
                            catch (Exception ex)
                            {
                                AppDiagnosticsLog.Record("TraktFavorites", $"Failed to set favorite for movie {cand.LocalId}: {ex.Message}");
                            }
                        }
                    }

                    if (_ensureCloudMedia != null)
                    {
                        foreach (var remoteFav in remoteFavMovies)
                        {
                            if (remoteFav.TmdbId is not (> 0 and <= int.MaxValue)) continue;
                            var tmdbInt = (int)remoteFav.TmdbId.Value;
                            if (snapshotMovieTmdb.Contains(tmdbInt) || survivingRemoveSet.Contains(("MOVIE", tmdbInt))) continue;
                            if (string.IsNullOrWhiteSpace(remoteFav.Title)) continue;
                            try
                            {
                                var cloudId = _ensureCloudMedia(TraktMediaKind.Movie, tmdbInt, remoteFav.Title, remoteFav.Year);
                                if (cloudId is > 0 && _personalLibraryRepository.GetState(cloudId.Value).Preference != PersonalPreference.Liked)
                                {
                                    _personalLibraryRepository.SetPreference(cloudId.Value, PersonalPreference.Liked, now);
                                }
                            }
                            catch (Exception ex)
                            {
                                AppDiagnosticsLog.Record("TraktFavorites", $"Failed to materialize cloud favorite movie {tmdbInt}: {ex.Message}");
                            }
                        }
                    }

                    var localLiked = _personalLibraryRepository.ListMovies(PersonalLibrarySection.Liked, 10000, 0);
                    var candidateMap = snapshot.ForKind(TraktMediaKind.Movie)
                        .Where(c => c.Identity.TmdbId.HasValue)
                        .ToDictionary(c => c.LocalId, c => c.Identity.TmdbId!.Value);
                    foreach (var item in localLiked)
                    {
                        if (!candidateMap.ContainsKey(item.Movie.Id) &&
                            string.Equals(item.Movie.Data.Provider, "TMDB", StringComparison.OrdinalIgnoreCase) &&
                            int.TryParse(item.Movie.Data.ExternalId, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var extTmdb) &&
                            extTmdb > 0)
                        {
                            candidateMap[item.Movie.Id] = extTmdb;
                        }
                    }

                    // Authoritative Prune on Subsequent Syncs
                    if (!isInitialSync)
                    {
                        foreach (var item in localLiked)
                        {
                            if (candidateMap.TryGetValue(item.Movie.Id, out var tmdbId) && tmdbId > 0 && !remoteFavMovieTmdb.Contains(tmdbId))
                            {
                                if (survivingAddSet.Contains(("MOVIE", tmdbId)) || limitBlockedSet.Contains(("MOVIE", tmdbId))) continue;
                                try
                                {
                                    _personalLibraryRepository.ClearPreference(item.Movie.Id, now);
                                }
                                catch (Exception ex)
                                {
                                    AppDiagnosticsLog.Record("TraktFavorites", $"Failed to unmark local movie favorite {item.Movie.Id}: {ex.Message}");
                                }
                            }
                        }
                    }

                    // Upstream batch upload: local favorites missing from Trakt (strictly on initial sync)
                    if (isInitialSync)
                    {
                        var moviesToUpload = new List<long>();
                        foreach (var item in localLiked)
                        {
                            if (candidateMap.TryGetValue(item.Movie.Id, out var tmdbId) && tmdbId > 0
                                && !remoteFavMovieTmdb.Contains(tmdbId)
                                && !limitBlockedSet.Contains(("MOVIE", tmdbId)))
                            {
                                moviesToUpload.Add(tmdbId);
                            }
                        }

                        if (moviesToUpload.Count > 0)
                        {
                            try
                            {
                                var res = await MutateWithAuthRetryAsync(token => _dataClient.AddFavoritesBatchAsync(moviesToUpload, null, token, _config.ClientId, cancellationToken), cancellationToken).ConfigureAwait(false);
                                if (!res.Success)
                                {
                                    if (res.IsAccountLimitExceeded)
                                    {
                                        var blocked = (res.UnprocessedMovieTmdbIds ?? moviesToUpload).Select(id => ("MOVIE", (int)id));
                                        AddLimitBlockedFavorites(blocked);
                                        UpdateState(favoritesLimitReached: true);
                                        AppDiagnosticsLog.Record("TraktFavorites", "Initial movie favorites upload hit Trakt account limit (HTTP 420); remaining favorites kept locally.");
                                    }
                                    else
                                    {
                                        initialUploadSucceeded = false;
                                    }
                                }
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException && !IsUnauthorizedException(ex))
                            {
                                initialUploadSucceeded = false;
                                AppDiagnosticsLog.Record("TraktFavorites", $"Failed to push local movie favorites batch: {ex.Message}");
                            }
                        }
                    }
                }

                // TV shows
                if (_showPersonalRepository != null)
                {
                    // Downstream: mark remote favorites as IsFavorite in local DB (unless a local REMOVE failed to drain)
                    var snapshotShowTmdb = new HashSet<int>();
                    foreach (var cand in snapshot.ForKind(TraktMediaKind.Show))
                    {
                        if (cand.Identity.TmdbId.HasValue) snapshotShowTmdb.Add(cand.Identity.TmdbId.Value);
                        if (cand.Identity.TmdbId.HasValue && remoteFavShowTmdb.Contains(cand.Identity.TmdbId.Value))
                        {
                            if (survivingRemoveSet.Contains(("SHOW", cand.Identity.TmdbId.Value))) continue;
                            try
                            {
                                var current = _showPersonalRepository.GetState(cand.LocalId);
                                if (!current.IsFavorite)
                                {
                                    _showPersonalRepository.SetFavorite(cand.LocalId, true, now);
                                }
                            }
                            catch (Exception ex)
                            {
                                AppDiagnosticsLog.Record("TraktFavorites", $"Failed to set favorite for show {cand.LocalId}: {ex.Message}");
                            }
                        }
                    }

                    if (_ensureCloudMedia != null)
                    {
                        foreach (var remoteFav in remoteFavShows)
                        {
                            if (remoteFav.TmdbId is not (> 0 and <= int.MaxValue)) continue;
                            var tmdbInt = (int)remoteFav.TmdbId.Value;
                            if (snapshotShowTmdb.Contains(tmdbInt) || survivingRemoveSet.Contains(("SHOW", tmdbInt))) continue;
                            if (string.IsNullOrWhiteSpace(remoteFav.Title)) continue;
                            try
                            {
                                var cloudId = _ensureCloudMedia(TraktMediaKind.Show, tmdbInt, remoteFav.Title, remoteFav.Year);
                                if (cloudId is > 0 && !_showPersonalRepository.GetState(cloudId.Value).IsFavorite)
                                {
                                    _showPersonalRepository.SetFavorite(cloudId.Value, true, now);
                                }
                            }
                            catch (Exception ex)
                            {
                                AppDiagnosticsLog.Record("TraktFavorites", $"Failed to materialize cloud favorite show {tmdbInt}: {ex.Message}");
                            }
                        }
                    }

                    var localFavShowIds = _showPersonalRepository.ListShowIds(PersonalLibrarySection.Liked);
                    var showCandidateMap = snapshot.ForKind(TraktMediaKind.Show)
                        .Where(c => c.Identity.TmdbId.HasValue)
                        .ToDictionary(c => c.LocalId, c => c.Identity.TmdbId!.Value);
                    if (_resolveShowTmdbId != null)
                    {
                        foreach (var showId in localFavShowIds)
                        {
                            if (!showCandidateMap.ContainsKey(showId) && _resolveShowTmdbId(showId) is int extTmdb && extTmdb > 0)
                            {
                                showCandidateMap[showId] = extTmdb;
                            }
                        }
                    }

                    // Authoritative Prune on Subsequent Syncs
                    if (!isInitialSync)
                    {
                        foreach (var showId in localFavShowIds)
                        {
                            if (showCandidateMap.TryGetValue(showId, out var tmdbId) && tmdbId > 0 && !remoteFavShowTmdb.Contains(tmdbId))
                            {
                                if (survivingAddSet.Contains(("SHOW", tmdbId)) || limitBlockedSet.Contains(("SHOW", tmdbId))) continue;
                                try
                                {
                                    _showPersonalRepository.SetFavorite(showId, false, now);
                                }
                                catch (Exception ex)
                                {
                                    AppDiagnosticsLog.Record("TraktFavorites", $"Failed to unmark local show favorite {showId}: {ex.Message}");
                                }
                            }
                        }
                    }

                    // Upstream batch upload: local show favorites missing from Trakt (strictly on initial sync)
                    if (isInitialSync)
                    {
                        var showsToUpload = new List<long>();
                        foreach (var showId in localFavShowIds)
                        {
                            if (showCandidateMap.TryGetValue(showId, out var tmdbId) && tmdbId > 0
                                && !remoteFavShowTmdb.Contains(tmdbId)
                                && !limitBlockedSet.Contains(("SHOW", tmdbId)))
                            {
                                showsToUpload.Add(tmdbId);
                            }
                        }

                        if (showsToUpload.Count > 0)
                        {
                            try
                            {
                                var res = await MutateWithAuthRetryAsync(token => _dataClient.AddFavoritesBatchAsync(null, showsToUpload, token, _config.ClientId, cancellationToken), cancellationToken).ConfigureAwait(false);
                                if (!res.Success)
                                {
                                    if (res.IsAccountLimitExceeded)
                                    {
                                        var blocked = (res.UnprocessedShowTmdbIds ?? showsToUpload).Select(id => ("SHOW", (int)id));
                                        AddLimitBlockedFavorites(blocked);
                                        UpdateState(favoritesLimitReached: true);
                                        AppDiagnosticsLog.Record("TraktFavorites", "Initial show favorites upload hit Trakt account limit (HTTP 420); remaining favorites kept locally.");
                                    }
                                    else
                                    {
                                        initialUploadSucceeded = false;
                                    }
                                }
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException && !IsUnauthorizedException(ex))
                            {
                                initialUploadSucceeded = false;
                                AppDiagnosticsLog.Record("TraktFavorites", $"Failed to push local show favorites batch: {ex.Message}");
                            }
                        }
                    }
                }
            }

            if (isInitialSync && initialUploadSucceeded)
            {
                _settingsRepository?.Set($"trakt_initial_sync_v2_{accountId}_favorites", "true", now);
            }

            // Audit 2026-12-31 B-H1: a failed initial-upload batch must fail
            // the step, not just withhold the initial-sync marker. Review
            // MUST-FIX 3: undrained pending favorites (quarantine / failure /
            // Success=false, still queued above) and a failed limit-blocked
            // retry fail the step the same way.
            return initialUploadSucceeded && pendingDrainSucceeded && limitBlockedRetrySucceeded;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (!IsUnauthorizedException(ex))
        {
            AppDiagnosticsLog.Record("TraktFavorites", $"ReconcileFavoritesAsync error: {ex.Message}");
            return false;
        }
    }

    // Audit 2026-12-31 B-H1: returns the number of pending rows that did not
    // drain (per-item failures, Success=false writes, quarantined rows).
    private async Task<int> DrainPendingWatchlistActionsAsync(CancellationToken cancellationToken)
    {
        if (_personalLibraryRepository is null) return 0;
        var failures = 0;

        var pendingWatchlist = _personalLibraryRepository.ListTraktPendingWatchlist();
        foreach (var action in pendingWatchlist)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // Strict validation: unknown kind/action quarantines the row
                // instead of defaulting to MOVIE/REMOVE.
                if (!(string.Equals(action.MediaKind, "SHOW", StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(action.MediaKind, "MOVIE", StringComparison.OrdinalIgnoreCase)) ||
                    !(string.Equals(action.Action, "ADD", StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(action.Action, "REMOVE", StringComparison.OrdinalIgnoreCase)))
                {
                    failures++;
                    AppDiagnosticsLog.Record("TraktWatchlist", $"Quarantining pending watchlist action {action.Id}: kind='{action.MediaKind}' action='{action.Action}'.");
                    continue;
                }
                var kind = string.Equals(action.MediaKind, "SHOW", StringComparison.OrdinalIgnoreCase)
                    ? TraktMediaKind.Show
                    : TraktMediaKind.Movie;
                var res = string.Equals(action.Action, "ADD", StringComparison.OrdinalIgnoreCase)
                    ? await MutateWithAuthRetryAsync(token => _dataClient.AddWatchlistAsync(action.TmdbId, kind, token, _config.ClientId, cancellationToken), cancellationToken).ConfigureAwait(false)
                    : await MutateWithAuthRetryAsync(token => _dataClient.RemoveWatchlistAsync(action.TmdbId, kind, token, _config.ClientId, cancellationToken), cancellationToken).ConfigureAwait(false);
                if (res.Success)
                {
                    _personalLibraryRepository.DeleteTraktPendingWatchlist(action.Id);
                }
                else
                {
                    failures++;
                    AppDiagnosticsLog.Record("TraktWatchlist", $"Drain watchlist action {action.Id} ({action.MediaKind} {action.Action} tmdb {action.TmdbId}) not applied: {res.Error}");
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (!IsUnauthorizedException(ex))
            {
                failures++;
                AppDiagnosticsLog.Record("TraktWatchlist", $"Drain watchlist action {action.Id} failed: {ex.Message}");
            }
        }

        return failures;
    }

    private async Task<bool> ReconcileWatchlistAsync(string accountId, bool watchlistSuccess, CancellationToken cancellationToken, TraktLocalSnapshot? prebuiltSnapshot = null)
    {
        try
        {
            var now = _timeProvider.GetUtcNow();

            // 1. Read remote watchlist cached in Resource B (after pending watchlist drain, single fetch per sync - H5)
            if (!watchlistSuccess)
            {
                System.Diagnostics.Debug.WriteLine("[TraktSyncService] Skipping watchlist reconciliation: watchlist fetch did not succeed.");
                return true;
            }

            var entry = _cacheRepository.Get(accountId, TraktResourceSpec.Watchlist().ToCacheResourceKey());
            if (entry?.PayloadJson is null)
            {
                System.Diagnostics.Debug.WriteLine("[TraktSyncService] No watchlist cache payload found; skipping watchlist reconciliation.");
                return true;
            }

            IReadOnlyList<TraktWatchlistItem> remoteWatchlist;
            try
            {
                using var doc = JsonDocument.Parse(entry.PayloadJson);
                remoteWatchlist = TraktDataProjections.ParseWatchlist(doc.RootElement.Clone());
            }
            catch (JsonException ex)
            {
                AppDiagnosticsLog.Record("TraktWatchlist", $"Aborting watchlist reconciliation due to corrupt watchlist cache: {ex.Message}");
                return false;
            }
            var remoteWatchlistMovieTmdb = new HashSet<int>();
            var remoteWatchlistShowTmdb = new HashSet<int>();

            foreach (var item in remoteWatchlist)
            {
                var tmdb = item.GetTmdbId();
                if (tmdb is > 0)
                {
                    if (string.Equals(item.Type, "show", StringComparison.OrdinalIgnoreCase))
                        remoteWatchlistShowTmdb.Add(tmdb.Value);
                    else
                        remoteWatchlistMovieTmdb.Add(tmdb.Value);
                }
            }

            var isInitialSync = _settingsRepository?.Get($"trakt_initial_sync_{accountId}_watchlist") != "true";
            var initialUploadSucceeded = true;

            var survivingWatchlistRemove = new HashSet<(string Kind, int TmdbId)>();
            if (_personalLibraryRepository != null)
            {
                foreach (var p in _personalLibraryRepository.ListTraktPendingWatchlist())
                {
                    if (string.Equals(p.Action, "REMOVE", StringComparison.OrdinalIgnoreCase))
                    {
                        survivingWatchlistRemove.Add((p.MediaKind.Trim().ToUpperInvariant(), p.TmdbId));
                    }
                }
            }

            // 3. Downstream & Upstream Reconciliation
            if (_snapshotBuilder != null)
            {
                var snapshot = prebuiltSnapshot ?? await _snapshotBuilder.BuildSnapshotAsync(cancellationToken);

                // Movies Watchlist
                if (_personalLibraryRepository != null)
                {
                    // Downstream: mark remote watchlist in local DB for available library movies
                    var snapshotWatchlistMovieTmdb = new HashSet<int>();
                    foreach (var cand in snapshot.ForKind(TraktMediaKind.Movie))
                    {
                        if (cand.Identity.TmdbId.HasValue) snapshotWatchlistMovieTmdb.Add(cand.Identity.TmdbId.Value);
                        if (cand.Identity.TmdbId.HasValue && remoteWatchlistMovieTmdb.Contains(cand.Identity.TmdbId.Value))
                        {
                            if (survivingWatchlistRemove.Contains(("MOVIE", cand.Identity.TmdbId.Value))) continue;
                            try
                            {
                                var current = _personalLibraryRepository.GetState(cand.LocalId);
                                if (!current.IsWatchlisted)
                                {
                                    _personalLibraryRepository.AddToWatchlist(cand.LocalId, now);
                                }
                            }
                            catch (Exception ex)
                            {
                                System.Diagnostics.Debug.WriteLine($"[TraktSyncService] Failed to add movie {cand.LocalId} to local watchlist: {ex.Message}");
                            }
                        }
                    }

                    if (_ensureCloudMedia != null)
                    {
                        foreach (var item in remoteWatchlist)
                        {
                            if (string.Equals(item.Type, "show", StringComparison.OrdinalIgnoreCase)) continue;
                            var tmdb = item.GetTmdbId();
                            if (tmdb is not (> 0 and <= int.MaxValue)) continue;
                            var tmdbInt = (int)tmdb.Value;
                            if (snapshotWatchlistMovieTmdb.Contains(tmdbInt) || survivingWatchlistRemove.Contains(("MOVIE", tmdbInt))) continue;
                            if (string.IsNullOrWhiteSpace(item.Title)) continue;
                            try
                            {
                                var cloudId = _ensureCloudMedia(TraktMediaKind.Movie, tmdbInt, item.Title, item.Year);
                                if (cloudId is > 0 && !_personalLibraryRepository.GetState(cloudId.Value).IsWatchlisted)
                                {
                                    _personalLibraryRepository.AddToWatchlist(cloudId.Value, now);
                                }
                            }
                            catch (Exception ex)
                            {
                                System.Diagnostics.Debug.WriteLine($"[TraktSyncService] Failed to materialize cloud watchlist movie {tmdbInt}: {ex.Message}");
                            }
                        }
                    }

                    var localWatchlisted = _personalLibraryRepository.ListMovies(PersonalLibrarySection.Watchlist, 10000, 0);
                    var candidateMap = snapshot.ForKind(TraktMediaKind.Movie)
                        .Where(c => c.Identity.TmdbId.HasValue)
                        .ToDictionary(c => c.LocalId, c => c.Identity.TmdbId!.Value);
                    foreach (var item in localWatchlisted)
                    {
                        if (!candidateMap.ContainsKey(item.Movie.Id) &&
                            string.Equals(item.Movie.Data.Provider, "TMDB", StringComparison.OrdinalIgnoreCase) &&
                            int.TryParse(item.Movie.Data.ExternalId, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var extTmdb) &&
                            extTmdb > 0)
                        {
                            candidateMap[item.Movie.Id] = extTmdb;
                        }
                    }

                    // Authoritative Prune on Subsequent Syncs
                    if (!isInitialSync)
                    {
                        var pendingWatchlist = _personalLibraryRepository.ListTraktPendingWatchlist();
                        var pendingAddKeys = pendingWatchlist
                            .Where(p => string.Equals(p.Action, "ADD", StringComparison.OrdinalIgnoreCase))
                            .Select(p => (Kind: p.MediaKind.Trim().ToUpperInvariant(), TmdbId: p.TmdbId))
                            .ToHashSet();

                        foreach (var item in localWatchlisted)
                        {
                            if (candidateMap.TryGetValue(item.Movie.Id, out var tmdbId) && tmdbId > 0 && !remoteWatchlistMovieTmdb.Contains(tmdbId))
                            {
                                if (pendingAddKeys.Contains(("MOVIE", tmdbId))) continue;
                                try
                                {
                                    _personalLibraryRepository.RemoveFromWatchlist(item.Movie.Id, now);
                                }
                                catch (Exception ex)
                                {
                                    AppDiagnosticsLog.Record("TraktWatchlist", $"Failed to remove local movie {item.Movie.Id} from watchlist: {ex.Message}");
                                }
                            }
                        }
                    }

                    // Upstream batch upload: local watchlisted movies missing from Trakt (strictly on initial sync)
                    if (isInitialSync)
                    {
                        var moviesToUpload = new List<long>();
                        foreach (var item in localWatchlisted)
                        {
                            if (candidateMap.TryGetValue(item.Movie.Id, out var tmdbId) && tmdbId > 0 && !remoteWatchlistMovieTmdb.Contains(tmdbId))
                            {
                                moviesToUpload.Add(tmdbId);
                            }
                        }

                        if (moviesToUpload.Count > 0)
                        {
                            try
                            {
                                var uploadRes = await MutateWithAuthRetryAsync(token => _dataClient.AddWatchlistBatchAsync(moviesToUpload, null, token, _config.ClientId, cancellationToken), cancellationToken).ConfigureAwait(false);
                                if (!uploadRes.Success) initialUploadSucceeded = false;
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException && !IsUnauthorizedException(ex))
                            {
                                initialUploadSucceeded = false;
                                System.Diagnostics.Debug.WriteLine($"[TraktSyncService] Failed to push local movie watchlist batch: {ex.Message}");
                            }
                        }
                    }
                }

                // TV Shows Watchlist (Watch Later)
                if (_showPersonalRepository != null)
                {
                    // Downstream: mark remote watchlist in local DB for available library shows
                    var snapshotWatchlistShowTmdb = new HashSet<int>();
                    foreach (var cand in snapshot.ForKind(TraktMediaKind.Show))
                    {
                        if (cand.Identity.TmdbId.HasValue) snapshotWatchlistShowTmdb.Add(cand.Identity.TmdbId.Value);
                        if (cand.Identity.TmdbId.HasValue && remoteWatchlistShowTmdb.Contains(cand.Identity.TmdbId.Value))
                        {
                            if (survivingWatchlistRemove.Contains(("SHOW", cand.Identity.TmdbId.Value))) continue;
                            try
                            {
                                var current = _showPersonalRepository.GetState(cand.LocalId);
                                if (!current.WatchLater)
                                {
                                    _showPersonalRepository.SetWatchLater(cand.LocalId, true, now);
                                }
                            }
                            catch (Exception ex)
                            {
                                System.Diagnostics.Debug.WriteLine($"[TraktSyncService] Failed to set show {cand.LocalId} to watch later: {ex.Message}");
                            }
                        }
                    }

                    if (_ensureCloudMedia != null)
                    {
                        foreach (var item in remoteWatchlist)
                        {
                            if (!string.Equals(item.Type, "show", StringComparison.OrdinalIgnoreCase)) continue;
                            var tmdb = item.GetTmdbId();
                            if (tmdb is not (> 0 and <= int.MaxValue)) continue;
                            var tmdbInt = (int)tmdb.Value;
                            if (snapshotWatchlistShowTmdb.Contains(tmdbInt) || survivingWatchlistRemove.Contains(("SHOW", tmdbInt))) continue;
                            if (string.IsNullOrWhiteSpace(item.Title)) continue;
                            try
                            {
                                var cloudId = _ensureCloudMedia(TraktMediaKind.Show, tmdbInt, item.Title, item.Year);
                                if (cloudId is > 0 && !_showPersonalRepository.GetState(cloudId.Value).WatchLater)
                                {
                                    _showPersonalRepository.SetWatchLater(cloudId.Value, true, now);
                                }
                            }
                            catch (Exception ex)
                            {
                                System.Diagnostics.Debug.WriteLine($"[TraktSyncService] Failed to materialize cloud watchlist show {tmdbInt}: {ex.Message}");
                            }
                        }
                    }

                    var localWatchlistShowIds = _showPersonalRepository.ListShowIds(PersonalLibrarySection.Watchlist);
                    var showCandidateMap = snapshot.ForKind(TraktMediaKind.Show)
                        .Where(c => c.Identity.TmdbId.HasValue)
                        .ToDictionary(c => c.LocalId, c => c.Identity.TmdbId!.Value);
                    if (_resolveShowTmdbId != null)
                    {
                        foreach (var showId in localWatchlistShowIds)
                        {
                            if (!showCandidateMap.ContainsKey(showId) && _resolveShowTmdbId(showId) is int extTmdb && extTmdb > 0)
                            {
                                showCandidateMap[showId] = extTmdb;
                            }
                        }
                    }

                    // Authoritative Prune on Subsequent Syncs
                    if (!isInitialSync)
                    {
                        var pendingWatchlist = _personalLibraryRepository?.ListTraktPendingWatchlist() ?? Array.Empty<TraktPendingWatchlistAction>();
                        var pendingAddKeys = pendingWatchlist
                            .Where(p => string.Equals(p.Action, "ADD", StringComparison.OrdinalIgnoreCase))
                            .Select(p => (Kind: p.MediaKind.Trim().ToUpperInvariant(), TmdbId: p.TmdbId))
                            .ToHashSet();

                        foreach (var showId in localWatchlistShowIds)
                        {
                            if (showCandidateMap.TryGetValue(showId, out var tmdbId) && tmdbId > 0 && !remoteWatchlistShowTmdb.Contains(tmdbId))
                            {
                                if (pendingAddKeys.Contains(("SHOW", tmdbId))) continue;
                                try
                                {
                                    _showPersonalRepository.SetWatchLater(showId, false, now);
                                }
                                catch (Exception ex)
                                {
                                    AppDiagnosticsLog.Record("TraktWatchlist", $"Failed to remove local show {showId} from watch later: {ex.Message}");
                                }
                            }
                        }
                    }

                    // Upstream batch upload: local show watch later missing from Trakt (strictly on initial sync)
                    if (isInitialSync)
                    {
                        var showsToUpload = new List<long>();
                        foreach (var showId in localWatchlistShowIds)
                        {
                            if (showCandidateMap.TryGetValue(showId, out var tmdbId) && tmdbId > 0 && !remoteWatchlistShowTmdb.Contains(tmdbId))
                            {
                                showsToUpload.Add(tmdbId);
                            }
                        }

                        if (showsToUpload.Count > 0)
                        {
                            try
                            {
                                var uploadRes = await MutateWithAuthRetryAsync(token => _dataClient.AddWatchlistBatchAsync(null, showsToUpload, token, _config.ClientId, cancellationToken), cancellationToken).ConfigureAwait(false);
                                if (!uploadRes.Success) initialUploadSucceeded = false;
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException && !IsUnauthorizedException(ex))
                            {
                                initialUploadSucceeded = false;
                                System.Diagnostics.Debug.WriteLine($"[TraktSyncService] Failed to push local show watchlist batch: {ex.Message}");
                            }
                        }
                    }
                }
            }

            if (isInitialSync && initialUploadSucceeded)
            {
                _settingsRepository?.Set($"trakt_initial_sync_{accountId}_watchlist", "true", now);
            }

            // Audit 2026-12-31 B-H1: a failed initial-upload batch must fail
            // the step, not just withhold the initial-sync marker.
            return initialUploadSucceeded;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (!IsUnauthorizedException(ex))
        {
            AppDiagnosticsLog.Record("TraktWatchlist", $"ReconcileWatchlistAsync error: {ex.Message}");
            return false;
        }
    }

    private async Task<bool> ReconcileCollectionAsync(string accountId, CancellationToken cancellationToken, TraktLocalSnapshot? prebuiltSnapshot = null)
    {
        try
        {
            if (_snapshotBuilder is null) return true;

            var movieSpec = TraktResourceSpec.CollectionMovies();
            var showSpec = TraktResourceSpec.CollectionShows();

            JsonElement remoteMoviesJson;
            JsonElement remoteShowsJson;
            try
            {
                remoteMoviesJson = await MutateWithAuthRetryAsync(token => _dataClient.GetResourceAsync(movieSpec, _config.ClientId, token, cancellationToken), cancellationToken).ConfigureAwait(false);
                remoteShowsJson = await MutateWithAuthRetryAsync(token => _dataClient.GetResourceAsync(showSpec, _config.ClientId, token, cancellationToken), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !IsUnauthorizedException(ex))
            {
                AppDiagnosticsLog.Record("TraktCollection", $"Failed to fetch remote collection: {ex.Message}");
                return false;
            }

            var remoteColMovies = TraktDataProjections.ParseCollection(remoteMoviesJson);
            var remoteColShows = TraktDataProjections.ParseCollection(remoteShowsJson);

            var remoteColMovieTmdb = remoteColMovies.Where(m => m.TmdbId.HasValue).Select(m => (int)m.TmdbId!.Value).ToHashSet();
            var remoteColShowTmdb = remoteColShows.Where(s => s.TmdbId.HasValue).Select(s => (int)s.TmdbId!.Value).ToHashSet();

            var snapshot = prebuiltSnapshot ?? await _snapshotBuilder.BuildSnapshotAsync(cancellationToken);

            var localMoviesToPush = snapshot.ForKind(TraktMediaKind.Movie)
                .Where(c => c.Availability == TraktAvailability.Available && c.Identity.TmdbId.HasValue && !remoteColMovieTmdb.Contains(c.Identity.TmdbId.Value))
                .Select(c => (long)c.Identity.TmdbId!.Value)
                .Distinct()
                .ToList();

            var localShowsToPush = snapshot.ForKind(TraktMediaKind.Show)
                .Where(c => (c.Availability == TraktAvailability.Available || c.Availability == TraktAvailability.Partial) && c.Identity.TmdbId.HasValue && !remoteColShowTmdb.Contains(c.Identity.TmdbId.Value))
                .Select(c => (long)c.Identity.TmdbId!.Value)
                .Distinct()
                .ToList();

            if (localMoviesToPush.Count > 0 || localShowsToPush.Count > 0)
            {
                // Review MUST-FIX 3 (B-H1 completion): a Success=false batch
                // is retried implicitly next cycle (items still missing
                // remotely), but it must fail this step, not report success.
                var batchResult = await MutateWithAuthRetryAsync(token => _dataClient.AddCollectionBatchAsync(localMoviesToPush, localShowsToPush, token, _config.ClientId, cancellationToken), cancellationToken).ConfigureAwait(false);
                if (!batchResult.Success)
                {
                    AppDiagnosticsLog.Record("TraktCollection",
                        $"Collection batch upload not applied ({localMoviesToPush.Count} movie(s), {localShowsToPush.Count} show(s)): {batchResult.Error}");
                    return false;
                }
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (!IsUnauthorizedException(ex))
        {
            AppDiagnosticsLog.Record("TraktCollection", $"ReconcileCollectionAsync error: {ex.Message}");
            return false;
        }
    }

    /// <inheritdoc />
    public Task<bool> PushMovieRatingAsync(int tmdbId, int? rating, DateTimeOffset ratedAt, CancellationToken ct = default) =>
        PushRatingCoreAsync("MOVIE", tmdbId, null, null, rating, ratedAt, ct);

    /// <inheritdoc />
    public Task<bool> PushShowRatingAsync(int tmdbId, int? rating, DateTimeOffset ratedAt, CancellationToken ct = default) =>
        PushRatingCoreAsync("SHOW", tmdbId, null, null, rating, ratedAt, ct);

    /// <inheritdoc />
    public Task<bool> PushEpisodeRatingAsync(int showTmdbId, int seasonNumber, int episodeNumber, int? rating, DateTimeOffset ratedAt, CancellationToken ct = default) =>
        PushRatingCoreAsync("EPISODE", showTmdbId, seasonNumber, episodeNumber, rating, ratedAt, ct);

    private async Task<bool> PushRatingCoreAsync(
        string mediaKind,
        int tmdbId,
        int? seasonNumber,
        int? episodeNumber,
        int? rating,
        DateTimeOffset ratedAt,
        CancellationToken ct)
    {
        if (tmdbId <= 0) return false;
        if (rating.HasValue && rating.Value is < 1 or > 10) return false;
        var normKind = mediaKind.Trim().ToUpperInvariant();
        if (normKind == "EPISODE" && (!seasonNumber.HasValue || !episodeNumber.HasValue)) return false;

        var auth = _authService.GetAuthState();
        if (!HasLinkedTraktAccount(auth)) return false;

        // Click-time registration (M2/R1): a matched registration already
        // queued the row; an unmatched push is the newest intent and queues
        // its own on offline/failure instead of being suppressed by another
        // registration; a registration overtaken by a newer click skips
        // (the pending row is the newer click's, replace-per-key).
        var (registration, _, supersededByNewer) = ConsumePendingRegistration(
            RatingRegistrationKey(normKind, tmdbId, seasonNumber, episodeNumber),
            RatingFingerprint(rating, ratedAt));
        var pendingAlreadyRegistered = registration is not null;
        if (supersededByNewer)
        {
            return true;
        }

        if (!auth.IsConnected || auth.RequiresReconnect)
        {
            if (!pendingAlreadyRegistered)
            {
                _personalLibraryRepository?.EnqueueTraktPendingRating(normKind, tmdbId, seasonNumber, episodeNumber, rating, ratedAt, _timeProvider.GetUtcNow());
            }
            return false;
        }

        var boundGen = Interlocked.Read(ref _generation);
        var boundAccountId = _currentAccountId ?? auth.AccountId;

        return await ExecuteGatedPushAsync(
            boundGen,
            boundAccountId,
            async opToken =>
            {
                var result = await MutateWithAuthRetryAsync(token =>
                    rating.HasValue
                        ? _dataClient.SetRatingAsync(normKind, tmdbId, seasonNumber, episodeNumber, rating.Value, ratedAt, token, _config.ClientId, opToken)
                        : _dataClient.RemoveRatingAsync(normKind, tmdbId, seasonNumber, episodeNumber, token, _config.ClientId, opToken),
                    opToken).ConfigureAwait(false);

                if (!result.Success)
                {
                    if (!pendingAlreadyRegistered && ShouldQueueOfflineRetry(boundAccountId))
                    {
                        _personalLibraryRepository?.EnqueueTraktPendingRating(normKind, tmdbId, seasonNumber, episodeNumber, rating, ratedAt, _timeProvider.GetUtcNow());
                    }
                    return false;
                }
                return true;
            },
            onSuccess: () =>
            {
                // Delete only this click's pre-registered row (by id): a newer
                // click's pending rating must survive for its own push/drain.
                if (registration?.RowId is int rowId)
                {
                    _personalLibraryRepository?.DeleteTraktPendingRating(rowId);
                }
                else if (registration is not null
                    && !HasLiveRegistration(RatingRegistrationKey(normKind, tmdbId, seasonNumber, episodeNumber)))
                {
                    // Identity lookup failed at register time: retire the
                    // matching row so the drain does not replay this rating.
                    var matchingRowId = _personalLibraryRepository?.ListTraktPendingRatings()
                        .Where(row => row.MediaKind == normKind && row.TmdbId == tmdbId
                            && row.SeasonNumber == seasonNumber && row.EpisodeNumber == episodeNumber
                            && row.Rating == rating && row.RatedAt == ratedAt)
                        .Select(row => (int?)row.Id)
                        .FirstOrDefault();
                    if (matchingRowId is int matchingId)
                    {
                        _personalLibraryRepository?.DeleteTraktPendingRating(matchingId);
                    }
                }
            },
            onError: ex =>
            {
                AppDiagnosticsLog.Record("TraktRatings", $"PushRatingCoreAsync error, enqueued offline: {ex.Message}");
                if (!pendingAlreadyRegistered)
                {
                    _personalLibraryRepository?.EnqueueTraktPendingRating(normKind, tmdbId, seasonNumber, episodeNumber, rating, ratedAt, _timeProvider.GetUtcNow());
                }
            },
            ct).ConfigureAwait(false);
    }

    private async Task<bool> ReconcileRatingsAsync(string accountId, CancellationToken cancellationToken, TraktLocalSnapshot? prebuiltSnapshot = null)
    {
        if (_personalLibraryRepository is null) return true;
        try
        {
            // Review MUST-FIX 3 (B-H1 completion): Success=false and
            // exceptions keep the pending row for retry, but must fail the
            // step instead of being silently ignored / only logged.
            var pendingDrainSucceeded = true;
            var pending = _personalLibraryRepository.ListTraktPendingRatings();
            foreach (var action in pending)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var res = await MutateWithAuthRetryAsync(token =>
                        action.Rating.HasValue
                            ? _dataClient.SetRatingAsync(action.MediaKind, action.TmdbId, action.SeasonNumber, action.EpisodeNumber, action.Rating.Value, action.RatedAt, token, _config.ClientId, cancellationToken)
                            : _dataClient.RemoveRatingAsync(action.MediaKind, action.TmdbId, action.SeasonNumber, action.EpisodeNumber, token, _config.ClientId, cancellationToken),
                        cancellationToken).ConfigureAwait(false);
                    if (res.Success)
                    {
                        _personalLibraryRepository.DeleteTraktPendingRating(action.Id);
                    }
                    else
                    {
                        pendingDrainSucceeded = false;
                        AppDiagnosticsLog.Record("TraktRatings",
                            $"Drain rating action {action.Id} not applied: {res.Error}");
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (!IsUnauthorizedException(ex))
                {
                    pendingDrainSucceeded = false;
                    AppDiagnosticsLog.Record("TraktRatings", $"Drain rating action {action.Id} failed: {ex.Message}");
                }
            }

            if (prebuiltSnapshot is null && _snapshotBuilder is null)
                return pendingDrainSucceeded;

            var snapshot = prebuiltSnapshot ?? await _snapshotBuilder!.BuildSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var now = _timeProvider.GetUtcNow();
            var survivingPending = _personalLibraryRepository.ListTraktPendingRatings()
                .Select(a => (a.MediaKind, a.TmdbId, a.SeasonNumber, a.EpisodeNumber))
                .ToHashSet();
            var allSucceeded = true;

            async Task PullKindAsync(TraktResourceSpec spec, string kind)
            {
                JsonElement json;
                try
                {
                    json = await MutateWithAuthRetryAsync(token => _dataClient.GetResourceAsync(spec, _config.ClientId, token, cancellationToken), cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && !IsUnauthorizedException(ex))
                {
                    AppDiagnosticsLog.Record("TraktRatings", $"Failed to fetch remote {kind} ratings: {ex.Message}");
                    allSucceeded = false;
                    return;
                }

                var localEntries = _personalLibraryRepository.GetPersonalRatingEntriesByKind(kind);
                var remoteItems = TraktDataProjections.ParseRatings(json, kind);
                foreach (var item in remoteItems)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (item.TmdbId is not > 0 || item.TmdbId.Value > int.MaxValue) continue;
                    int tmdbInt = (int)item.TmdbId.Value;

                    if (survivingPending.Contains((kind, tmdbInt, item.SeasonNumber, item.EpisodeNumber)))
                        continue;

                    TraktIdentity identity = kind switch
                    {
                        "EPISODE" when item.SeasonNumber.HasValue && item.EpisodeNumber.HasValue => new TraktIdentity(
                            TraktMediaKind.Episode,
                            ShowTmdbId: tmdbInt,
                            SeasonNumber: item.SeasonNumber.Value,
                            EpisodeNumber: item.EpisodeNumber.Value),
                        "SHOW" => new TraktIdentity(TraktMediaKind.Show, TmdbId: tmdbInt),
                        _ => new TraktIdentity(TraktMediaKind.Movie, TmdbId: tmdbInt)
                    };
                    if (!identity.IsValid) continue;

                    var match = snapshot.Match(identity);
                    if (match.Status != TraktMatchStatus.Matched || match.Candidate is not { } cand || cand.LocalId <= 0)
                        continue;

                    if (localEntries.TryGetValue(cand.LocalId, out var localEntry))
                    {
                        if (!item.RatedAt.HasValue || localEntry.RatedAt > item.RatedAt.Value)
                        {
                            // Local rating is strictly newer than remote; push local upstream.
                            try
                            {
                                var pushResult = await MutateWithAuthRetryAsync(token =>
                                    _dataClient.SetRatingAsync(kind, tmdbInt, item.SeasonNumber, item.EpisodeNumber, localEntry.Rating, localEntry.RatedAt, token, _config.ClientId, cancellationToken),
                                    cancellationToken).ConfigureAwait(false);
                                if (!pushResult.Success)
                                {
                                    allSucceeded = false;
                                    AppDiagnosticsLog.Record("TraktRatings",
                                        $"Upstream rating conflict push not applied: {pushResult.Error}");
                                }
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException && !IsUnauthorizedException(ex))
                            {
                                allSucceeded = false;
                                AppDiagnosticsLog.Record("TraktRatings", $"Upstream rating conflict push failed: {ex.Message}");
                            }
                            continue;
                        }

                        if (item.RatedAt.Value <= localEntry.RatedAt)
                            continue;
                    }

                    _personalLibraryRepository.SetPersonalRating(kind, cand.LocalId, item.Rating, item.RatedAt ?? now);
                }
            }

            await PullKindAsync(TraktResourceSpec.RatingMovies(), "MOVIE").ConfigureAwait(false);
            await PullKindAsync(TraktResourceSpec.RatingShows(), "SHOW").ConfigureAwait(false);
            await PullKindAsync(TraktResourceSpec.RatingEpisodes(), "EPISODE").ConfigureAwait(false);
            return allSucceeded && pendingDrainSucceeded;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (!IsUnauthorizedException(ex))
        {
            AppDiagnosticsLog.Record("TraktRatings", $"ReconcileRatingsAsync error: {ex.Message}");
            return false;
        }
    }

    // Audit 2026-12-31 B-H1: returns false when the step failed so SyncAsync
    // does not report success over a silently skipped reconciliation.
    private async Task<bool> ReconcilePlaybackProgressAsync(CancellationToken cancellationToken, TraktLocalSnapshot? prebuiltSnapshot = null)
    {
        if (_personalLibraryRepository is null || _resolvePlaybackFile is null) return true;
        if (prebuiltSnapshot is null && _snapshotBuilder is null) return true;

        try
        {
            var json = await MutateWithAuthRetryAsync(
                token => _dataClient.GetResourceAsync(TraktResourceSpec.PlaybackProgress(), _config.ClientId, token, cancellationToken),
                cancellationToken).ConfigureAwait(false);

            var remoteItems = TraktDataProjections.ParsePlaybackProgress(json);
            if (remoteItems.Count == 0) return true;

            var snapshot = prebuiltSnapshot ?? await _snapshotBuilder!.BuildSnapshotAsync(cancellationToken).ConfigureAwait(false);
            foreach (var item in remoteItems)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (item.TmdbId is <= 0 or > int.MaxValue) continue;
                int tmdbInt = (int)item.TmdbId;

                var kind = item.MediaKind == "EPISODE" ? TraktMediaKind.Episode : TraktMediaKind.Movie;
                TraktIdentity identity = kind == TraktMediaKind.Episode && item.SeasonNumber.HasValue && item.EpisodeNumber.HasValue
                    ? new TraktIdentity(TraktMediaKind.Episode, ShowTmdbId: tmdbInt, SeasonNumber: item.SeasonNumber.Value, EpisodeNumber: item.EpisodeNumber.Value)
                    : new TraktIdentity(TraktMediaKind.Movie, TmdbId: tmdbInt);
                if (!identity.IsValid) continue;

                var match = snapshot.Match(identity);
                if (match.Status != TraktMatchStatus.Matched || match.Candidate is not { } cand || cand.LocalId <= 0)
                    continue;

                var fileInfo = _resolvePlaybackFile(kind, cand.LocalId);
                if (fileInfo is not { MediaFileId: > 0, DurationSeconds: double dur and > 0 } resolved)
                    continue;

                var remotePos = (item.ProgressPercent / 100.0) * dur;
                if (remotePos < 10.0) continue;

                // Review 2026-12-26: a future PausedAt (clock skew) would
                // freeze local resume under the monotonicity guard; clamp.
                var pausedAt = item.PausedAt > _timeProvider.GetUtcNow()
                    ? _timeProvider.GetUtcNow()
                    : item.PausedAt;
                var local = _personalLibraryRepository.GetPlaybackProgress(resolved.MediaFileId);
                if (local is null || pausedAt > local.LastWatchedAt)
                {
                    _personalLibraryRepository.SavePlaybackProgress(resolved.MediaFileId, remotePos, dur, pausedAt);
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (!IsUnauthorizedException(ex))
        {
            AppDiagnosticsLog.Record("TraktPlayback", $"ReconcilePlaybackProgressAsync error: {ex.Message}");
            return false;
        }

        return true;
    }
}

