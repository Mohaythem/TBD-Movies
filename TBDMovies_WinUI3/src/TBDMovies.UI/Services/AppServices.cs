using TBDMovies.Application.Contracts;
using TBDMovies.Application.Configuration;
using TBDMovies.Application.Diagnostics;
using TBDMovies.Application.External;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Media.Discovery;
using TBDMovies.Domain.Metadata.Contracts;
using TBDMovies.FileSystem.Discovery;
using TBDMovies.FileSystem.Inspection;
using TBDMovies.FileSystem.Operations;
using TBDMovies.Infrastructure.Persistence;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using TBDMovies.Infrastructure.Metadata.Cache;
using TBDMovies.Infrastructure.Metadata.Tmdb;
using TBDMovies.Infrastructure.Security;
using TBDMovies.Application.Trakt;
using TBDMovies.Infrastructure.Trakt;
using TBDMovies.UI.Models;
using System.Diagnostics;
using System.Text.Json;
using TBDMovies.Application.Playback;
using TBDMovies.FileSystem.Playback;
using TBDMovies.Application.Subtitles;
using TBDMovies.FileSystem.Subtitles;
using TBDMovies.Infrastructure.Subtitles;
using UiLanguage = TBDMovies.Domain.Configuration.UiLanguage;

namespace TBDMovies.UI.Services;

/// <summary>
/// The application's composition root.
/// <para>
/// One place builds the real V1 stack - SQLite catalog, personal library, settings, file discovery,
/// availability inspection and the operation journal - and hands the views the narrow UI action
/// contracts from <c>TBDMovies.Application.Contracts</c>. Views never construct a service or touch a
/// repository, so there is exactly one database location and one migration point.
/// </para>
/// <para>
/// Initialization is lazy and never throws into a view: if the database cannot be opened or migrated
/// the pages fall back to their error state and <see cref="InitializationError" /> carries the reason.
/// </para>
/// </summary>
internal static class AppServices
{
    private static readonly object Gate = new();
    private static volatile bool _initialized;

    /// <summary>
    /// True once the shell has closed. A task that was still running then must not be able to reopen
    /// the database on its way out - that would recreate the write-ahead log the shutdown just
    /// check-pointed away.
    /// </summary>
    private static volatile bool _closed;
    // Review 2026-12-28 must-fix (shutdown claim): exactly one thread runs
    // the shutdown core; concurrent callers wait for it to finish instead of
    // racing the _closed check and double-disposing, or returning early
    // while teardown is still in flight (the update flow exits/launches the
    // installer immediately after Shutdown returns).
    private static int _shutdownClaimed;
    private static int _shutdownOwnerThreadId;
    private static readonly ManualResetEventSlim ShutdownCompleted = new(false);
    private static CloudMetadataHydrator? _cloudHydrator;
    private static CancellationTokenSource? _cloudHydrationCts;
    private static InboundMonitorService? _inboundWatcher;
    private static LocalizedMetadataRepository? _localizedMetadata;

    /// <summary>Why the stack is unavailable, or null when it started normally.</summary>
    private static volatile string? _initializationError;
    public static string? InitializationError { get => _initializationError; private set => _initializationError = value; }

    public static Microsoft.UI.Dispatching.DispatcherQueue? UiDispatcherQueue { get; set; }

    /// <summary>
    /// True when every service below is safe to call. This is a pure flag read: it never
    /// triggers <see cref="Initialize" /> and never takes the initialization lock, so touching
    /// it on the UI thread (e.g. from the MainWindow constructor while startup initialization
    /// runs on a background task) cannot block on, or synchronously perform, the full
    /// migration/service-build. It returns false until background initialization completes;
    /// callers must treat that as "not ready yet", not as a permanent failure.
    /// </summary>
    public static bool IsAvailable =>
        _initialized && InitializationError is null;

