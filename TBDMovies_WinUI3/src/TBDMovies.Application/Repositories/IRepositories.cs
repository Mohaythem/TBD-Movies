using System;
using System.Collections.Generic;
using TBDMovies.Application.Trakt;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Personal;
using TBDMovies.Domain.Core.Operations;

namespace TBDMovies.Application.Repositories;

public interface IMovieRepository
{
    Movie? GetById(int id);
    Movie? GetByExternalId(string provider, string externalId);
    IReadOnlyList<Movie> ListAll();
    IReadOnlyList<Movie> ListAllIncludingCloud() => ListAll();
    IReadOnlyList<Movie> ListPage(int afterId, int limit);
    int CountAll();
    Movie Create(MovieCatalogData data, DateTimeOffset now);
    Movie UpdateMetadata(int id, MovieCatalogData data, DateTimeOffset now);

    /// <summary>Sets the persisted "review match recommended" flag without touching metadata or timestamps.</summary>
    void SetReviewMatch(int id, bool value);
    void SetCustomDisplayTitle(int id, string? customDisplayTitle);
    void SetCloudOnly(int id, bool isCloudOnly) { }
    void RecordOpened(int id, DateTimeOffset openedAt);
    void Delete(int id);
}

public interface IMediaFileRepository
{
    MediaFile? GetById(int id);
    MediaFile? GetByPath(string path);
    IReadOnlyList<MediaFile> GetByMovieId(int movieId);
    IReadOnlyList<MediaFile> ListAll();
    IReadOnlyList<MediaFile> ListMissing();

    /// <summary>
    /// The ids of movies that have at least one PRESENT media file, in a single query. Library uses this
    /// to compute the "no local file" state for the whole grid without a per-movie query.
    /// </summary>
    IReadOnlySet<int> ListMovieIdsWithPresentFile();

    /// <summary>
    /// How many media files each movie owns, in one query, so the Library grid can show a multi-file
    /// indicator without a per-movie lookup (avoids the ListMovies N+1). Movies with no files are absent.
    /// </summary>
    IReadOnlyDictionary<int, int> CountFilesByMovie();
    MediaFile Add(VerifiedMediaFileFacts facts, int? movieId = null);
    MediaFile LinkToMovie(int id, int movieId);
    MediaFile RefreshVerifiedFacts(int id, VerifiedMediaFileFacts facts);
    MediaFile MarkMissing(int id, DateTimeOffset observedAt);

    /// <summary>
    /// D-A25: mark MISSING only if the row still points at
    /// <paramref name="expectedPath"/> — the path an availability probe
    /// actually checked. A slow probe racing a relink of the same row to a
    /// new path must not mark the NEW path missing. Returns false (no-op)
    /// when the path changed or the row is gone.
    /// </summary>
    bool MarkMissingIfPathUnchanged(int id, string expectedPath, DateTimeOffset observedAt) => false;
    MediaFile Relink(int id, string expectedPath, VerifiedMediaFileFacts facts);
    void Delete(int id);
}

public interface IFileOperationStore
{
    FileOperationRecord? GetById(string id);
    IReadOnlyList<FileOperationRecord> ListHistory(int limit = 50, int offset = 0);
    IReadOnlyList<FileOperationRecord> ListNonterminal();
    FileOperationRecord Create(FileOperationPlan plan, DateTimeOffset now);
    FileOperationRecord Transition(string id, OperationState state, OperationUpdate? update = null);
    FileOperationRecord CommitVerified(string id);
}

public interface IPersonalLibraryRepository
{
    PersonalMovieState GetState(int movieId);
    PersonalMovieState SetPreference(int movieId, PersonalPreference preference, DateTimeOffset now);
    PersonalMovieState ClearPreference(int movieId, DateTimeOffset now);
    PersonalMovieState AddToWatchlist(int movieId, DateTimeOffset now);
    PersonalMovieState RemoveFromWatchlist(int movieId, DateTimeOffset now);
    WatchEvent AddWatchEvent(int movieId, DateTimeOffset watchedAt, DateTimeOffset createdAt);
    WatchEvent DeleteWatchEvent(int eventId);
    IReadOnlyList<WatchEvent> GetWatchEvents(int movieId);
    IReadOnlyList<PersonalMovieSummary> ListMovies(PersonalLibrarySection section, int limit = 100, int offset = 0);