    /// <summary>Informational version of the application.</summary>
    public static string Version => System.Reflection.CustomAttributeExtensions
        .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(AppServices).Assembly)?.InformationalVersion ?? "1.0.0";

    /// <summary>Where the local index, journal and settings live. Shown on the Settings page.</summary>
    public static string DataFolder { get; } = ResolveDataFolder();

    internal static string? GetTestDataRoot()
    {
        var testRoot = Environment.GetEnvironmentVariable("TBDMOVIES_TEST_DATA_ROOT");
        return string.IsNullOrWhiteSpace(testRoot) ? null : testRoot;
    }

    private static string ResolveDataFolder()
    {
        // Opt-in data-root override for QA, scale testing and support of the installed Release build.
        // It is inert unless TBDMOVIES_TEST_DATA_ROOT is set to an absolute path, and it never changes the
        // default per-user location. It lets an installed build run against an isolated, disposable data
        // profile without touching the user's real %LOCALAPPDATA%\TBD Movies library.
        var testRoot = GetTestDataRoot();
        if (!string.IsNullOrWhiteSpace(testRoot))
        {
            if (!Path.IsPathFullyQualified(testRoot))
                throw new InvalidOperationException("The test data root must be an absolute path.");
            return Path.GetFullPath(testRoot);
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var targetFolder = Path.Combine(localAppData, "TBD Movies");
        var legacyFolder = Path.Combine(localAppData, "TBDMovies");

        // Audit 2026-12-28 H2: two simultaneous first launches after the
        // legacy->new folder rename could race here: one creates the new
        // folder (and its library) while the other, having already passed the
        // empty-check, recursively deletes it. Serialize the check+move
        // across processes with a named mutex (the instance guard lives
        // inside the folder being moved, so it cannot arbitrate this), and
        // never delete recursively: only a still-empty target directory is
        // removed, re-checked immediately before the move.
        System.Threading.Mutex? migrationMutex = null;
        var migrationMutexHeld = false;
        try
        {
            try
            {
                migrationMutex = new System.Threading.Mutex(false, "Local\\TBDMovies_DataFolderMigration");
                try
                {
                    migrationMutexHeld = migrationMutex.WaitOne(TimeSpan.FromSeconds(30));
                }
                catch (System.Threading.AbandonedMutexException)
                {
                    migrationMutexHeld = true;
                }
            }
            catch (Exception mutexEx) when (mutexEx is not OperationCanceledException)
            {
                // Mutex unavailable (restricted session): fall through to the
                // re-checked, non-recursive move below, which is still safe
                // against deleting a folder another process populated.
                Trace.WriteLine($"[AppServices.ResolveDataFolder] migration mutex unavailable: {mutexEx.GetType().Name}");
            }

            var legacyDb = Path.Combine(legacyFolder, "library.db");
            var targetDb = Path.Combine(targetFolder, "library.db");

            bool legacyHasDb = Directory.Exists(legacyFolder) && File.Exists(legacyDb);
            bool targetNeedsMigration = !Directory.Exists(targetFolder) || (!File.Exists(targetDb) && Directory.GetFileSystemEntries(targetFolder).Length == 0);

            if (legacyHasDb && targetNeedsMigration)
            {
                if (Directory.Exists(targetFolder))
                {
                    // Re-check at delete time and delete non-recursively: if
                    // another process populated the target since the check
                    // above, Directory.Delete throws instead of wiping it,
                    // and the catch below keeps this process on the legacy
                    // folder rather than destroying the new library.
                    if (Directory.GetFileSystemEntries(targetFolder).Length != 0)
                    {
                        return File.Exists(targetDb) ? targetFolder : legacyFolder;
                    }

                    Directory.Delete(targetFolder, recursive: false);
                }

                Directory.Move(legacyFolder, targetFolder);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[AppServices.ResolveDataFolder] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            if (!Directory.Exists(targetFolder) && Directory.Exists(legacyFolder))
            {
                return legacyFolder;
            }
        }
        finally
        {
            if (migrationMutexHeld)
            {
                try { migrationMutex?.ReleaseMutex(); } catch { }
            }
            migrationMutex?.Dispose();
        }

        return targetFolder;
    }

    public static ILibraryUiActions Library => Require(ref _library);

    private static volatile ILibraryRevisionTracker? _revisionTracker;
    private static readonly object RevisionTrackerGate = new();

    // Audit 2026-12-28 M13: unsynchronized ??= let two threads create two
    // trackers, splitting revision reads/increments across instances.
    public static ILibraryRevisionTracker RevisionTracker
    {
        get
        {
            var tracker = _revisionTracker;
            if (tracker is not null) return tracker;
            lock (RevisionTrackerGate)
            {
                return _revisionTracker ??= new LibraryRevisionTracker();
            }
        }
    }

    private static void ReplaceRevisionTracker(ILibraryRevisionTracker? tracker)
    {
        lock (RevisionTrackerGate)
        {
            _revisionTracker = tracker;
        }
    }

    public static LibrarySnapshotToken LibrarySnapshot => _revisionTracker?.Snapshot ?? new LibrarySnapshotToken(0, 0, 0);

    public static long CatalogRevision => _revisionTracker?.CatalogRevision ?? _catalogFactory?.Revision ?? 0;
    public static long PersonalRevision => _revisionTracker?.PersonalRevision ?? 0;
    public static long PlaybackRevision => _revisionTracker?.PlaybackRevision ?? 0;

    private static CatalogUnitOfWorkFactory? _catalogFactory;

    public static IPersonalLibraryUiActions Personal => Require(ref _personal);

    public static IWatchHistoryUiActions WatchHistory => Require(ref _watchHistory);

    public static IImportUiActions Import => Require(ref _import);

    public static IReconciliationUiActions Reconciliation => Require(ref _reconciliation);

    /// <summary>The TV catalog: the shows grid, one show's hierarchy, and an episode's files.</summary>
    public static ITvLibraryUiActions Tv => Require(ref _tv);

    /// <summary>Manual catalog repair: move a movie into a series, or remove an item (file kept on disk).</summary>
    public static ILibraryRepairUiActions Repair => Require(ref _repair);

    public static MediaFileActions MediaFileActions => new(Require(ref _availabilityInspector));

    public static ViewingActivityService ViewingActivity => Require(ref _viewingActivity);
    public static ShowPersonalLibraryService ShowPersonal => Require(ref _showPersonal);
    public static ExternalCsvListImportService CsvImport => Require(ref _csvImport);
    public static PlaybackTrackingService PlaybackTracking => Require(ref _playbackTrackingService);

    public static Task<FileActionResult> PlayMediaFileAsync(string path, CancellationToken token = default) =>
        new TrackedPlaybackActions(MediaFileActions, playedPath => ViewingActivity.RecordSuccessfulPlay(playedPath)).OpenFileAsync(path, token);

    public static IOperationHistoryUiActions History => Require(ref _history);

    public static ISettingsUiActions Settings => Require(ref _settings);

    public static IOrganizationUiActions Organization => Require(ref _organization);

    public static ISubtitleDiscoveryService Subtitles => Require(ref _subtitles);
    public static ISubtitleDownloadClient SubtitleClient => Require(ref _subDlClient);
    public static ISubtitleDownloadService SubtitleDownloader => Require(ref _subtitleDownloader);

    public static IMetadataProvider Metadata => Require(ref _metadataProvider);

    public static IPosterService Poster => Require(ref _posterCache);

    public static string? TryGetCachedPosterPathInMemory(string provider, string reference) =>
        Require(ref _posterCache).TryGetCachedPosterPathInMemory(provider, reference);

    public static InboundMonitorService? InboundWatcher
    {
        get
        {
            if (!IsAvailable) return null;
            return _inboundWatcher;
        }
    }

    public static ILocalizedMetadataStore? LocalizedMetadata
    {
        get
        {
            if (!IsAvailable) return null;
            return _localizedMetadata;
        }
    }

    public static void BumpCatalogRevision() => _revisionTracker?.IncrementAll();

    public static IReadOnlyList<TBDMovies.UI.Models.MovieRecord> LocalizeMovies(IReadOnlyList<TBDMovies.UI.Models.MovieRecord> movies)
    {
        if (movies.Count == 0 || !IsAvailable || _localizedMetadata is null) return movies;
        var isArabic = LocalizationService.CurrentLanguage == TBDMovies.Domain.Configuration.UiLanguage.Arabic;
        var keepForeign = AppSettingsStore.KeepForeignTitlesInEnglish;
        var lang = isArabic ? "ar" : "en";
        var map = _localizedMetadata.GetByType("movie", lang);
        if (map.Count == 0) return movies;

        return movies.Select(m => ApplyMovieLocalization(m, map.TryGetValue(m.Id, out var v) ? v : null, keepForeign, isArabic)).ToArray();
    }

    public static TBDMovies.UI.Models.MovieRecord LocalizeMovie(TBDMovies.UI.Models.MovieRecord movie)
    {
        if (movie.Id <= 0 || !IsAvailable || _localizedMetadata is null) return movie;
        var isArabic = LocalizationService.CurrentLanguage == TBDMovies.Domain.Configuration.UiLanguage.Arabic;
        var keepForeign = AppSettingsStore.KeepForeignTitlesInEnglish;
        var view = _localizedMetadata.GetOne("movie", movie.Id, isArabic ? "ar" : "en");
        return ApplyMovieLocalization(movie, view, keepForeign, isArabic);
    }

    public static IReadOnlyList<TBDMovies.UI.Models.TVShowRecord> LocalizeShows(IReadOnlyList<TBDMovies.UI.Models.TVShowRecord> shows)
    {
        if (shows.Count == 0 || !IsAvailable || _localizedMetadata is null) return shows;
        var isArabic = LocalizationService.CurrentLanguage == TBDMovies.Domain.Configuration.UiLanguage.Arabic;
        var keepForeign = AppSettingsStore.KeepForeignTitlesInEnglish;
        var lang = isArabic ? "ar" : "en";
        var showMap = _localizedMetadata.GetByType("show", lang);
        if (showMap.Count == 0) return shows;

        return shows.Select(s =>
        {
            if (!showMap.TryGetValue(s.Id, out var v)) return s;
            var title = v.ResolveTitle(keepForeign, isArabic, s.OriginalTitle);
            return s with
            {
                Title = string.IsNullOrWhiteSpace(title) ? s.Title : title,
                Overview = string.IsNullOrWhiteSpace(v.Overview) ? s.Overview : v.Overview,
                Tagline = string.IsNullOrWhiteSpace(v.Tagline) ? s.Tagline : v.Tagline,
            };
        }).ToArray();
    }

    public static TBDMovies.UI.Models.TVShowRecord LocalizeShow(TBDMovies.UI.Models.TVShowRecord show)
    {
        if (show.Id <= 0 || !IsAvailable || _localizedMetadata is null) return show;
        var isArabic = LocalizationService.CurrentLanguage == TBDMovies.Domain.Configuration.UiLanguage.Arabic;
        var keepForeign = AppSettingsStore.KeepForeignTitlesInEnglish;
        var lang = isArabic ? "ar" : "en";
        var showView = _localizedMetadata.GetOne("show", show.Id, lang);

        var title = showView?.ResolveTitle(keepForeign, isArabic, show.OriginalTitle);
        var episodeIds = show.Seasons
            .SelectMany(season => season.Episodes)
            .Where(ep => ep.Id > 0)
            .Select(ep => ep.Id)
            .Distinct()
            .ToArray();
        var episodeMap = episodeIds.Length > 0
            ? _localizedMetadata.GetByEntityIds("episode", episodeIds, lang)
            : null;

        var localizedSeasons = show.Seasons.Select(season =>
        {
            var localizedEpisodes = season.Episodes.Select(ep =>
            {
                if (ep.Id <= 0 || episodeMap is null || !episodeMap.TryGetValue(ep.Id, out var ev))
                {
                    return ep;
                }
                return ep with
                {
                    Title = string.IsNullOrWhiteSpace(ev.ActiveTitle) ? ep.Title : ev.ActiveTitle,
                    Overview = string.IsNullOrWhiteSpace(ev.Overview) ? ep.Overview : ev.Overview,
                };
            }).ToArray();

            return season with { Episodes = localizedEpisodes };
        }).ToArray();

        return show with
        {
            Title = string.IsNullOrWhiteSpace(title) ? show.Title : title,
            Overview = string.IsNullOrWhiteSpace(showView?.Overview) ? show.Overview : showView.Overview,
            Tagline = string.IsNullOrWhiteSpace(showView?.Tagline) ? show.Tagline : showView.Tagline,
            Seasons = localizedSeasons,
        };
    }

    private static TBDMovies.UI.Models.MovieRecord ApplyMovieLocalization(
        TBDMovies.UI.Models.MovieRecord movie,
        LocalizedMetadataView? view,
        bool keepForeignTitlesInEnglish,
        bool isArabicUi)
    {
        if (view is null) return movie;
        var title = view.ResolveTitle(keepForeignTitlesInEnglish, isArabicUi, movie.OriginalTitle);
        return movie with
        {
            Title = string.IsNullOrWhiteSpace(title) ? movie.Title : title,
            Overview = string.IsNullOrWhiteSpace(view.Overview) ? movie.Overview : view.Overview,
            Tagline = string.IsNullOrWhiteSpace(view.Tagline) ? movie.Tagline : view.Tagline,
            CollectionName = string.IsNullOrWhiteSpace(view.CollectionName) ? movie.CollectionName : view.CollectionName,
        };
    }

    public static void RefreshInboundWatcher()
    {
        if (_closed || !IsAvailable) return;
        _inboundWatcher?.Configure(
            AppSettingsStore.InboundFolder,
            AppSettingsStore.IsInboundAutoScanEnabled,
            additionalFolders: AppSettingsStore.ConfiguredMediaFolders);
    }

    public static Task<InboundScanResult> RunQuickInboundScanAsync(CancellationToken cancellationToken = default)
    {
        if (_closed || !IsAvailable || _inboundWatcher is null)
        {
            return Task.FromResult(new InboundScanResult(false, 0, 0, 0));
        }

        _inboundWatcher.Configure(
            AppSettingsStore.InboundFolder,
            AppSettingsStore.IsInboundAutoScanEnabled,
            triggerInitialScan: false,
            additionalFolders: AppSettingsStore.ConfiguredMediaFolders);
        return _inboundWatcher.TriggerScanAsync(cancellationToken, raiseEvent: false);
    }

    public static IPosterCacheMaintenance PosterMaintenance => Require(ref _posterCache);

    public static MetadataMatchingService Matching => Require(ref _matching);

    public static MediaFolderScanService MediaFolderScanner => Require(ref _mediaFolderScanner);

    public static TmdbClient TmdbClient => Require(ref _tmdbClient);

    /// <summary>
    /// Raised whenever Trakt synchronization completes or the Trakt coordinator configuration changes.
    /// </summary>
    public static event EventHandler? TraktSyncCompleted;

    /// <summary>
    /// Raised whenever Trakt synchronization transitions out of an active syncing state
    /// (including aborted, offline, or failed sync runs) so UI surfaces can reset progress.
    /// </summary>
    public static event EventHandler? TraktSyncStateChanged;

    #region Trakt Composition Accessors

    public static ITraktUiActions? Trakt => _trakt;
    private static ITraktUiActions? _trakt;

    public static (string ClientId, string RedirectUri) TraktConfig
    {
        get
        {
            var store = _settingsRepository;
            if (store is null) return (TraktDefaults.OfficialClientId, TraktDefaults.DefaultRedirectUri);
            try
            {
                var json = store.Get(SettingsKeys.TraktApiConfig);
                if (!string.IsNullOrWhiteSpace(json))
                {
                    var dto = JsonSerializer.Deserialize<TraktConfigDto>(json, TraktJsonOptions);
                    if (dto is not null && !string.IsNullOrWhiteSpace(dto.ClientId) && !string.IsNullOrWhiteSpace(dto.RedirectUri))
                    {
                        return (dto.ClientId.Trim(), dto.RedirectUri.Trim());
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to parse Trakt config: {ex.Message}");
            }
            return (TraktDefaults.OfficialClientId, TraktDefaults.DefaultRedirectUri);
        }
    }

    public static int? GetPersonalRating(string mediaKind, int mediaId)
    {
        if (mediaId <= 0 || _personalRepo is null) return null;
        try { return _personalRepo.GetPersonalRating(mediaKind, mediaId); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[AppServices.GetPersonalRating] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            return null;
        }
    }

    public static IReadOnlyDictionary<int, int> GetPersonalRatingsByKind(string mediaKind)
    {
        if (_personalRepo is null) return new Dictionary<int, int>();
        try { return _personalRepo.GetPersonalRatingsByKind(mediaKind); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[AppServices.GetPersonalRatingsByKind] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            return new Dictionary<int, int>();
        }
    }

    public static void SetPersonalRating(string mediaKind, int mediaId, int? rating)
    {
        if (mediaId <= 0 || _personalRepo is null) return;
        if (rating.HasValue)
            _personalRepo.SetPersonalRating(mediaKind, mediaId, rating.Value, DateTimeOffset.UtcNow);
        else
            _personalRepo.ClearPersonalRating(mediaKind, mediaId);
    }

    public static IReadOnlyList<UpcomingEpisodeInfo> ListUpcomingEpisodes(int daysAhead = 30, int limit = 24)
    {
        var today = DateTimeOffset.UtcNow.Date;
        var from = new DateTimeOffset(today, TimeSpan.Zero);
        var to = from.AddDays(Math.Max(1, daysAhead));
        var merged = new List<UpcomingEpisodeInfo>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            if (_tvEpisodes is not null)
            {
                foreach (var ep in _tvEpisodes.ListUpcoming(from, to, limit))
                {
                    var key = $"{ep.ShowTitle.Trim()}|{ep.SeasonNumber}|{ep.EpisodeNumber}";
                    if (seenKeys.Add(key))
                        merged.Add(ep);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[AppServices.ListUpcomingEpisodes] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
        }

        try
        {
            var traktItems = _trakt?.GetCalendarEpisodes();
            if (traktItems is { Count: > 0 })
            {
                IReadOnlyList<TBDMovies.Application.Dto.TvShowListItem>? localShows = null;
                try { localShows = Tv.ListShows(); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Trace.WriteLine($"[AppServices.ListUpcomingEpisodes] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
                }

                foreach (var item in traktItems)
                {
                    var airUtc = item.AirDate.UtcDateTime.Date;
                    if (airUtc < today || airUtc > to.UtcDateTime.Date) continue;

                    var key = $"{item.ShowTitle.Trim()}|{item.SeasonNumber}|{item.EpisodeNumber}";
                    if (!seenKeys.Add(key)) continue;

                    var matchedShow = localShows?.FirstOrDefault(s =>
                        string.Equals(s.Title, item.ShowTitle, StringComparison.OrdinalIgnoreCase) &&
                        (!item.ShowYear.HasValue || !s.Year.HasValue || s.Year == item.ShowYear));

                    merged.Add(new UpcomingEpisodeInfo(
                        EpisodeId: 0,
                        ShowId: matchedShow?.Id ?? 0,
                        ShowTitle: matchedShow?.Title ?? item.ShowTitle,
                        ShowYear: matchedShow?.Year ?? item.ShowYear,
                        ShowPosterReference: matchedShow?.PosterReference,
                        ShowBackdropReference: null,
                        SeasonNumber: item.SeasonNumber,
                        EpisodeNumber: item.EpisodeNumber,
                        EpisodeTitle: item.EpisodeTitle,
                        AirDate: item.AirDate,
                        StillReference: null));
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[AppServices.ListUpcomingEpisodes] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
        }

        return merged
            .OrderBy(e => e.AirDate.UtcDateTime.Date)
            .ThenBy(e => e.ShowTitle, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.SeasonNumber)
            .ThenBy(e => e.EpisodeNumber)
            .Take(Math.Max(1, limit))
            .ToArray();
    }

    public static TraktCalendarEpisodeItem? GetCachedCalendarNextEpisode(string showTitle, int? showYear)
    {
        if (string.IsNullOrWhiteSpace(showTitle) || _trakt is null) return null;
        try
        {
            var today = DateTimeOffset.UtcNow.Date;
            return _trakt.GetCalendarEpisodes()
                .Where(e => e.AirDate.UtcDateTime.Date >= today &&
                            string.Equals(e.ShowTitle, showTitle.Trim(), StringComparison.OrdinalIgnoreCase) &&
                            (!showYear.HasValue || !e.ShowYear.HasValue || e.ShowYear == showYear))
                .OrderBy(e => e.AirDate)
                .ThenBy(e => e.SeasonNumber)
                .ThenBy(e => e.EpisodeNumber)
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[AppServices.GetCachedCalendarNextEpisode] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            return null;
        }
    }

    public static LibraryStatistics GetLibraryStatistics()
    {
        if (_personalRepo is null) return LibraryStatistics.Empty;
        try { return _personalRepo.GetLibraryStatistics(); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[AppServices.GetLibraryStatistics] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            return LibraryStatistics.Empty;
        }
    }

    public static (
        TBDMovies.Application.Dto.StorageAnalysisSummary Summary,
        IReadOnlyList<TBDMovies.Application.Dto.DuplicateGroup> LibraryDuplicates,
        IReadOnlyList<TBDMovies.Application.Dto.MediaFileStorageRow> Rows) GetStorageAnalysisSnapshot()
    {
        if (!IsAvailable)
        {
            return (
                TBDMovies.Application.Dto.StorageAnalysisSummary.Empty,
                Array.Empty<TBDMovies.Application.Dto.DuplicateGroup>(),
                Array.Empty<TBDMovies.Application.Dto.MediaFileStorageRow>());
        }

        try
        {
            var connectionString = _connectionString ?? LibraryConnectionString();
            var repo = new StorageAnalysisRepository(connectionString);
            var rows = repo.ReadAllMediaFileRows();
            var dupes = StorageAnalysisService.FindLibraryDuplicates(rows);
            var summary = StorageAnalysisService.BuildStorageAnalysis(rows, dupes);
            return (summary, dupes, rows);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[AppServices.GetStorageAnalysisSnapshot] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            return (
                TBDMovies.Application.Dto.StorageAnalysisSummary.Empty,
                Array.Empty<TBDMovies.Application.Dto.DuplicateGroup>(),
                Array.Empty<TBDMovies.Application.Dto.MediaFileStorageRow>());
        }
    }

    public static TBDMovies.Application.Dto.StorageAnalysisSummary GetStorageAnalysisSummary() =>
        GetStorageAnalysisSnapshot().Summary;

    public static int RemoveDeletedMediaFilesFromCatalog(IReadOnlyList<string> deletedCanonicalPaths)
    {
        if (!IsAvailable || deletedCanonicalPaths is null || deletedCanonicalPaths.Count == 0)
        {
            return 0;
        }

        var connectionString = _connectionString ?? LibraryConnectionString();
        var removed = new StorageAnalysisRepository(connectionString).RemoveDeletedMediaFiles(deletedCanonicalPaths);
        if (removed > 0)
        {
            _revisionTracker?.IncrementCatalog();
        }

        return removed;
    }

    public static IReadOnlyDictionary<int, IReadOnlyList<TBDMovies.Domain.Library.Movies.MediaFile>> ListEpisodeMediaFilesByShow(int showId)
    {
        if (showId <= 0 || _tvEpisodes is null)
            return new Dictionary<int, IReadOnlyList<TBDMovies.Domain.Library.Movies.MediaFile>>();
        try { return _tvEpisodes.ListMediaFilesByShow(showId); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[AppServices.ListEpisodeMediaFilesByShow] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            return new Dictionary<int, IReadOnlyList<TBDMovies.Domain.Library.Movies.MediaFile>>();
        }
    }

    public static double? GetMovieResumeSeconds(int movieId)
    {
        if (movieId <= 0 || _mediaFiles is null || _personalRepo is null) return null;
        try
        {
            var files = _mediaFiles.GetByMovieId(movieId);
            var file = files.FirstOrDefault(f => f.Status == MediaFileStatus.Present)
                ?? files.FirstOrDefault();
            if (file is null) return null;
            var prog = _personalRepo.GetPlaybackProgress(file.Id);
            return prog is { PositionSeconds: >= 10.0 } &&
                   !(prog.TotalDurationSeconds is > 0 && prog.PositionSeconds / prog.TotalDurationSeconds.Value >= 0.80)
                ? prog.PositionSeconds
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[AppServices.GetMovieResumeSeconds] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            return null;
        }
    }

    public static IReadOnlyDictionary<int, double> GetEpisodeResumeSecondsByShow(int showId)
    {
        if (showId <= 0 || !IsAvailable || _personalRepo is null)
            return new Dictionary<int, double>();
        try { return _personalRepo.ListEpisodePlaybackProgressByShow(showId); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[AppServices.GetEpisodeResumeSecondsByShow] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            return new Dictionary<int, double>();
        }
    }

    public static double? GetEpisodeResumeSeconds(int episodeId)
    {
        if (episodeId <= 0 || _tvEpisodes is null || _personalRepo is null) return null;
        try
        {
            var files = _tvEpisodes.ListMediaFiles(episodeId);
            var file = files.FirstOrDefault(f => f.Status == MediaFileStatus.Present) ?? files.FirstOrDefault();
            if (file is null) return null;
            var prog = _personalRepo.GetPlaybackProgress(file.Id);
            return prog is { PositionSeconds: >= 10.0 } &&
                   !(prog.TotalDurationSeconds is > 0 && prog.PositionSeconds / prog.TotalDurationSeconds.Value >= 0.80)
                ? prog.PositionSeconds
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[AppServices.GetEpisodeResumeSeconds] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            return null;
        }
    }

    public static string FormatResumeTimestamp(double seconds)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return ts.TotalHours >= 1
            ? ts.ToString(@"h\:mm\:ss", System.Globalization.CultureInfo.InvariantCulture)
            : ts.ToString(@"m\:ss", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static (int MediaFileId, double? DurationSeconds)? ResolvePlaybackFileForTrakt(TraktMediaKind kind, int localId)
    {
        if (localId <= 0) return null;
        try
        {
            if (kind == TraktMediaKind.Movie && _mediaFiles is not null && _movies is not null)
            {
                var files = _mediaFiles.GetByMovieId(localId);
                var file = files.FirstOrDefault(f => f.Status == MediaFileStatus.Present)
                    ?? files.FirstOrDefault();
                if (file is null) return null;
                var runtimeMin = _movies.GetById(localId)?.RuntimeMinutes;
                return (file.Id, runtimeMin is > 0 ? runtimeMin.Value * 60.0 : null);
            }

            if (kind == TraktMediaKind.Episode && _tvEpisodes is not null)
            {
                var files = _tvEpisodes.ListMediaFiles(localId);
                var file = files.FirstOrDefault(f => f.Status == MediaFileStatus.Present) ?? files.FirstOrDefault();
                if (file is null) return null;
                var runtimeMin = _tvEpisodes.GetById(localId)?.RuntimeMinutes;
                return (file.Id, runtimeMin is > 0 ? runtimeMin.Value * 60.0 : null);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[AppServices.ResolvePlaybackFileForTrakt] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
        }
        return null;
    }

    public static int? GetMovieTmdbId(int movieId)
    {
        if (movieId <= 0 || _movies is null) return null;
        try
        {
            var movie = _movies.GetById(movieId);
            if (movie is not null && string.Equals(movie.Provider, "tmdb", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(movie.ExternalId, out var tmdbId) && tmdbId > 0)
            {
                return tmdbId;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[AppServices.GetMovieTmdbId] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
        }
        return null;
    }

    public static int? GetShowTmdbId(int showId)
    {
        if (showId <= 0 || _tvShows is null) return null;
        try
        {
            var show = _tvShows.GetById(showId);
            if (show is not null && string.Equals(show.Provider, "tmdb", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(show.ExternalId, out var tmdbId) && tmdbId > 0)
            {
                return tmdbId;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[AppServices.GetShowTmdbId] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
        }
        return null;
    }

    public static int? FindMovieIdByTmdb(int tmdbId)
    {
        if (tmdbId <= 0 || _movies is null) return null;
        try
        {
            var externalId = tmdbId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var movie = _movies.GetByExternalId("TMDB", externalId)
                ?? _movies.GetByExternalId("tmdb", externalId);
            if (movie is not null && movie.Id > 0) return movie.Id;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[AppServices.FindMovieIdByTmdb] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
        }
        return null;
    }

    public static int? FindShowIdByTmdb(int tmdbId)
    {
        if (tmdbId <= 0 || _tvShows is null) return null;
        try
        {
            var tmdbStr = tmdbId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var show = _tvShows.GetByExternalId("TMDB", tmdbStr)
                ?? _tvShows.GetByExternalId("tmdb", tmdbStr);
            if (show is not null && show.Id > 0) return show.Id;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[AppServices.FindShowIdByTmdb] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
        }
        return null;
    }

    public static int? EnsureCloudMovie(MovieRecord cloudMovie)
    {
        if (_closed || _catalogFactory is null || string.IsNullOrWhiteSpace(cloudMovie.ExternalId) || string.IsNullOrWhiteSpace(cloudMovie.Title))
        {
            return null;
        }

        var externalId = cloudMovie.ExternalId.Trim();
        try
        {
            var readHit = _movies?.GetByExternalId("TMDB", externalId) ?? _movies?.GetByExternalId("tmdb", externalId);
            if (readHit is not null)
            {
                if (readHit.MetadataStatus == TBDMovies.Domain.Library.Movies.MetadataStatus.Pending)
                {
                    _cloudHydrator?.Enqueue(isShow: false, readHit.Id);
                }
                return readHit.Id;
            }

            using var uow = _catalogFactory.Begin();
            var existing = uow.Movies.GetByExternalId("TMDB", externalId)
                ?? uow.Movies.GetByExternalId("tmdb", externalId);
            if (existing is not null)
            {
                if (existing.MetadataStatus == TBDMovies.Domain.Library.Movies.MetadataStatus.Pending)
                {
                    _cloudHydrator?.Enqueue(isShow: false, existing.Id);
                }
                return existing.Id;
            }

            int? runtimeMinutes = null;
            if (!string.IsNullOrWhiteSpace(cloudMovie.Runtime))
            {
                var digits = new string(cloudMovie.Runtime.TakeWhile(char.IsDigit).ToArray());
                if (int.TryParse(digits, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var mins) && mins > 0)
                {
                    runtimeMinutes = mins;
                }
            }

            var overview = string.IsNullOrWhiteSpace(cloudMovie.Overview) ? null : cloudMovie.Overview.Trim();
            var status = overview is null
                ? TBDMovies.Domain.Library.Movies.MetadataStatus.Pending
                : TBDMovies.Domain.Library.Movies.MetadataStatus.Ready;

            var data = new TBDMovies.Domain.Library.Movies.MovieCatalogData(
                provider: "TMDB",
                externalId: externalId,
                title: cloudMovie.Title.Trim(),
                originalTitle: string.IsNullOrWhiteSpace(cloudMovie.OriginalTitle) ? null : cloudMovie.OriginalTitle.Trim(),
                year: cloudMovie.Year is >= 1888 and <= 2100 ? cloudMovie.Year : null,
                overview: overview,
                genres: cloudMovie.Genres is { Count: > 0 } ? System.Collections.Immutable.ImmutableArray.CreateRange(cloudMovie.Genres) : System.Collections.Immutable.ImmutableArray<string>.Empty,
                runtimeMinutes: runtimeMinutes,
                rating: cloudMovie.Rating is >= 0 and <= 10 ? cloudMovie.Rating : null,
                posterReference: string.IsNullOrWhiteSpace(cloudMovie.PosterReference) ? null : cloudMovie.PosterReference.Trim(),
                metadataStatus: status,
                backdropReference: string.IsNullOrWhiteSpace(cloudMovie.BackdropReference) ? null : cloudMovie.BackdropReference.Trim(),
                tagline: string.IsNullOrWhiteSpace(cloudMovie.Tagline) ? null : cloudMovie.Tagline.Trim(),
                collectionId: cloudMovie.CollectionId,
                collectionName: cloudMovie.CollectionName);

            var created = uow.Movies.Create(data, DateTimeOffset.UtcNow);
            uow.Movies.SetCloudOnly(created.Id, true);
            if (_closed) return null;
            uow.Commit();
            if (status == TBDMovies.Domain.Library.Movies.MetadataStatus.Pending)
            {
                _cloudHydrator?.Enqueue(isShow: false, created.Id);
            }
            return created.Id;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[AppServices.EnsureCloudMovie] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            return null;
        }
    }

    public static int? EnsureCloudShow(TVShowRecord cloudShow)
    {
        if (_closed || _catalogFactory is null || string.IsNullOrWhiteSpace(cloudShow.ExternalId) || string.IsNullOrWhiteSpace(cloudShow.Title))
        {
            return null;
        }

        var externalId = cloudShow.ExternalId.Trim();
        try
        {
            var readHit = _tvShows?.GetByExternalId("TMDB", externalId) ?? _tvShows?.GetByExternalId("tmdb", externalId);
            if (readHit is not null)
            {
                if (readHit.MetadataStatus == TBDMovies.Domain.Library.Movies.MetadataStatus.Pending)
                {
                    _cloudHydrator?.Enqueue(isShow: true, readHit.Id);
                }
                return readHit.Id;
            }

            using var uow = _catalogFactory.Begin();
            var existing = uow.TvShows.GetByExternalId("TMDB", externalId)
                ?? uow.TvShows.GetByExternalId("tmdb", externalId);
            if (existing is not null)
            {
                if (existing.MetadataStatus == TBDMovies.Domain.Library.Movies.MetadataStatus.Pending)
                {
                    _cloudHydrator?.Enqueue(isShow: true, existing.Id);
                }
                return existing.Id;
            }

            var overview = string.IsNullOrWhiteSpace(cloudShow.Overview) ? null : cloudShow.Overview.Trim();
            var status = overview is null
                ? TBDMovies.Domain.Library.Movies.MetadataStatus.Pending
                : TBDMovies.Domain.Library.Movies.MetadataStatus.Ready;

            var data = new TBDMovies.Domain.Library.Shows.TvShowCatalogData(
                provider: "TMDB",
                externalId: externalId,
                title: cloudShow.Title.Trim(),
                originalTitle: string.IsNullOrWhiteSpace(cloudShow.OriginalTitle) ? null : cloudShow.OriginalTitle.Trim(),
                year: cloudShow.Year is >= 1888 and <= 2100 ? cloudShow.Year : null,
                overview: overview,
                genres: cloudShow.Genres is { Count: > 0 } ? System.Collections.Immutable.ImmutableArray.CreateRange(cloudShow.Genres) : System.Collections.Immutable.ImmutableArray<string>.Empty,
                posterReference: string.IsNullOrWhiteSpace(cloudShow.PosterReference) ? null : cloudShow.PosterReference.Trim(),
                metadataStatus: status,
                rating: cloudShow.Rating is >= 0 and <= 10 ? cloudShow.Rating : null,
                backdropReference: string.IsNullOrWhiteSpace(cloudShow.BackdropReference) ? null : cloudShow.BackdropReference.Trim(),
                tagline: string.IsNullOrWhiteSpace(cloudShow.Tagline) ? null : cloudShow.Tagline.Trim());

            // A same-sort-title row is not automatically this show (different year/remake):
            // adopt an unmatched row only when both years are known and equal, attaching the
            // provider identity in this same unit of work. Without that evidence, refuse -
            // returning the row would aim this show's watch/rate/relink actions at another
            // series, and the sort-title unique index forbids a second row beside it.
            var bySort = uow.TvShows.GetBySortTitle(data.SortTitle);
            switch (CloudShowIdentityPolicy.Classify(bySort, externalId, data.Year))
            {
                case CloudShowIdentityPolicy.SortTitleMatch.AlreadyIdentified:
                    if (bySort!.MetadataStatus != TBDMovies.Domain.Library.Movies.MetadataStatus.Ready)
                    {
                        _cloudHydrator?.Enqueue(isShow: true, bySort.Id);
                    }
                    return bySort.Id;
                case CloudShowIdentityPolicy.SortTitleMatch.AdoptUnmatched:
                {
                    var local = bySort!.Data;
                    var adopted = new TBDMovies.Domain.Library.Shows.TvShowCatalogData(
                        provider: "TMDB",
                        externalId: externalId,
                        title: local.Title,
                        originalTitle: local.OriginalTitle,
                        year: local.Year,
                        overview: local.Overview,
                        genres: local.Genres,
                        posterReference: local.PosterReference,
                        // Adoption attaches a TMDB identity to a typically
                        // NeedsMatch/Failed row; keeping that status would
                        // leave it un-hydrated with sparse fields forever.
                        metadataStatus: local.MetadataStatus == TBDMovies.Domain.Library.Movies.MetadataStatus.Ready
                            ? TBDMovies.Domain.Library.Movies.MetadataStatus.Ready
                            : TBDMovies.Domain.Library.Movies.MetadataStatus.Pending,
                        rating: local.Rating,
                        backdropReference: local.BackdropReference,
                        tagline: local.Tagline);
                    uow.TvShows.UpdateMetadata(bySort.Id, adopted, DateTimeOffset.UtcNow);
                    uow.TvShows.RegisterAlias(bySort.Id, data.SortTitle, DateTimeOffset.UtcNow);
                    if (_closed) return null;
                    uow.Commit();
                    if (local.MetadataStatus != TBDMovies.Domain.Library.Movies.MetadataStatus.Ready)
                    {
                        _cloudHydrator?.Enqueue(isShow: true, bySort.Id);
                    }
                    return bySort.Id;
                }
                case CloudShowIdentityPolicy.SortTitleMatch.Reject:
                    Trace.WriteLine(
                        $"[AppServices.EnsureCloudShow] Sort-title owner {bySort!.Id} is not TMDB {externalId}; refusing to adopt or duplicate it.");
                    return null;
            }

            var created = uow.TvShows.Create(data, DateTimeOffset.UtcNow);
            uow.TvShows.SetCloudOnly(created.Id, true);
            uow.TvShows.RegisterAlias(created.Id, data.SortTitle, DateTimeOffset.UtcNow);
            if (_closed) return null;
            uow.Commit();
            if (status == TBDMovies.Domain.Library.Movies.MetadataStatus.Pending)
            {
                _cloudHydrator?.Enqueue(isShow: true, created.Id);
            }
            return created.Id;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[AppServices.EnsureCloudShow] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            return null;
        }
    }

    private static int? EnsureCloudMediaFromTrakt(TraktMediaKind kind, int tmdbId, string title, int? year)
    {
        if (tmdbId <= 0 || string.IsNullOrWhiteSpace(title)) return null;
        var extId = tmdbId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return kind == TraktMediaKind.Show
            ? EnsureCloudShow(new TVShowRecord(0, title, year ?? 0, [], string.Empty, [], ExternalId: extId))
            : EnsureCloudMovie(new MovieRecord(0, title, year ?? 0, string.Empty, 0, [], string.Empty, HasLocalFile: false, ExternalId: extId));
    }

    private static void TriggerCloudHydration()
    {
        CloudMetadataHydrator? hydrator;
        CancellationToken token;
        lock (Gate)
        {
            if (_closed || _cloudHydrator is null || _tmdbClient is not { IsConfigured: true } || _cloudHydrationCts is null || _cloudHydrationCts.IsCancellationRequested)
            {
                return;
            }

            hydrator = _cloudHydrator;
            token = _cloudHydrationCts.Token;
        }

        _ = Task.Run(() => hydrator.DrainAsync(token), token);
    }

    public static ITraktLocalSnapshotBuilder? TraktLocalSnapshot => _traktLocalSnapshot;
    private static ITraktLocalSnapshotBuilder? _traktLocalSnapshot;

    public static ITraktProjectionService? TraktProjection => _traktProjection;
    private static ITraktProjectionService? _traktProjection;

    private static TraktAuthClient? _traktAuthClient;
    private static TraktAuthService? _traktAuthService;
    private static TraktDataClient? _traktDataClient;
    private static TraktSyncService? _traktSyncService;
    private static readonly SemaphoreSlim TraktReconfigGate = new(1, 1);
    private static readonly JsonSerializerOptions TraktJsonOptions = new() { PropertyNameCaseInsensitive = true };

    private sealed record TraktConfigDto(string ClientId, string RedirectUri);

    #endregion

    /// <summary>
    /// The raw settings table, for the UI's own configuration - the scan folders and the user's
    /// custom lists - which the application contracts do not model. Same database, same lifetime.
    /// </summary>
    public static ISettingsRepository SettingsStore => Require(ref _settingsRepository);

    /// <summary>
    /// The registered files that were not found on disk. Check Library reports these, and a missing
    /// file deliberately stays registered - it is a reported issue, never a deletion.
    /// </summary>
    public static IReadOnlyList<MediaFile> MissingMediaFiles() => Require(ref _mediaFiles).ListMissing();
    public static IReadOnlyList<MediaFile> MediaFilesForMovie(int movieId) => Require(ref _mediaFiles).GetByMovieId(movieId);

    public static void MarkMediaFileMissing(int mediaFileId) =>
        Require(ref _mediaFiles).MarkMissing(mediaFileId, DateTimeOffset.UtcNow);

    /// <summary>
    /// D-A25: probe-persist variant — only marks the row MISSING if it still
    /// points at the probed path (a relink during the probe wins).
    /// </summary>
    public static bool MarkMediaFileMissingIfPathUnchanged(int mediaFileId, string probedPath) =>
        Require(ref _mediaFiles).MarkMissingIfPathUnchanged(mediaFileId, probedPath, DateTimeOffset.UtcNow);

    /// <summary>
    /// Whether the storage root that holds <paramref name="path" /> is currently reachable. A registered
    /// file keeps its persisted PRESENT status while its drive is disconnected (the availability contract
    /// never persists a false MISSING); the UI calls this off the UI thread to avoid presenting such a
    /// file as affirmatively available. Returns true when the store is unavailable, so nothing is
    /// downgraded before the library is ready.
    /// </summary>
    public static (int Season, int Episode)? InferSeasonEpisode(string? fileNameOrPath) =>
        MediaDiscoveryService.InferSeasonEpisode(fileNameOrPath);

    public static bool IsStorageAvailable(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var inspector = _availabilityInspector;
        var available = inspector is null || inspector.IsStorageAvailable(path);
        token.ThrowIfCancellationRequested();
        return available;
    }

    /// <summary>
    /// The subset of <paramref name="paths" /> whose storage root is currently unreachable. Availability
    /// is probed once per distinct root, so many media files on one drive cost one probe. Safe to call
    /// off the UI thread. Returns an empty set when the library is not ready, so nothing is downgraded
    /// before startup completes. This is the shared availability-truth primitive for list surfaces.
    /// </summary>
    public static IReadOnlySet<string> UnavailableStoragePaths(IEnumerable<string> paths, CancellationToken token = default)
    {
        var unavailable = new HashSet<string>(StringComparer.Ordinal);
        var inspector = _availabilityInspector;
        if (inspector is null) return unavailable;

        var rootAvailable = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(path)) continue;
            var root = StorageRootKey(path);
            if (!rootAvailable.TryGetValue(root, out var available))
            {
                available = inspector.IsStorageAvailable(path);
                token.ThrowIfCancellationRequested();
                rootAvailable[root] = available;
            }

            if (!available) unavailable.Add(path);
        }

        return unavailable;
    }

    private static string StorageRootKey(string path)
    {
        try
        {
            var root = System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(path));
            return string.IsNullOrEmpty(root) ? path : root;
        }
        catch
        {
            return path;
        }
    }

    /// <summary>
    /// Fast-path read of theme and language preferences directly from the database using an isolated,
    /// read-only connection without waiting for the full composition root or acquiring Gate lock.
    /// Falls back safely to defaults (Dark, English) if database is missing, corrupted, or not yet migrated.
    /// </summary>
    public static (AppTheme Theme, UiLanguage Language) RestorePreferencesFast() =>
        StartupPreferences.RestoreFast(DataFolder);

    /// <summary>Stores the chosen theme. A settings failure must not undo the user's visible choice.</summary>
    public static void PersistTheme(AppTheme theme)
    {
        try
        {
            if (IsAvailable)
            {
                Settings.SetUiTheme(theme switch
                {
                    AppTheme.Light => TBDMovies.Domain.Configuration.UiTheme.Light,
                    _ => TBDMovies.Domain.Configuration.UiTheme.Dark,
                });
            }
        }
        catch (Exception ex)
        {
            TBDMovies.Application.Diagnostics.SecurityDiagnostics.Record(
                "AppServices",
                $"Failed to persist theme preference: {ex.GetType().Name}: {ex.Message}",
                DataFolder);
        }
    }

    /// <summary>Stores the chosen language, same rule as <see cref="PersistTheme" />.</summary>
    public static void PersistLanguage(UiLanguage language)
    {
        try
        {
            if (IsAvailable)
            {
                Settings.SetUiLanguage(language == UiLanguage.Arabic
                    ? UiLanguage.Arabic
                    : UiLanguage.English);
            }
        }
        catch (Exception ex)
        {
            TBDMovies.Application.Diagnostics.SecurityDiagnostics.Record(
                "AppServices",
                $"Failed to persist language preference: {ex.GetType().Name}: {ex.Message}",
                DataFolder);
        }
    }

    private static LibraryService? _library;
    private static LibraryService? _personal;
    private static WatchHistoryService? _watchHistory;
    private static ViewingActivityService? _viewingActivity;
    private static ShowPersonalLibraryService? _showPersonal;
    private static ExternalCsvListImportService? _csvImport;
    private static IShowPersonalRepository? _showPersonalRepo;
    private static PlaybackTrackingService? _playbackTrackingService;
    private static ImportService? _import;
    private static MediaFolderScanService? _mediaFolderScanner;
    private static ReconciliationService? _reconciliation;
    private static OperationHistoryService? _history;
    private static SettingsService? _settings;
    private static OrganizationService? _organization;
    private static TvLibraryService? _tv;
    private static SettingsRepository? _settingsRepository;
    private static IMovieRepository? _movies;
    private static IMediaFileRepository? _mediaFiles;
    private static ITvShowRepository? _tvShows;
    private static ITvSeasonRepository? _tvSeasons;
    private static ITvEpisodeRepository? _tvEpisodes;
    private static string? _connectionString;
    private static IAvailabilityInspector? _availabilityInspector;
    private static DiskPosterCache? _posterCache;
    private static TmdbClient? _tmdbClient;
    private static IMetadataProvider? _metadataProvider;
    private static MetadataMatchingService? _matching;
    private static ILibraryRepairUiActions? _repair;
    private static IPersonalLibraryRepository? _personalRepo;
    private static IWatchHistoryRepository? _watchHistoryRepo;
    private static SubtitleDiscoveryService? _subtitles;
    private static SubDlClient? _subDlClient;
    private static SubtitleDownloadService? _subtitleDownloader;

    /// <summary>
    /// The two objects that own a resource rather than a connection string: the journal store holds a
    /// SQLite connection for the process lifetime and the coordinator wraps it. They are kept here so
    /// <see cref="Shutdown" /> can close them.
    /// </summary>
    private static FileOperationStore? _operationStore;
    private static FileOperationCoordinator? _coordinator;

    /// <summary>
    /// The process-wide owner of this library database. It is taken before migration or recovery can
    /// touch the file, so a second TBDMovies process cannot run the destructive startup path against the
    /// same database. Held for the session and released in <see cref="Shutdown" />.
    /// </summary>
    private static LibraryInstanceGuard? _instanceGuard;

    /// <summary>When the last failed attempt happened, so a retry does not run on every property read.</summary>
    private static DateTimeOffset _lastFailure = DateTimeOffset.MinValue;

    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Opens and migrates the database, then builds the services. Safe to call repeatedly.
    /// <para>
    /// A failure is not final: nothing is marked initialized, the half-built objects are disposed and
    /// the next call - the Library page's Retry button, or simply navigating again - attempts the whole
    /// thing once more. <see cref="RetryDelay" /> keeps that from turning a locked database into an
    /// attempt on every property read. Services are published only once every one of them is built, so
    /// a failed attempt can never leave a partial stack behind.
    /// </para>
    /// </summary>
    public static string LibraryConnectionString() =>
        new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(DataFolder, "library.db")
        }.ToString();

    /// <summary>
    /// Serializes whole-database maintenance: backup, restore (which swaps the database file),
    /// and the Settings clears. Without one shared gate a clear confirmed while a restore runs
    /// executes against whichever file is live mid-swap - wiping the restored library or being
    /// silently lost - while both operations report success. The Settings page additionally
    /// claims a single UI slot across the same operations so the user is never offered a
    /// second confirmation while one is running; this gate is the defense in depth for any
    /// other caller (e.g. the startup weekly backup). Callers run on background threads.
    /// </summary>
    private static readonly SemaphoreSlim DbMaintenanceGate = new(1, 1);

    /// <summary>
    /// True while a whole-database maintenance operation (backup/restore/clear) holds
    /// <see cref="DbMaintenanceGate" />. The update flow consults this before exiting for the
    /// installer: exiting mid-restore/clear is exactly what the gate exists to prevent, and the
    /// modal update dialog does not stop a maintenance operation already running behind it.
    /// Best-effort snapshot (the gate can be claimed a moment later); the Settings claim that
    /// starts maintenance also disables its own buttons, so this closes the practical window.
    /// </summary>
    public static bool IsDbMaintenanceBusy => DbMaintenanceGate.CurrentCount == 0;

    private static T WithDbMaintenanceGate<T>(Func<T> operation)
    {
        DbMaintenanceGate.Wait();
        try
        {
            // Audit 2026-12-28 H1 (narrow): an operation that was queued
            // behind shutdown's bounded gate wait must not run against the
            // database after shutdown released the pool/instance guard.
            if (_closed)
            {
                throw new InvalidOperationException("The application is shutting down.");
            }

            return operation();
        }
        finally
        {
            DbMaintenanceGate.Release();
        }
    }

    public static string CreateDatabaseBackup(string label = "manual") =>
        WithDbMaintenanceGate(() =>
            TBDMovies.Infrastructure.Persistence.DatabaseSafetyBackup.CreateVerifiedBackup(LibraryConnectionString(), label));

    public static string? EnsureWeeklyDatabaseBackupIfDue() =>
        WithDbMaintenanceGate(() =>
            TBDMovies.Infrastructure.Persistence.DatabaseSafetyBackup.EnsureWeeklyBackupIfDue(LibraryConnectionString()));

    public static bool IsBackupWithinSafeDirectory(string backupPath) =>
        TBDMovies.Infrastructure.Persistence.DatabaseSafetyBackup.IsWithinBackupDirectory(backupPath, LibraryConnectionString());

    public static void RestoreDatabaseBackup(string backupPath) =>
        WithDbMaintenanceGate<object?>(() =>
        {
            var connectionString = LibraryConnectionString();
            TBDMovies.Infrastructure.Persistence.DatabaseSafetyBackup.RestoreFromBackup(backupPath, connectionString);
            new DatabaseMigrator(connectionString).Migrate();
            // Audit 2026-12-28 M7: the in-memory cloud-poster map must not
            // resurrect pre-restore entries into the restored database.
            AppSettingsStore.InvalidateCloudPosterCache();
            _revisionTracker?.IncrementAll();
            return null;
        });

    /// <summary>Clear-library under the same gate as restore/backup; see <see cref="DbMaintenanceGate" />.</summary>
    public static TBDMovies.Application.Dto.ClearLibraryDataResult ClearLibraryData() =>
        WithDbMaintenanceGate(() =>
        {
            var result = Settings.ClearLibraryData();
            // Audit 2026-12-28 M7: see RestoreDatabaseBackup.
            AppSettingsStore.InvalidateCloudPosterCache();
            return result;
        });

    /// <summary>Clear-history under the same gate as restore/backup; see <see cref="DbMaintenanceGate" />.</summary>
    public static int ClearWatchHistory() =>
        WithDbMaintenanceGate(() => WatchHistory.ClearWatchHistory());

    public static IReadOnlyList<TBDMovies.Infrastructure.Persistence.DatabaseBackupSummary> ListDatabaseBackups() =>
        TBDMovies.Infrastructure.Persistence.DatabaseSafetyBackup.ListBackups(LibraryConnectionString());

    /// <summary>
    /// Claims process-wide ownership of the library before any window is shown. Returns false when
    /// another TBDMovies process already owns it, so the caller can refuse to open a second, empty
    /// window instead of building one that can never load data. Acquires the same guard
    /// <see cref="Initialize" /> would, so a claimed instance initializes normally afterwards.
    /// </summary>
    public static bool TryClaimSingleInstance()
    {
        lock (Gate)
        {
            if (_closed) return false;
            if (_instanceGuard is not null) return true;
            Directory.CreateDirectory(DataFolder);
            _instanceGuard = LibraryInstanceGuard.TryAcquire(LibraryConnectionString());
            return _instanceGuard is not null;
        }
    }

    public static void Initialize()
    {
        var shouldNotifyTrakt = false;
        DiskPosterCache? posterCacheToWarm = null;
        lock (Gate)
        {
            if (_closed || _initialized || DateTimeOffset.UtcNow - _lastFailure < RetryDelay)
            {
                return;
            }

            FileOperationStore? operations = null;
            FileOperationCoordinator? coordinator = null;

            try
            {
                Directory.CreateDirectory(DataFolder);
                var connectionString = LibraryConnectionString();
                _connectionString = connectionString;

                // Become the single owner of this library before anything touches it. If another TBDMovies
                // process already owns it, do not migrate or recover: a second recovery pass over the same
                // journal can mark an in-flight file operation Failed while the first process is still
                // copying. This is a throttled, non-final refusal; the next attempt succeeds once the
                // other process releases the library.
                _instanceGuard ??= LibraryInstanceGuard.TryAcquire(connectionString);
                if (_instanceGuard is null)
                {
                    InitializationError = LocalizationService.Text("LibraryInUse");
                    _lastFailure = DateTimeOffset.UtcNow;
                    return;
                }

                var dbPath = Path.Combine(DataFolder, "library.db");
                var dbExistedBeforeMigrate = File.Exists(dbPath) && new FileInfo(dbPath).Length > 0;
                // Heal an interrupted restore (journal/.pre-restore orphans) before
                // migrating, while we hold the single-instance guard: a crash mid-
                // restore must roll back or retain the snapshot, never migrate over
                // a half-swapped database.
                DatabaseSafetyBackup.ReconcileInterruptedRestore(connectionString);
                new DatabaseMigrator(connectionString).Migrate();

                var revisionTracker = new LibraryRevisionTracker();
                ReplaceRevisionTracker(revisionTracker);

                var catalogFactory = new CatalogUnitOfWorkFactory(connectionString, tracker: revisionTracker);
                IMovieRepository movies = new UnitOfWorkMovieRepository(catalogFactory);
                IMediaFileRepository mediaFiles = new UnitOfWorkMediaFileRepository(catalogFactory);
                var personal = new PersonalLibraryRepository(connectionString, tracker: revisionTracker);
                var settingsRepository = new SettingsRepository(connectionString);
                var maintenance = new LibraryMaintenanceRepository(connectionString, tracker: revisionTracker);
                var testRoot = GetTestDataRoot();
                var subDlCredentialStore = new WindowsSubDlCredentialStore(
                    isolatedProfileRoot: testRoot,
                    settings: settingsRepository);
                var dpapiPurged = MigrateLegacyDpapiCredentials(settingsRepository, subDlCredentialStore, testRoot);
                operations = new FileOperationStore(connectionString);
                coordinator = new FileOperationCoordinator(operations);
                RecoverInterruptedOperations(operations, coordinator, settingsRepository);

                var posterFolder = Path.Combine(DataFolder, "Posters");
                var posterCache = new DiskPosterCache(posterFolder);
                var credentialStore = new WindowsTmdbCredentialStore(
                    isolatedProfileRoot: testRoot,
                    settings: settingsRepository);
                var settings = new SettingsService(
                    maintenance,
                    posterCache: posterCache,
                    settings: settingsRepository,
                    credentialStore: credentialStore,
                    environmentTokenProvider: ResolveEnvTmdbToken,
                    subDlCredentialStore: subDlCredentialStore,
                    deferStartupSecretReclaim: true);
                CompleteStartupSecretReclaim(
                    settingsRepository,
                    maintenance,
                    dbExistedBeforeMigrate,
                    dpapiPurged || settings.DeletedLegacySecretRowDuringStartup);
                var tmdbClient = new TmdbClient(() => settings.GetTmdbToken(),
                    authenticationResult: settings.RecordTmdbAuthenticationResult,
                    languageProvider: () => LocalizationService.CurrentLanguage == UiLanguage.Arabic ? "ar" : "en-US");
                _localizedMetadata = new LocalizedMetadataRepository(connectionString);
                var matching = new MetadataMatchingService(catalogFactory, tmdbClient, posterCache, localizedStore: _localizedMetadata);

                var library = new LibraryService(movies, mediaFiles, personal);
                var discovery = new MediaDiscoveryService();
                var fileValidator = new ImportFileValidator();
                var import = new ImportService(
                    catalogFactory,
                    tmdbClient,
                    discovery,
                    matching: matching,
                    fileValidator: fileValidator);
                var mediaFolderScanner = new MediaFolderScanService(
                    discovery,
                    fileValidator,
                    import,
                    matchingService: matching,
                    settings: settingsRepository);
                _mediaFolderScanner = mediaFolderScanner;
                var availabilityInspector = new AvailabilityInspector();
                var tvShows = new UnitOfWorkTvShowRepository(catalogFactory);
                var tvSeasons = new UnitOfWorkTvSeasonRepository(catalogFactory);
                var tvEpisodes = new UnitOfWorkTvEpisodeRepository(catalogFactory);
                var reconciliation = new ReconciliationService(mediaFiles, availabilityInspector, movies, uowFactory: catalogFactory, tvEpisodes: tvEpisodes);
                var tv = new TvLibraryService(
                    tvShows,
                    tvSeasons,
                    tvEpisodes,
                    personal,
                    tmdbClient);
                var watchHistory = new WatchHistoryService(personal);
                var history = new OperationHistoryService(
                    operations,
                    coordinator,
                    mediaFiles,
                    movies,
                    tracker: revisionTracker,
                    approvedRootsProvider: () => ApprovedRootsReader.ResolveApprovedRoots(
                        settingsRepository,
                        Path.Combine(DataFolder, "staging"),
                        skipNetworkPaths: false,
                        verifyDirectoryExists: true,
                        onError: ex => TBDMovies.Application.Diagnostics.SecurityDiagnostics.Record("ApprovedRootsReader", ex, DataFolder)));
                var organization = new OrganizationService(mediaFiles, coordinator);
                var repair = new LibraryRepairService(catalogFactory, fileOperations: operations);
                _movies = movies;
                _mediaFiles = mediaFiles;
                _tvShows = tvShows;
                _tvSeasons = tvSeasons;
                _tvEpisodes = tvEpisodes;
                _availabilityInspector = availabilityInspector;
                _settingsRepository = settingsRepository;
                _operationStore = operations;
                _coordinator = coordinator;
                _library = library;
                _catalogFactory = catalogFactory;
                _personal = library;
                _watchHistory = watchHistory;
                var viewingActivityRepo = new ViewingActivityRepository(connectionString, tracker: revisionTracker);
                _viewingActivity = new ViewingActivityService(viewingActivityRepo);
                var showPersonalRepo = new ShowPersonalLibraryRepository(connectionString, tracker: revisionTracker);
                _showPersonalRepo = showPersonalRepo;
                _showPersonal = new ShowPersonalLibraryService(showPersonalRepo, tv);
                _csvImport = new ExternalCsvListImportService(movies, tvShows, personal, showPersonalRepo, metadataProvider: tmdbClient, catalogUnitOfWorkFactory: catalogFactory);
                _playbackTrackingService = new PlaybackTrackingService(
                    PlayerProcessLauncher.Shared,
                    settingsRepository,
                    getTraktData: () => _traktDataClient,
                    getTraktAuth: () => _traktAuthService,
                    getTraktClientId: () => TraktConfig.ClientId,
                    personalLibraryRepository: personal,
                    watchHistoryRepository: personal,
                    viewingActivityRepository: viewingActivityRepo,
                    resolvePreferredSubtitlePath: (mediaPath, prefLang, season, ep) =>
                    {
                        var detected = new SubtitleDiscoveryService().DetectSubtitles(mediaPath, season, ep);
                        return SubtitleDiscoveryService.SelectPreferredSubtitlePath(detected, prefLang);
                    });
                _import = import;
                _reconciliation = reconciliation;
                _tv = tv;
                _history = history;
                _settings = settings;
                _organization = organization;
                _posterCache = posterCache;
                _tmdbClient = tmdbClient;
                _metadataProvider = tmdbClient;
                _matching = matching;
                _repair = repair;
                _personalRepo = personal;
                _watchHistoryRepo = personal;
                _subtitles = new SubtitleDiscoveryService();
                _subDlClient = new SubDlClient(() => settings.GetSubDlApiKey());
                _subtitleDownloader = new SubtitleDownloadService();
                _cloudHydrationCts?.Cancel();
                _cloudHydrationCts?.Dispose();
                // Audit 2026-12-27 S13: capture this generation's token for the
                // hydrator below. Reading the static field in the provider could
                // yield CancellationToken.None (after Shutdown/Clear nulls it) or
                // throw ObjectDisposedException (.Token between Dispose and null),
                // letting a queued drain run uncancellable during shutdown.
                var cloudHydrationCts = new CancellationTokenSource();
                var cloudHydrationToken = cloudHydrationCts.Token;
                _cloudHydrationCts = cloudHydrationCts;
                _cloudHydrator?.Dispose();
                _cloudHydrator = new CloudMetadataHydrator(
                    hydrateMovieAsync: async (movieId, ct) =>
                    {
                        var refreshed = await matching.RefreshMovieMetadataAsync(movieId, ct).ConfigureAwait(false);
                        if (refreshed is null) return false;
                        if (!string.IsNullOrWhiteSpace(refreshed.PosterReference))
                        {
                            try
                            {
                                await posterCache.EnsurePosterCachedAsync(refreshed.Provider ?? "TMDB", refreshed.PosterReference, ct).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                Trace.WriteLine($"[AppServices.Initialize.HydrateMovie] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
                            }
                        }
                        return true;
                    },
                    hydrateShowAsync: async (showId, ct) =>
                    {
                        var refreshed = await matching.RefreshTvShowMetadataAsync(showId, fetchEpisodes: true, ct).ConfigureAwait(false);
                        if (refreshed is null) return false;
                        if (!string.IsNullOrWhiteSpace(refreshed.PosterReference))
                        {
                            try
                            {
                                await posterCache.EnsurePosterCachedAsync(refreshed.Provider ?? "TMDB", refreshed.PosterReference, ct).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                Trace.WriteLine($"[AppServices.Initialize.HydrateShow] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
                            }
                        }
                        return true;
                    },
                    onBatchCompleted: () => TraktSyncCompleted?.Invoke(null, EventArgs.Empty),
                    // Audit 2026-12-26 C-M3: drain items enqueued on view even
                    // when no Trakt sync ever triggers hydration.
                    autoDrainOnEnqueue: true,
                    drainTokenProvider: () => cloudHydrationToken,
                    autoDrainGate: () => !_closed && _tmdbClient is { IsConfigured: true });

                var traktRestored = TryRestoreTraktOnStartup(settingsRepository, connectionString, movies, mediaFiles, tvShows, tvSeasons, tvEpisodes, availabilityInspector, personal, personal);

                _inboundWatcher?.Dispose();
                _inboundWatcher = new InboundMonitorService(
                    import,
                    getIgnoredPaths: AppSettingsStore.GetInboundIgnoredPathsOrThrow);

                InitializationError = null;
                _initialized = true;

                // Configure after _initialized = true because AppSettingsStore reads AppServices.IsAvailable.
                // Audit 2026-12-28 M1: a watcher-configure failure must not
                // fail initialization (and, via the catch below, poison retry
                // for the session); the watcher can be refreshed later.
                try
                {
                    _inboundWatcher.Configure(
                        AppSettingsStore.InboundFolder,
                        AppSettingsStore.IsInboundAutoScanEnabled,
                        additionalFolders: AppSettingsStore.ConfiguredMediaFolders);
                }
                catch (Exception configureError) when (configureError is not OperationCanceledException)
                {
                    Trace.WriteLine($"[AppServices.Initialize] Inbound watcher configure failed: {configureError.Message}");
                }

                shouldNotifyTrakt = traktRestored;
                posterCacheToWarm = posterCache;
            }
            catch (Exception error)
            {
                SecurityDiagnostics.Record("Startup", error, DataFolder);
                InitializationError = LocalizationService.Text("DatabaseInitializationFailed") ?? "Failed to initialize the library database.";
                _lastFailure = DateTimeOffset.UtcNow;
                coordinator?.Dispose();
                operations?.Dispose();
                Clear();
                // Audit 2026-12-28 M1: _initialized may already be true if the
                // failure happened after it was set; reset it so a later
                // Initialize() retry is not short-circuited forever.
                _initialized = false;
            }
        }

        if (posterCacheToWarm is not null)
        {
            _ = Task.Run(() => posterCacheToWarm.WarmPathIndex());
        }

        if (shouldNotifyTrakt)
        {
            // Audit 2026-12-28 M1: a throwing subscriber must not fault the
            // init task and surface a startup-error dialog over a healthy stack.
            try { TraktSyncCompleted?.Invoke(null, EventArgs.Empty); }
            catch (Exception notifyError) { Trace.WriteLine($"[AppServices.Initialize] TraktSyncCompleted subscriber failed: {notifyError.Message}"); }
        }
    }

    /// <summary>
    /// Closes everything this root owns. Called when the shell window closes: all repositories (including
    /// the file-operation journal store) use short-lived pooled SQLite connections, so clearing the
    /// connection pool releases every per-call handle and lets the final close checkpoint and remove the
    /// -wal and -shm files cleanly.
    /// <para>
    /// Review 2026-12-28 must-fix (UI freeze): this synchronous form BLOCKS
    /// the calling thread for the bounded drains below (up to 60 s inbound
    /// import + 120 s database maintenance + 3 s playback stop). Both
    /// current callers are on the UI thread (MainWindow.OnWindowClosed and
    /// the update flow after an await), so in the worst case the
    /// window/dialog is frozen/"Not responding" for ~3 minutes. The waits
    /// are deliberately NOT shortened: returning early would release the
    /// instance guard and clear the pool under an in-flight restore/import,
    /// letting a second launch migrate over a half-swapped database (the
    /// H1 data-loss this drain exists to prevent), and a fire-and-forget
    /// shutdown would race Environment.Exit/installer launch in the update
    /// flow. The clean fix is caller-side: await
    /// <see cref="ShutdownAsync"/> (waits run on a threadpool thread, UI
    /// stays responsive) and only then close/exit/launch the installer.
    /// Those callers live outside this file; until they migrate, the freeze
    /// is bounded and documented rather than traded for data safety.
    /// Behavior note for moha: worst-case freeze unchanged today;
    /// ShutdownAsync is ready for the caller migration.
    /// </para>
    /// </summary>
    public static void Shutdown()
    {
        if (Interlocked.Exchange(ref _shutdownClaimed, 1) == 1)
        {
            // Another thread owns shutdown: wait for teardown to actually
            // finish (returning early could let the update flow exit or
            // launch the installer mid-teardown). Re-entrant call from the
            // owning thread (a Dispose calling back) returns immediately.
            if (Volatile.Read(ref _shutdownOwnerThreadId) != Environment.CurrentManagedThreadId)
            {
                ShutdownCompleted.Wait();
            }

            return;
        }

        Volatile.Write(ref _shutdownOwnerThreadId, Environment.CurrentManagedThreadId);
        try
        {
            ShutdownCore();
        }
        finally
        {
            ShutdownCompleted.Set();
        }
    }

    /// <summary>
    /// <see cref="Shutdown"/> on a threadpool thread, for UI-thread callers
    /// that can await: the bounded drains no longer freeze the
    /// window/dialog. The caller MUST await this before exiting the process
    /// or launching the update installer — fire-and-forget would race
    /// teardown exactly like returning early from the synchronous form.
    /// </summary>
    public static Task ShutdownAsync() => Task.Run(Shutdown);

    private static void ShutdownCore()
    {
        // Audit 2026-12-28 H1 (narrow part of the KNOWN-deferred quiesce):
        // before tearing anything down, stop new work and wait — bounded —
        // for a whole-database maintenance operation (restore/clear/backup)
        // and an in-flight inbound scan/import to finish. Closing mid-restore
        // previously cleared the pool and released the instance guard under
        // the swap, letting a second launch migrate over a half-swapped DB.
        // The waits happen BEFORE taking Gate: maintenance/import code paths
        // read services through Require's fast path, and holding Gate here
        // could deadlock against them. Trakt sync / cloud hydration are
        // still only cancelled (broader quiesce remains deferred).
        if (_closed)
        {
            return;
        }
        _closed = true;

        var watcherToDrain = _inboundWatcher;
        try { watcherToDrain?.Dispose(); } catch { }
        if (watcherToDrain is not null && !watcherToDrain.WaitForIdle(TimeSpan.FromSeconds(60)))
        {
            Trace.WriteLine("[AppServices] Inbound scan/import did not finish within 60s of shutdown; continuing shutdown.");
        }

        var maintenanceGateHeld = false;
        try
        {
            maintenanceGateHeld = DbMaintenanceGate.Wait(TimeSpan.FromSeconds(120));
            if (!maintenanceGateHeld)
            {
                Trace.WriteLine("[AppServices] Database maintenance did not finish within 120s of shutdown; continuing shutdown.");
            }
        }
        catch (Exception gateError)
        {
            Trace.WriteLine($"[AppServices] Waiting for database maintenance on shutdown failed: {gateError.Message}");
        }

        try
        {
        lock (Gate)
        {
            try
            {
                _cloudHydrationCts?.Cancel();
            }
            catch { }
            // Every Dispose is individually guarded: one throwing Dispose must not skip the
            // WAL checkpoint / pool release / instance-guard release below (the update flow
            // exits the process right after this, so a skipped step is never retried).
            SafeDispose(_cloudHydrator);
            _cloudHydrator = null;
            SafeDispose(_cloudHydrationCts);
            _cloudHydrationCts = null;
            SafeDispose(_inboundWatcher);
            _inboundWatcher = null;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var stopTask = Task.Run(() => _playbackTrackingService?.StopActivePlaybackAsync(cts.Token));
                // Bound the wait: the 2s token only helps if the stop honors it. A stop that
                // ignores cancellation must not hang shutdown (and, during an update, the
                // installer launch) forever on the UI thread.
                if (!stopTask.Wait(TimeSpan.FromSeconds(3)))
                {
                    Trace.WriteLine("[AppServices] StopActivePlaybackAsync on shutdown did not finish within 3s; continuing shutdown.");
                    // Observe any later fault so it cannot surface as an unobserved exception.
                    _ = stopTask.ContinueWith(
                        static t => Trace.WriteLine($"[AppServices] Late StopActivePlaybackAsync fault: {t.Exception?.GetBaseException().Message}"),
                        TaskContinuationOptions.OnlyOnFaulted);
                }
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[AppServices] StopActivePlaybackAsync on shutdown timed out or threw: {ex.Message}");
            }
            SafeDispose(_traktSyncService);
            SafeDispose(_traktAuthClient);
            SafeDispose(_traktDataClient);
            SafeDispose(_coordinator);
            SafeDispose(_operationStore);
            try { Clear(); } catch (Exception ex) { Trace.WriteLine($"[AppServices] Clear on shutdown threw: {ex.Message}"); }
            _initialized = false;
            InitializationError = "The application is shutting down.";
            try { DatabaseBootstrap.ReleasePooledConnections(); }
            catch (Exception ex) { Trace.WriteLine($"[AppServices] ReleasePooledConnections on shutdown threw: {ex.Message}"); }

            // Release library ownership last, after every database handle this process holds is closed
            // and the connection pool is cleared. A second process must not be able to acquire the guard
            // and start migration or recovery while this process still has open handles to library.db.
            SafeDispose(_instanceGuard);
            _instanceGuard = null;
        }
        }
        finally
        {
            if (maintenanceGateHeld)
            {
                try { DbMaintenanceGate.Release(); } catch { }
            }
        }
    }

    private static void SafeDispose(IDisposable? disposable)
    {
        try { disposable?.Dispose(); }
        catch (Exception ex) { Trace.WriteLine($"[AppServices] Dispose on shutdown threw: {ex.Message}"); }
    }

    /// <summary>Drops every published service. The caller holds <see cref="Gate" />.</summary>
    private static void Clear()
    {
        try { _cloudHydrationCts?.Cancel(); } catch { }
        SafeDispose(_cloudHydrator);
        _cloudHydrator = null;
        SafeDispose(_cloudHydrationCts);
        _cloudHydrationCts = null;
        SafeDispose(_inboundWatcher);
        _inboundWatcher = null;
        _mediaFolderScanner = null;
        _localizedMetadata = null;
        SafeDispose(_traktSyncService);
        _traktSyncService = null;
        _trakt = null;
        _traktAuthService = null;
        SafeDispose(_traktAuthClient);
        _traktAuthClient = null;
        SafeDispose(_traktDataClient);
        _traktDataClient = null;
        _traktLocalSnapshot = null;
        _traktProjection = null;
        _playbackTrackingService = null;
        _movies = null;
        _tvShows = null;
        _tvSeasons = null;
        _tvEpisodes = null;
        _connectionString = null;
        _library = null;
        _catalogFactory = null;
        ReplaceRevisionTracker(null);
        _personal = null;
        _watchHistory = null;
        _viewingActivity = null;
        _showPersonal = null;
        _import = null;
        _reconciliation = null;
        _tv = null;
        _history = null;
        _settings = null;
        _organization = null;
        _settingsRepository = null;
        _mediaFiles = null;
        _availabilityInspector = null;
        SafeDispose(_posterCache);
        _posterCache = null;
        SafeDispose(_tmdbClient);
        _tmdbClient = null;
        _metadataProvider = null;
        _matching = null;
        _repair = null;
        _personalRepo = null;
        _watchHistoryRepo = null;
        _subtitles = null;
        SafeDispose(_subDlClient);
        _subDlClient = null;
        _subtitleDownloader = null;
        _operationStore = null;
        _coordinator = null;
    }

    private static void RecoverInterruptedOperations(
        IFileOperationStore operations,
        IFileOperationCoordinator coordinator,
        ISettingsRepository settings)
    {
        try
        {
            var nonterminal = operations.ListNonterminal();
            if (nonterminal.Count == 0) return;

            IReadOnlyList<string> approvedRoots;
            try
            {
                approvedRoots = ApprovedRootsReader.ResolveApprovedRoots(
                    settings,
                    Path.Combine(DataFolder, "staging"),
                    skipNetworkPaths: true,
                    verifyDirectoryExists: true,
                    onError: ex => TBDMovies.Application.Diagnostics.SecurityDiagnostics.Record("ApprovedRootsReader", ex, DataFolder));
            }
            catch (Exception ex)
            {
                TBDMovies.Application.Diagnostics.SecurityDiagnostics.Record("RecoverInterruptedOperations", ex, DataFolder);
                approvedRoots = string.IsNullOrWhiteSpace(DataFolder) ? Array.Empty<string>() : new[] { Path.Combine(DataFolder, "staging") };
            }

            foreach (var op in nonterminal)
            {
                // Startup runs on the UI thread. Keep network journals pending for explicit recovery;
                // never start a potentially blocked network mutation while initializing the shell.
                if (NetworkReadGuard.IsNetworkPath(op.Source) || NetworkReadGuard.IsNetworkPath(op.Destination))
                    continue;
                try
                {
                    coordinator.Recover(op.Id, approvedRoots);
                }
                catch (Exception ex)
                {
                    // Interrupted recovery on one operation must not prevent recovering others
                    TBDMovies.Application.Diagnostics.SecurityDiagnostics.Record(
                        "RecoverInterruptedOperations",
                        $"Recovery failed for operation {op.Id}: {ex.GetType().Name}: {ex.Message}",
                        DataFolder);
                }
            }
        }
        catch (Exception ex)
        {
            // Interrupted recovery pass must never crash application startup
            TBDMovies.Application.Diagnostics.SecurityDiagnostics.Record("RecoverInterruptedOperations", ex, DataFolder);
        }
    }

    /// <summary>
    /// Persists nonsecret Trakt configuration and instantiates the single Trakt service graph.
    /// If an active coordinator is already running under previous configuration, it is disconnected
    /// before instantiating the new graph.
    /// </summary>
    public static async Task ConfigureTraktAsync(string clientId, string redirectUri, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(redirectUri);
        var candidateConfig = new TraktAuthConfig(clientId.Trim(), redirectUri.Trim());
        if (!IsAvailable) throw new InvalidOperationException("The local library is unavailable.");

        await TraktReconfigGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        TraktAuthClient? candidateAuth = null;
        TraktDataClient? candidateData = null;
        TraktSyncService? candidateSync = null;
        var published = false;
        try
        {
            ITraktUiActions? oldCoordinator;
            lock (Gate)
            {
                ObjectDisposedException.ThrowIf(_closed, typeof(AppServices));
                oldCoordinator = _trakt;
            }
            if (oldCoordinator is not null)
                await oldCoordinator.DisconnectAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            var connectionString = _connectionString ?? throw new InvalidOperationException("The local library is unavailable.");
            var cache = new TraktCacheRepository(connectionString);
            var credentials = new WindowsTraktCredentialStore(GetTestDataRoot(), Require(ref _settingsRepository));
            candidateAuth = new TraktAuthClient();
            var auth = new TraktAuthService(candidateAuth, credentials, candidateConfig);
            candidateData = new TraktDataClient();
            var snapshot = new TraktLocalSnapshotBuilder(Require(ref _movies), Require(ref _mediaFiles),
                Require(ref _tvShows), Require(ref _tvSeasons), Require(ref _tvEpisodes), Require(ref _availabilityInspector));
            candidateSync = new TraktSyncService(auth, candidateData, cache, candidateConfig, Require(ref _settingsRepository), timeProvider: null, snapshot, _personalRepo, _watchHistoryRepo, _showPersonalRepo, EnsureCloudMediaFromTrakt, GetShowTmdbId, ResolvePlaybackFileForTrakt);
            candidateSync.SyncCompleted += (_, _) =>
            {
                TraktSyncCompleted?.Invoke(null, EventArgs.Empty);
                TriggerCloudHydration();
            };
            candidateSync.SyncStateChanged += (_, _) =>
            {
                TraktSyncStateChanged?.Invoke(null, EventArgs.Empty);
            };
            var projection = new TraktProjectionService();
            var json = JsonSerializer.Serialize(new TraktConfigDto(candidateConfig.ClientId, candidateConfig.RedirectUri));

            TraktSyncService? oldSync;
            TraktAuthClient? oldAuth;
            TraktDataClient? oldData;
            lock (Gate)
            {
                ObjectDisposedException.ThrowIf(_closed, typeof(AppServices));
                cancellationToken.ThrowIfCancellationRequested();
                Require(ref _settingsRepository).Set(SettingsKeys.TraktApiConfig, json, DateTimeOffset.UtcNow);
                oldSync = _traktSyncService;
                oldAuth = _traktAuthClient;
                oldData = _traktDataClient;
                _traktSyncService = candidateSync;
                _trakt = candidateSync;
                _traktAuthClient = candidateAuth;
                _traktAuthService = auth;
                _traktDataClient = candidateData;
                _traktLocalSnapshot = snapshot;
                _traktProjection = projection;
                published = true;
            }
            oldSync?.Dispose();
            oldAuth?.Dispose();
            oldData?.Dispose();
            TraktSyncCompleted?.Invoke(null, EventArgs.Empty);
        }
        finally
        {
            if (!published)
            {
                candidateSync?.Dispose();
                candidateAuth?.Dispose();
                candidateData?.Dispose();
            }
            TraktReconfigGate.Release();
        }
    }
    private static bool TryRestoreTraktOnStartup(
        ISettingsRepository settingsRepository,
        string connectionString,
        IMovieRepository movies,
        IMediaFileRepository mediaFiles,
        ITvShowRepository tvShows,
        ITvSeasonRepository tvSeasons,
        ITvEpisodeRepository tvEpisodes,
        IAvailabilityInspector availabilityInspector,
        IPersonalLibraryRepository? personalRepo = null,
        IWatchHistoryRepository? watchHistoryRepo = null)
    {
        TraktAuthClient? startupAuth = null;
        TraktDataClient? startupData = null;
        TraktSyncService? startupSync = null;
        try
        {
            var credentialStore = new WindowsTraktCredentialStore(
                isolatedProfileRoot: GetTestDataRoot(),
                settings: settingsRepository);

            var configJson = settingsRepository.Get(SettingsKeys.TraktApiConfig);
            string? trimmedClientId = null;
            string? trimmedRedirectUri = null;

            if (!string.IsNullOrWhiteSpace(configJson))
            {
                var dto = JsonSerializer.Deserialize<TraktConfigDto>(configJson, TraktJsonOptions);
                if (dto is not null && !string.IsNullOrWhiteSpace(dto.ClientId) && !string.IsNullOrWhiteSpace(dto.RedirectUri))
                {
                    trimmedClientId = dto.ClientId.Trim();
                    trimmedRedirectUri = dto.RedirectUri.Trim();
                }
            }

            if (string.IsNullOrWhiteSpace(trimmedClientId))
            {
                var stored = credentialStore.Read();
                if (stored is not null && !string.IsNullOrWhiteSpace(stored.ClientId))
                {
                    trimmedClientId = stored.ClientId.Trim();
                    trimmedRedirectUri = "https://localhost";
                    try
                    {
                        var json = JsonSerializer.Serialize(new TraktConfigDto(trimmedClientId, trimmedRedirectUri));
                        settingsRepository.Set(SettingsKeys.TraktApiConfig, json, DateTimeOffset.UtcNow);
                    }
                    catch (Exception ex)
                    {
                        SecurityDiagnostics.Record("TraktStartupMigration", ex, DataFolder);
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(trimmedClientId) || string.IsNullOrWhiteSpace(trimmedRedirectUri))
            {
                trimmedClientId = TraktDefaults.OfficialClientId;
                trimmedRedirectUri = TraktDefaults.DefaultRedirectUri;
            }

            if (!Uri.TryCreate(trimmedRedirectUri, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                return false;

            var authConfig = new TraktAuthConfig(trimmedClientId, trimmedRedirectUri);
            var cacheRepo = new TraktCacheRepository(connectionString);
            var authClient = startupAuth = new TraktAuthClient();
            var authService = new TraktAuthService(authClient, credentialStore, authConfig);
            var dataClient = startupData = new TraktDataClient();
            var snapshotBuilder = new TraktLocalSnapshotBuilder(
                movies,
                mediaFiles,
                tvShows,
                tvSeasons,
                tvEpisodes,
                availabilityInspector);
            var syncService = startupSync = new TraktSyncService(
                authService,
                dataClient,
                cacheRepo,
                authConfig,
                settingsRepository,
                timeProvider: null,
                snapshotBuilder,
                personalRepo,
                watchHistoryRepo,
                _showPersonalRepo,
                EnsureCloudMediaFromTrakt,
                GetShowTmdbId,
                ResolvePlaybackFileForTrakt);
            syncService.SyncCompleted += (_, _) =>
            {
                TraktSyncCompleted?.Invoke(null, EventArgs.Empty);
                TriggerCloudHydration();
            };
            syncService.SyncStateChanged += (_, _) =>
            {
                TraktSyncStateChanged?.Invoke(null, EventArgs.Empty);
            };

            _traktAuthClient = authClient;
            _traktAuthService = authService;
            _traktDataClient = dataClient;
            _traktSyncService = syncService;
            _trakt = syncService;

            _traktLocalSnapshot = snapshotBuilder;
            _traktProjection = new TraktProjectionService();
            return true;
        }
        catch (Exception ex)
        {
            SecurityDiagnostics.Record("TraktStartup", ex, DataFolder);
            // Dispose locally allocated clients even if construction failed before publication.
            startupSync?.Dispose();
            startupAuth?.Dispose();
            startupData?.Dispose();
            // Trakt initialization failure must not make local Library startup fail
            _traktSyncService?.Dispose();
            _traktSyncService = null;
            _trakt = null;
            _traktAuthService = null;
            _traktAuthClient?.Dispose();
            _traktAuthClient = null;
            _traktDataClient?.Dispose();
            _traktDataClient = null;
            _traktLocalSnapshot = null;
            _traktProjection = null;
            return false;
        }
    }

    /// <summary>
    /// Detects stale .tbdmovies-*.tmp files across approved directories without automatic deletion.
    /// </summary>
    public static IReadOnlyList<TBDMovies.Domain.Core.Operations.StaleTempFileInfo> DetectStaleTempFiles(IEnumerable<string>? extraRoots = null, CancellationToken token = default)
    {
        var roots = new HashSet<string>(
            ApprovedRootsReader.ResolveApprovedRoots(
                _settingsRepository,
                DataFolder,
                skipNetworkPaths: false,
                verifyDirectoryExists: true,
                onError: ex => TBDMovies.Application.Diagnostics.SecurityDiagnostics.Record("ApprovedRootsReader", ex, DataFolder)),
            StringComparer.OrdinalIgnoreCase);
        if (extraRoots is not null)
        {
            foreach (var root in extraRoots)
            {
                if (!string.IsNullOrWhiteSpace(root)) roots.Add(root);
            }
        }
        return TBDMovies.FileSystem.Inspection.CrashTempFileInspector.FindStaleTempFiles(roots, () => token.IsCancellationRequested);
    }

    internal static string? ResolveEnvTmdbToken()
    {
        var token = Environment.GetEnvironmentVariable("TMDB_READ_TOKEN");
        if (string.IsNullOrWhiteSpace(token))
        {
            token = Environment.GetEnvironmentVariable("TMDB_API_KEY");
        }
        return SettingsService.SanitizeAndValidateTmdbToken(token);
    }

    private static bool MigrateLegacyDpapiCredentials(
        ISettingsRepository settingsRepository,
        ISubDlCredentialStore subDlCredentialStore,
        string? testRoot)
    {
        var purgedAny = false;
        try
        {
            if (WindowsTmdbCredentialStore.MigrateLegacyDpapi(settingsRepository, testRoot))
            {
                purgedAny = true;
            }
        }
        catch (Exception ex)
        {
            TBDMovies.Application.Diagnostics.SecurityDiagnostics.Record(
                "AppServices",
                $"TMDB legacy DPAPI migration failed: {ex.GetType().Name}: {ex.Message}",
                DataFolder);
        }

        try
        {
            if (WindowsTraktCredentialStore.MigrateLegacyDpapi(settingsRepository, testRoot))
            {
                purgedAny = true;
            }
        }
        catch (Exception ex)
        {
            TBDMovies.Application.Diagnostics.SecurityDiagnostics.Record(
                "AppServices",
                $"Trakt legacy DPAPI migration failed: {ex.GetType().Name}: {ex.Message}",
                DataFolder);
        }

        try
        {
            if (WindowsSubDlCredentialStore.MigrateLegacyPlaintext(settingsRepository, subDlCredentialStore))
            {
                purgedAny = true;
            }
        }
        catch (Exception ex)
        {
            TBDMovies.Application.Diagnostics.SecurityDiagnostics.Record(
                "AppServices",
                $"SubDL legacy plaintext migration failed: {ex.GetType().Name}: {ex.Message}",
                DataFolder);
        }

        return purgedAny;
    }

    private static void CompleteStartupSecretReclaim(
        ISettingsRepository settingsRepository,
        ILibraryMaintenanceRepository maintenance,
        bool dbExistedBeforeMigrate,
        bool purgedLegacySecretRows) =>
        SettingsService.CompleteStartupSecretReclaim(
            settingsRepository,
            maintenance,
            dbExistedBeforeMigrate,
            purgedLegacySecretRows,
            DataFolder);

    private static T Require<T>(ref T? service)
        where T : class
    {
        // Audit 2026-12-28 H6 (narrow): once initialized, never re-enter
        // Initialize()/Gate on the caller's thread — a UI-thread property
        // read must not freeze behind the init lock or Shutdown's waits.
        // During startup (_initialized false) behavior is unchanged: fields
        // are assigned incrementally, so only the Gate path may publish.
        var existing = service;
        if (_initialized && existing is not null)
        {
            return existing;
        }

        if (_closed)
        {
            throw new InvalidOperationException(
                InitializationError ?? "The application is shutting down.");
        }

        Initialize();
        return service ?? throw new InvalidOperationException(
            InitializationError ?? "The application services are unavailable.");
    }
}