    /// <summary>Every custom list, in creation order, each with its current member count (movies + shows).</summary>
    IReadOnlyList<CustomListRecord> ListCustomLists();

    /// <summary>Every tombstoned custom list (is_deleted = 1), pending remote deletion.</summary>
    IReadOnlyList<CustomListRecord> ListDeletedCustomLists() => [];

    /// <summary>
    /// Creates a custom list and returns its stable id. Throws
    /// <see cref="TBDMovies.Application.DuplicateCustomListNameException" /> when the trimmed name matches an
    /// existing list case-insensitively.
    /// </summary>
    int CreateCustomList(string name, DateTimeOffset now);

    /// <summary>
    /// Renames a custom list. Identity and membership are unchanged. Throws
    /// <see cref="TBDMovies.Application.DuplicateCustomListNameException" /> when another list already uses
    /// the name.
    /// </summary>
    void RenameCustomList(int listId, string name, DateTimeOffset now);

    /// <summary>Deletes a custom list and its membership rows. Media items and other lists are untouched.</summary>
    void DeleteCustomList(int listId);

    /// <summary>Deletes a custom list directly and cascades to all its members and pending actions (used for remote deletions).</summary>
    void DeleteCustomListCascade(int listId);

    /// <summary>Adds a movie to a custom list. Idempotent: a movie already in the list is a no-op.</summary>
    void AddMovieToCustomList(int listId, int movieId, DateTimeOffset now);

    /// <summary>Removes a movie from a custom list. A movie not in the list is a no-op.</summary>
    void RemoveMovieFromCustomList(int listId, int movieId);

    /// <summary>The ids of the custom lists a movie currently belongs to.</summary>
    IReadOnlySet<int> GetCustomListIdsForMovie(int movieId);

    /// <summary>Adds a TV show to a custom list. Idempotent: a show already in the list is a no-op.</summary>
    void AddShowToCustomList(int listId, int showId, DateTimeOffset now);

    /// <summary>Removes a TV show from a custom list. A show not in the list is a no-op.</summary>
    void RemoveShowFromCustomList(int listId, int showId);

    /// <summary>The ids of the custom lists a TV show currently belongs to.</summary>
    IReadOnlySet<int> GetCustomListIdsForShow(int showId);

    /// <summary>The members of a custom list (movies and TV shows), newest membership first.</summary>
    IReadOnlyList<CustomListMember> ListCustomListItems(int listId, int limit = int.MaxValue, int offset = 0);

    /// <summary>The ids of all movies with at least one recorded watch event.</summary>
    IReadOnlySet<int> ListWatchedMovieIds() => new HashSet<int>();

    /// <summary>Returns whether the specified movie has at least one recorded watch event.</summary>
    bool IsMovieWatched(int movieId) => ListWatchedMovieIds().Contains(movieId);

    /// <summary>Creates or links a custom list with a Trakt list identity.</summary>
    int UpsertTraktCustomList(string name, long traktListId, string? traktSlug, DateTimeOffset now, string syncStatus = "SYNCED") => 0;

    /// <summary>
    /// Adds a cloud-only media item (by TMDB ID) to a custom list. When the list is
    /// Trakt-synced and <paramref name="recordPending"/> is true (a local/user add),
    /// a pending ADD is queued in the same transaction so an offline add or an exit
    /// before the immediate push is not lost (audit 2026-12-28 D-B6). The Trakt
    /// sync-pull path passes false: the item came FROM Trakt, queueing an ADD back
    /// would be wasteful churn.
    /// </summary>
    void AddCloudMediaToCustomList(int listId, CustomListMediaKind kind, int tmdbId, DateTimeOffset now, string? title = null, int? year = null, bool recordPending = true) { }

    /// <summary>Removes a cloud-only media item (by TMDB ID) from a custom list.</summary>
    void RemoveCloudMediaFromCustomList(int listId, CustomListMediaKind kind, int tmdbId) { }

    /// <summary>Upserts a local library media item into a custom list with its TMDB ID, upgrading or deduplicating any cloud-only row.</summary>
    void UpsertLocalMediaInCustomList(int listId, CustomListMediaKind kind, int localId, int tmdbId, DateTimeOffset now) { }

    /// <summary>Cleans up duplicate cloud-only rows and links remaining cloud rows to local library media.</summary>
    void DeduplicateCustomListMembers() { }

    /// <summary>Enqueues an offline action into custom_list_pending_actions.</summary>
    void EnqueuePendingAction(int listId, CustomListMediaKind? kind, int? tmdbId, string actionType, DateTimeOffset now) { }

    /// <summary>Gets all pending actions ordered by created_at.</summary>
    IReadOnlyList<CustomListPendingAction> ListPendingActions(int? listId = null) => Array.Empty<CustomListPendingAction>();

    /// <summary>Deletes a pending action by its primary key.</summary>
    void DeletePendingAction(int actionId) { }

    /// <summary>Sets the last_synced_at timestamp on a custom list.</summary>
    void SetListLastSynced(int listId, DateTimeOffset syncedAt) { }

    /// <summary>Lists all local custom lists not yet linked to Trakt.</summary>
    IReadOnlyList<CustomListRecord> ListUnlinkedCustomLists() => Array.Empty<CustomListRecord>();

    /// <summary>Links an existing local custom list with its Trakt identity.</summary>
    void LinkTraktCustomList(int listId, long traktListId, string traktSlug, DateTimeOffset now) { }

    /// <summary>Gets local members of a custom list that have a known TMDB ID.</summary>
    IReadOnlyList<(int MovieOrShowId, CustomListMediaKind Kind, int TmdbId)> ListLocalMembersWithTmdb(int listId) => Array.Empty<(int, CustomListMediaKind, int)>();

    /// <summary>Removes a member from a custom list by TMDB ID directly without queuing a pending action.</summary>
    void RemoveMemberByTmdbDirect(int listId, CustomListMediaKind kind, int tmdbId) { }

    /// <summary>Enqueues an offline action into trakt_pending_watched_actions.</summary>
    void EnqueueTraktPendingWatched(string mediaKind, int tmdbId, int? seasonNumber, int? episodeNumber, DateTimeOffset watchedAt, bool isWatched, DateTimeOffset now) { }

    /// <summary>Lists all pending watched actions ordered by created_at.</summary>
    IReadOnlyList<TraktPendingWatchedAction> ListTraktPendingWatched() => Array.Empty<TraktPendingWatchedAction>();

    /// <summary>Deletes a pending watched action by its primary key.</summary>
    void DeleteTraktPendingWatched(int actionId) { }

    /// <summary>Enqueues an offline action into trakt_pending_watchlist_actions.</summary>
    void EnqueueTraktPendingWatchlist(string mediaKind, int tmdbId, string action, DateTimeOffset now) { }

    /// <summary>Enqueues a batch of offline actions into trakt_pending_watchlist_actions atomically.</summary>
    void EnqueueTraktPendingWatchlistBatch(IReadOnlyList<(string MediaKind, int TmdbId, string Action)> actions, DateTimeOffset now)
    {
        foreach (var a in actions) EnqueueTraktPendingWatchlist(a.MediaKind, a.TmdbId, a.Action, now);
    }

    /// <summary>Deletes pending watchlist actions matching the given media kind and TMDB IDs.</summary>
    void DeleteTraktPendingWatchlistByTmdb(IReadOnlyList<(string MediaKind, int TmdbId)> items) { }

    /// <summary>Lists all pending watchlist actions ordered by created_at.</summary>
    IReadOnlyList<TraktPendingWatchlistAction> ListTraktPendingWatchlist() => Array.Empty<TraktPendingWatchlistAction>();

    /// <summary>Deletes a pending watchlist action by its primary key.</summary>
    void DeleteTraktPendingWatchlist(int actionId) { }

    /// <summary>Clears all pending offline actions from trakt_pending_watched_actions, trakt_pending_watchlist_actions, trakt_pending_rating_actions, and custom_list_pending_actions.</summary>
    void ClearTraktPendingActions() { }

    int? GetPersonalRating(string mediaKind, int mediaId) => null;
    IReadOnlyDictionary<int, int> GetPersonalRatingsByKind(string mediaKind) => new Dictionary<int, int>();
    IReadOnlyDictionary<int, (int Rating, DateTimeOffset RatedAt)> GetPersonalRatingEntriesByKind(string mediaKind)
        => new Dictionary<int, (int Rating, DateTimeOffset RatedAt)>();
    void SetPersonalRating(string mediaKind, int mediaId, int rating, DateTimeOffset now) { }
    void ClearPersonalRating(string mediaKind, int mediaId) { }
    void EnqueueTraktPendingRating(string mediaKind, int tmdbId, int? seasonNumber, int? episodeNumber, int? rating, DateTimeOffset ratedAt, DateTimeOffset now) { }
    IReadOnlyList<TraktPendingRatingAction> ListTraktPendingRatings() => Array.Empty<TraktPendingRatingAction>();
    void DeleteTraktPendingRating(int actionId) { }

    /// <summary>
    /// Monthly activity and watch streaks bucket in <paramref name="timeZone"/>
    /// (default: local zone) as of <paramref name="now"/> (default: UTC now),
    /// matching the diary/scoped-stats local-calendar view. Stored UTC
    /// instants are never modified.
    /// </summary>
    LibraryStatistics GetLibraryStatistics(TimeZoneInfo? timeZone = null, DateTimeOffset? now = null)
        => LibraryStatistics.Empty;

    PlaybackProgressRecord? GetPlaybackProgress(int mediaFileId) => null;
    IReadOnlyDictionary<int, (int PositionSeconds, int DurationSeconds)> ListActiveMoviePlaybackProgress()
        => new Dictionary<int, (int PositionSeconds, int DurationSeconds)>();
    IReadOnlyDictionary<int, double> ListEpisodePlaybackProgressByShow(int showId)
        => new Dictionary<int, double>();
    void SavePlaybackProgress(int mediaFileId, double positionSeconds, double? totalDurationSeconds, DateTimeOffset now) { }
    void ClearPlaybackProgress(int mediaFileId) { }
}

public sealed record PlaybackProgressRecord(
    int MediaFileId,
    double PositionSeconds,
    double? TotalDurationSeconds,
    DateTimeOffset LastWatchedAt);

public sealed record GenreStatItem(string Genre, int Count, double PercentOfMax);

public sealed record MonthlyWatchStatItem(int Year, int Month, int Count, double PercentOfMax);

public sealed record DecadeStatItem(int Decade, int Count, double PercentOfMax);

public sealed record RatingDistributionItem(int Rating, int Count, double PercentOfMax);

public sealed record LibraryStatistics(
    int TotalMovies,
    int LocalMovies,
    int TotalShows,
    int LocalShows,
    int TotalEpisodes,
    int WatchedMovies,
    int WatchedEpisodes,
    long TotalWatchMinutes,
    int TotalFavorites,
    int TotalWatchlist,
    int TotalRatings,
    double AverageRating,
    IReadOnlyList<GenreStatItem> TopGenres,
    IReadOnlyList<MonthlyWatchStatItem> MonthlyActivity,
    int CurrentWatchStreakDays = 0,
    int LongestWatchStreakDays = 0,
    IReadOnlyList<DecadeStatItem>? DecadeBreakdown = null,
    IReadOnlyList<RatingDistributionItem>? RatingDistribution = null)
{
    public IReadOnlyList<DecadeStatItem> DecadeBreakdown { get; init; } =
        DecadeBreakdown ?? Array.Empty<DecadeStatItem>();

    public IReadOnlyList<RatingDistributionItem> RatingDistribution { get; init; } =
        RatingDistribution ?? Array.Empty<RatingDistributionItem>();

    public static LibraryStatistics Empty { get; } = new(
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        Array.Empty<GenreStatItem>(),
        Array.Empty<MonthlyWatchStatItem>(),
        0,
        0,
        Array.Empty<DecadeStatItem>(),
        Array.Empty<RatingDistributionItem>());
}

public interface IWatchHistoryRepository
{
    WatchHistoryEntry AddEpisodeWatchEvent(int episodeId, DateTimeOffset watchedAt, DateTimeOffset createdAt);

    /// <summary>
    /// Atomically marks the given episodes watched, skipping any episode that already has a
    /// watch event (mark-watched-up-to-here / catch-up semantics: idempotent under double-click
    /// or a stale snapshot, unlike <see cref="AddEpisodeWatchEvent"/> rewatch semantics).
    /// Duplicate ids in the input are collapsed. Returns the ids actually inserted, so callers
    /// toast/push only those. One transaction: an unknown episode id rolls the whole batch
    /// back instead of leaving a silent partial batch.
    /// </summary>
    IReadOnlyList<int> AddEpisodeWatchEventsIfUnwatched(
        IReadOnlyCollection<int> episodeIds, DateTimeOffset watchedAt, DateTimeOffset createdAt) =>
        throw new NotSupportedException();

    /// <summary>
    /// Episode id to runtime minutes for every episode with a known positive runtime.
    /// Feeds StatsTimeScopeService.Compute's episodeRuntimeMinutes so EstimatedWatchMinutes
    /// counts episodes instead of silently adding 0 for them.
    /// </summary>
    IReadOnlyDictionary<int, int> GetEpisodeRuntimeMinutes() => new Dictionary<int, int>();

    int AddShowWatchEvents(int showId, DateTimeOffset watchedAt, DateTimeOffset createdAt);
    int AddSeasonWatchEvents(int showId, int seasonNumber, DateTimeOffset watchedAt, DateTimeOffset createdAt) => 0;
    int DeleteEpisodeWatchEvents(int episodeId);
    int DeleteSeasonWatchEvents(int showId, int seasonNumber) => 0;
    IReadOnlyList<WatchHistoryEntry> ListRecent(int limit = 50, int offset = 0);

    /// <summary>
    /// The most recently watched distinct media, newest first: each logical movie (by movie_id) and each
    /// logical TV show (by its parent show_id, so every episode of a show shares one entry) appears once,
    /// represented by its latest watch event, and the list is ordered by that latest event. The raw
    /// watch_events history is untouched; this only collapses the read for "Recently watched", which shows
    /// media, not individual replays. Episodes orphaned from a deleted show cannot be grouped and each
    /// stays distinct.
    /// </summary>
    IReadOnlyList<WatchHistoryEntry> ListRecentlyWatchedMedia(int limit = 50, int offset = 0);
    IReadOnlySet<int> GetWatchedEpisodeIds(int showId);

    /// <summary>The ids of all TV shows with at least one watched episode.</summary>
    IReadOnlySet<int> GetWatchedShowIds() => new HashSet<int>();

    /// <summary>The count of distinct watched episodes per TV show id.</summary>
    IReadOnlyDictionary<int, int> GetWatchedEpisodeCountsByShow() => new Dictionary<int, int>();

    /// <summary>
    /// Removes every watch event - movie, episode and events orphaned by deleted media - and reports
    /// how many rows were deleted. Personal preferences and the watchlist are untouched.
    /// </summary>
    int ClearWatchHistory();
}

public sealed record WatchDiaryEntry(
    long EventId,
    WatchEventMediaKind Kind,
    int? MediaId,
    int? EpisodeId,
    string Title,
    int? Year,
    string? ShowTitle,
    int? SeasonNumber,
    int? EpisodeNumber,
    DateTimeOffset WatchedAt,
    DateTimeOffset CreatedAt,
    bool IsRewatch);

/// <summary>
/// Result of a watch-date edit, carrying the pre-edit timestamp. A caller that syncs the
/// edit to Trakt needs <see cref="PreviousWatchedAt"/> to remove the old play; pushing only
/// the new date adds a second play and the next history pull resurrects the old date locally.
/// </summary>
public sealed record WatchEventDateEditResult(
    WatchDiaryEntry Entry,
    DateTimeOffset PreviousWatchedAt,
    DateTimeOffset NewWatchedAt);

public sealed record WatchEventDeleteResult(
    long EventId,
    WatchEventMediaKind Kind,
    int? MediaId,
    int? EpisodeId,
    DateTimeOffset WatchedAt,
    int RemainingEventCount)
{
    public bool IsStillWatched => RemainingEventCount > 0;
}

public interface IViewingActivityRepository
{
    IReadOnlyList<TBDMovies.Application.Dto.ActiveViewingItem> ListActive(int limit);
    TBDMovies.Application.Dto.ActiveViewingItem RecordSuccessfulPlay(string path, DateTimeOffset startedAt);
    IReadOnlyList<WatchHistoryEntry> ListRecentCompleted(int limit, int offset = 0);

    IReadOnlyList<WatchDiaryEntry> ListWatchDiary(
        int? year = null,
        int? month = null,
        WatchEventMediaKind? kind = null,
        int limit = 500,
        int offset = 0) => Array.Empty<WatchDiaryEntry>();

    IReadOnlyList<int> ListWatchDiaryYears() => Array.Empty<int>();

    WatchDiaryEntry LogRewatch(int movieId, DateTimeOffset watchedAt, DateTimeOffset createdAt) =>
        throw new NotSupportedException();

    WatchDiaryEntry UpdateWatchEventDate(long eventId, DateTimeOffset newDate) =>
        throw new NotSupportedException();

    /// <summary>
    /// Same edit as <see cref="UpdateWatchEventDate"/>, additionally returning the pre-edit
    /// timestamp (read in the same transaction) so a syncing caller can remove the old play.
    /// A date-only <paramref name="newDate"/> (local midnight, as a date picker produces)
    /// keeps the original local time-of-day instead of collapsing to midnight.
    /// </summary>
    WatchEventDateEditResult UpdateWatchEventDateReturningPrevious(long eventId, DateTimeOffset newDate) =>
        throw new NotSupportedException();

    WatchEventDeleteResult DeleteWatchEvent(long eventId) =>
        throw new NotSupportedException();
}

public interface ILibraryMaintenanceRepository
{
    /// <summary>
    /// Empties the local index - movies, media files, metadata, personal state and the whole TV
    /// hierarchy - in one transaction, and reports what was removed. Catalog rows only: not one media
    /// file on disk is touched.
    /// </summary>
    (int Movies, int MediaFiles, int MetadataEntries, int Shows, int Seasons, int Episodes) ClearCatalog();

    /// <summary>
    /// Reclaims SQLite freelist and WAL frames after legacy credential deletion and scrubs any
    /// pre-purge safety backup copies under <c>backups/</c>. Returns true when completed cleanly.
    /// </summary>
    bool ReclaimSecretPages() => true;
}

public interface ISettingsRepository
{
    string? Get(string key);
    void Set(string key, string value, DateTimeOffset updatedAt);
    void Delete(string key);
}

public interface ICatalogUnitOfWork : IDisposable
{
    IMovieRepository Movies { get; }
    IMediaFileRepository MediaFiles { get; }

    /// <summary>The TV half of the catalog, in the same transaction as the movie half.</summary>
    ITvShowRepository TvShows { get; }

    ITvSeasonRepository TvSeasons { get; }

    ITvEpisodeRepository TvEpisodes { get; }

    void Commit();
    void Savepoint(string name) { }
    void ReleaseSavepoint(string name) { }
    void RollbackToSavepoint(string name) { }
}

public interface ICatalogUnitOfWorkFactory
{
    ICatalogUnitOfWork Begin();
    ICatalogUnitOfWork BeginReadOnly() => Begin();
}

public readonly record struct LibrarySnapshotToken(long Catalog, long Personal, long Playback)
{
    public bool Equals(LibrarySnapshotToken other) =>
        Catalog == other.Catalog && Personal == other.Personal && Playback == other.Playback;
    public override int GetHashCode() => HashCode.Combine(Catalog, Personal, Playback);
}

public interface ILibraryRevisionTracker
{
    long CatalogRevision { get; }
    long PersonalRevision { get; }
    long PlaybackRevision { get; }
    LibrarySnapshotToken Snapshot { get; }
    long IncrementCatalog();
    long IncrementPersonal();
    long IncrementPlayback();
    void IncrementAll();
}
