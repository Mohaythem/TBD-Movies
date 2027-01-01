using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using TBDMovies.Application.Contracts;
using TBDMovies.Application.Playback;
using TBDMovies.Application.Services;
using TBDMovies.Application.Trakt;
using TBDMovies.Domain.Library.Personal;
using TBDMovies.Domain.Playback;
using TBDMovies.FileSystem.Safety;
using TBDMovies.Infrastructure.Persistence.Repositories;
using TBDMovies.UI.Models;
using TBDMovies.UI.Controls;
using TBDMovies.UI.Services;
using TBDMovies.Domain.Media;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;

namespace TBDMovies.UI.Views;

/// <summary>
/// Movie details. Everything on this page reads and writes the real catalog: the hero and the file
/// block come from <see cref="ILibraryUiActions.GetMovieDetails" />, and preference, watchlist and
/// watch history go through <see cref="IPersonalLibraryUiActions" />, so the buttons persist and the
/// page always redraws from what was actually stored.
/// </summary>
public sealed partial class MovieDetailsPage : Page, ILocalizableView, IActivatableView, IDeactivatableView
{
    /// <summary>Shown before the first real load: the page is parented at startup, before any click.</summary>
    private static readonly MovieRecord Placeholder = new(0, string.Empty, 0, string.Empty, 0, [], string.Empty);

    private readonly ObservableCollection<WatchHistoryDisplayRecord> _history = [];
    private MovieRecord _movie = Placeholder;
    private string? _preference;
    private bool _inWatchlist;
    private int? _userRating;
    private string _returnDestination = "library";
    private bool _playbackTrackingSubscribed;

    /// <summary>True while a journalled move is running; the file actions stay locked until it ends.</summary>
    private bool _isOrganizing;
    private bool _isMatching;

    /// <summary>True while a subtitle dialog is open, so a double-click cannot queue a second one (B4-M7).</summary>
    private bool _subtitleDialogOpen;

    /// <summary>Last mark-watched submission, for the double-submit window (B2-M2).</summary>
    private int _lastMarkWatchedMovieId;
    private DateTimeOffset _lastMarkWatchedAt = DateTimeOffset.MinValue;

    /// <summary>
    /// Serializes this page's Trakt pushes in click order (B2-M1): each push chains onto the
    /// previous one instead of racing on the thread pool, so like→unlike (or rate→clear,
    /// add-watch→remove) cannot land reversed and resurrect the removed state on next pull.
    /// </summary>
    private Task _traktPushChain = Task.CompletedTask;

    /// <summary>
    /// Registers the push's pending Trakt action synchronously, in click order,
    /// before the push waits its turn in the chain (review 2026-12-27 M2):
    /// exiting while an earlier push is still on the network must not lose the
    /// last click's pending row and resurrect the removed state on next sync.
    /// Null for custom-list items (the repository already registers their
    /// pending ADD/REMOVE at add/remove time) and for watch-date edits (the
    /// pending queue cannot represent a timestamped remove; queueing only the
    /// add would duplicate the play).
    /// </summary>
    private static Action RegisterPending(ITraktUiActions trakt, Action<TraktSyncService> register) =>
        () =>
        {
            if (trakt is TraktSyncService service)
            {
                register(service);
            }
        };

    private void EnqueueTraktPush(Action? registerPending, Func<Task> push)
    {
        // Called on the UI thread in click order; chaining preserves that order end to end.
        try
        {
            registerPending?.Invoke();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MovieDetailsPage] Trakt pending registration failed: {ex.Message}");
        }

        _traktPushChain = _traktPushChain.ContinueWith(
            async _ =>
            {
                try { await push().ConfigureAwait(false); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[MovieDetailsPage] Trakt push failed: {ex.Message}"); }
            },
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default).Unwrap();
    }

    /// <summary>
    /// True when the registered file's storage root is currently unreachable. The row stays PRESENT in
    /// the catalog (the availability contract never persists a false MISSING), so the page probes the
    /// storage off the UI thread and, when it is offline, shows "storage unavailable" instead of
    /// presenting the file as available and openable.
    /// </summary>
    private bool _storageUnavailable;
    private readonly Dictionary<string, string> _fileAvailability = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<SubtitleBadgeModel>> _fileSubtitles = new(StringComparer.OrdinalIgnoreCase);
    private readonly PostHandoffRequestLifetime _metadataRequests = new();
    private readonly PostHandoffRequestLifetime _posterRequests = new();
    private readonly PostHandoffRequestLifetime _availabilityRequests = new();
    private readonly PostHandoffRequestLifetime _actionRequests = new();
    private readonly PostHandoffRequestLifetime _organizationRequests = new();
    private readonly PostHandoffRequestLifetime _subtitleRequests = new();
    private readonly PostHandoffRequestLifetime _collectionRequests = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, TBDMovies.Domain.Metadata.Contracts.MovieCollectionMetadata> _collectionCache = new();
    private int? _loadedCollectionId;
    private string _loadedCollectionName = string.Empty;
    private int _loadedCollectionInLibraryCount;
    private List<(TBDMovies.Domain.Metadata.Contracts.MovieCollectionPart Part, int? LocalId)> _loadedCollectionParts = [];
    private int _pendingSlideInDirection;
    private int _transitionGeneration;
    private readonly Windows.UI.ViewManagement.UISettings _uiSettings = new();
    private Storyboard? _activeMovieTransitionStoryboard;
    private readonly TitleInteractionController _titleController;
    private string _currentVisualState = string.Empty;

    public MovieDetailsPage()
    {
        InitializeComponent();
        _titleController = new TitleInteractionController(
            new WindowsClipboardService(this.DispatcherQueue),
            uiDispatcher: action =>
            {
                if (DispatcherQueue.HasThreadAccess)
                {
                    action();
                }
                else
                {
                    DispatcherQueue.TryEnqueue(() => action());
                }
            });
        _titleController.OnError = error =>
        {
            _ = ShowMessageAsync(LocalizationService.Text("Failed"), error);
        };
        _titleController.ErrorMessageProvider = key => LocalizationService.Text(key);
        Root.SizeChanged += (_, _) => UpdateDetailsLayout();
        Loaded += (_, _) =>
        {
            UpdateDetailsLayout();
            if (_scrollToTopOnLoad) { Root.ChangeView(null, 0, null, true); _scrollToTopOnLoad = false; }
            EnsurePlaybackTrackingSubscribed();
        };
        PosterImage.ImageFailed += (_, _) =>
        {
            PosterGlyph.Visibility = Visibility.Visible;
        };
        OverviewText.IsTextTrimmedChanged += (_, _) => UpdateOverviewToggle();
        HistoryRepeater.ItemsSource = _history;
        CollectionPartsRepeater.ElementPrepared += (_, e) => TBDMovies.UI.Helpers.MotionHelper.AttachHoverLift(e.Element);
        CollectionPartsRepeater.ElementClearing += (_, e) => TBDMovies.UI.Helpers.MotionHelper.ResetHoverLift(e.Element);
        WatchedDatePicker.MaxDate = DateTimeOffset.Now;
        WatchedDatePicker.Loaded += (_, _) =>
        {
            WatchedDatePicker.PlaceholderText = string.Empty;
            WatchedDatePicker.PlaceholderText = LocalizationService.Text("PickDate");
        };
        Unloaded += (_, _) =>
        {
            UnsubscribePlaybackTracking();
            Deactivate();
        };
        _titleController.OnDisplayTitleChanged = title =>
        {
            MovieTitleText.Text = title;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(MovieTitleText, title);
        };
        _titleController.OnEditModeChanged = editing =>
        {
            if (editing)
            {
                MovieTitleViewPanel.Visibility = Visibility.Collapsed;
                MovieTitleEditBox.Visibility = Visibility.Visible;
                MovieTitleEditBox.Text = _titleController.DisplayTitle;
                MovieTitleEditBox.PlaceholderText = _titleController.CanonicalTitle;
                MovieTitleEditBox.Focus(FocusState.Programmatic);
                MovieTitleEditBox.SelectAll();
            }
            else
            {
                MovieTitleEditBox.Visibility = Visibility.Collapsed;
                MovieTitleViewPanel.Visibility = Visibility.Visible;
                MovieTitleText.Focus(FocusState.Programmatic);
            }
        };
        _titleController.OnCopyBadgeVisibilityChanged = visible =>
        {
            MovieTitleCopiedBadge.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        };
        _titleController.SaveHandler = customTitle =>
        {
            if (_movie.Id <= 0) return false;
            AppServices.Library.SetCustomDisplayTitle(_movie.Id, customTitle);
            _movie = _movie with
            {
                CustomDisplayTitle = customTitle,
                Title = !string.IsNullOrWhiteSpace(customTitle) ? customTitle : (_movie.CanonicalTitle ?? _movie.Title)
            };
            return true;
        };
        SetMovie(_movie);
    }

    public event EventHandler? BackRequested;
    public event EventHandler? MediaPathChanged;
    public event EventHandler<MovieRecord>? MovieSelected;
    public event EventHandler<string>? GenreRequested;
    public event EventHandler<int>? YearRequested;
    public int CurrentMovieId => _movie.Id;

    public void Deactivate()
    {
        UnsubscribePlaybackTracking();
        _metadataRequests.Cancel();
        _posterRequests.Cancel();
        _availabilityRequests.Cancel();
        _actionRequests.Cancel();
        _organizationRequests.Cancel();
        _subtitleRequests.Cancel();
        _collectionRequests.Cancel();
        _loadedCollectionId = null;
        _loadedCollectionName = string.Empty;
        _loadedCollectionInLibraryCount = 0;
        _loadedCollectionParts = [];
        ResetMovieTransition();
        _titleController.Dispose();
    }

    private void EnsurePlaybackTrackingSubscribed()
    {
        if (_playbackTrackingSubscribed || !AppServices.IsAvailable) return;
        _playbackTrackingSubscribed = true;
        AppServices.PlaybackTracking.PlaybackEnded += OnPlaybackEnded;
    }

    private void UnsubscribePlaybackTracking()
    {
        if (!_playbackTrackingSubscribed) return;
        _playbackTrackingSubscribed = false;
        if (AppServices.IsAvailable)
        {
            AppServices.PlaybackTracking.PlaybackEnded -= OnPlaybackEnded;
        }
    }

    public void Activate()
    {
        EnsurePlaybackTrackingSubscribed();
        if (_movie.Id > 0 && AppServices.IsAvailable)
        {
            UpdatePlayButtonVisuals(PlayButton.IsEnabled, _isRelinkMode);
            ReloadPersonalState();
        }
    }

    /// <summary>Raised after a manual "Move to series" so the shell can open the target show.</summary>
    public event EventHandler<int>? ShowRequested;

    public void SetReturnDestination(string destination)
    {
        _returnDestination = destination;
    }

    /// <summary>
    /// Loads one movie from the catalog. Called on every navigation, so re-entering the page always
    /// shows the stored state rather than whatever the previous visit left behind.
    /// </summary>
    public bool IsLoadedSuccessfully { get; private set; }

    public void LoadMovie(int movieId)
    {
        IsLoadedSuccessfully = false;
        try
        {
            var item = AppServices.Library.GetMovieItem(movieId);
            var details = AppServices.LocalizeMovie(LibraryProjection.ToDetails(
                AppServices.Library.GetMovieDetails(movieId),
                AppServices.Personal.GetPersonalSnapshot(movieId),
                AppServices.Personal.ListWatchEvents(movieId)) with
            { DateAdded = item.DateAdded, HasPendingMetadata = item.HasPendingMetadata, ExternalId = item.ExternalId });
            SetMovie(details);
            IsLoadedSuccessfully = true;
            if (details.HasPendingMetadata && !details.HasLocalFile && !string.IsNullOrWhiteSpace(details.ExternalId))
            {
                HydrateCloudMovieMetadata(details, details.Id);
            }
        }
        catch (Exception error)
        {
            SetMovie(Placeholder);
            ReportFailure(error);
        }
    }

    public void LoadCloudMovie(MovieRecord cloudMovie)
    {
        IsLoadedSuccessfully = false;
        _metadataRequests.Cancel();
        SetMovie(cloudMovie);
        IsLoadedSuccessfully = true;
        HydrateCloudMovieMetadata(cloudMovie, existingMovieId: 0);
    }

    private void HydrateCloudMovieMetadata(MovieRecord cloudMovie, int existingMovieId)
    {
        if (!AppServices.IsAvailable || AppServices.Metadata is not { IsConfigured: true })
        {
            return;
        }

        var request = _metadataRequests.Begin();
        _ = Task.Run(async () =>
        {
            try
            {
                if (existingMovieId > 0)
                {
                    TBDMovies.Domain.Library.Movies.Movie? refreshed = null;
                    try
                    {
                        refreshed = await AppServices.Matching.RefreshMovieMetadataAsync(existingMovieId, request.Token).ConfigureAwait(false);
                    }
                    catch (TBDMovies.Application.External.MetadataServiceException ex) when (ex.Kind == TBDMovies.Application.External.MetadataFailureKind.StaleRequest)
                    {
                        // Background hydrator already committed updated metadata; reload from DB.
                        DispatcherQueue?.TryEnqueue(() =>
                        {
                            if (request.IsCurrent && _movie.Id == existingMovieId)
                            {
                                LoadMovie(existingMovieId);
                            }
                        });
                        return;
                    }
                    if (refreshed is null || request.Token.IsCancellationRequested)
                    {
                        return;
                    }

                    if (!string.IsNullOrWhiteSpace(refreshed.PosterReference))
                    {
                        try
                        {
                            await AppServices.Poster.EnsurePosterCachedAsync(refreshed.Provider ?? "TMDB", refreshed.PosterReference, request.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            return;
                        }
                        catch
                        {
                            // Keep the fetched metadata even if poster caching fails.
                        }
                    }

                    DispatcherQueue?.TryEnqueue(() =>
                    {
                        if (request.IsCurrent && _movie.Id == existingMovieId)
                        {
                            LoadMovie(existingMovieId);
                        }
                    });
                    return;
                }

                TBDMovies.Domain.Metadata.Contracts.MovieMetadata? metadata = null;
                if (!string.IsNullOrWhiteSpace(cloudMovie.ExternalId))
                {
                    metadata = await AppServices.Metadata.GetMovieAsync(cloudMovie.ExternalId, request.Token).ConfigureAwait(false);
                }
                else if (!string.IsNullOrWhiteSpace(cloudMovie.Title))
                {
                    var query = new TBDMovies.Domain.Metadata.Contracts.MovieSearchQuery(
                        cloudMovie.Title,
                        cloudMovie.Year > 0 ? cloudMovie.Year : null);
                    var candidates = await AppServices.Metadata.SearchMoviesAsync(query, request.Token).ConfigureAwait(false);
                    var best = candidates.FirstOrDefault();
                    if (best is not null && !string.IsNullOrWhiteSpace(best.ExternalId))
                    {
                        metadata = await AppServices.Metadata.GetMovieAsync(best.ExternalId, request.Token).ConfigureAwait(false);
                    }
                }

                if (metadata is null || request.Token.IsCancellationRequested)
                {
                    return;
                }

                if (!string.IsNullOrWhiteSpace(metadata.PosterReference))
                {
                    try
                    {
                        await AppServices.Poster.EnsurePosterCachedAsync("TMDB", metadata.PosterReference, request.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch
                    {
                        // Keep the fetched metadata even if poster caching fails.
                    }
                }

                if (request.Token.IsCancellationRequested)
                {
                    return;
                }

                var updated = cloudMovie with
                {
                    Title = string.IsNullOrWhiteSpace(metadata.Title) ? cloudMovie.Title : metadata.Title,
                    Year = metadata.Year ?? cloudMovie.Year,
                    Overview = string.IsNullOrWhiteSpace(metadata.Overview) ? cloudMovie.Overview : metadata.Overview,
                    Genres = metadata.Genres is { IsDefaultOrEmpty: false } ? metadata.Genres : cloudMovie.Genres,
                    Runtime = metadata.RuntimeMinutes is > 0 ? $"{metadata.RuntimeMinutes.Value} min" : cloudMovie.Runtime,
                    Rating = metadata.Rating ?? cloudMovie.Rating,
                    ExternalId = string.IsNullOrWhiteSpace(metadata.ExternalId) ? cloudMovie.ExternalId : metadata.ExternalId,
                    OriginalTitle = string.IsNullOrWhiteSpace(metadata.OriginalTitle) ? cloudMovie.OriginalTitle : metadata.OriginalTitle,
                    Tagline = string.IsNullOrWhiteSpace(metadata.Tagline) ? cloudMovie.Tagline : metadata.Tagline,
                    CollectionId = metadata.CollectionId ?? cloudMovie.CollectionId,
                    CollectionName = metadata.CollectionName ?? cloudMovie.CollectionName
                };
                if (!string.IsNullOrWhiteSpace(metadata.PosterReference))
                {
                    updated.UpdatePosterReference(metadata.PosterReference);
                }

                var materializedId = AppServices.EnsureCloudMovie(updated);
                if (materializedId is > 0)
                {
                    AppServices.LocalizedMetadata?.UpsertBilingual(
                        "movie",
                        materializedId.Value,
                        metadata.OriginalLanguage,
                        metadata.EnglishText,
                        metadata.ArabicText);
                }
                DispatcherQueue?.TryEnqueue(() =>
                {
                    if (!request.IsCurrent || _movie.Id > 0)
                    {
                        return;
                    }

                    if (materializedId is > 0)
                    {
                        LoadMovie(materializedId.Value);
                    }
                    else
                    {
                        SetMovie(updated);
                    }
                });
            }
            catch (OperationCanceledException)
            {
                // Expected when navigating away or opening another movie.
            }
            catch
            {
                // Keep the cloud placeholder visible if TMDB lookup fails.
            }
        }, request.Token);
    }

    private void SetMovie(MovieRecord movie)
    {
        var previousMovie = _movie;
        var isSwitchingMovies = IsDifferentRealMovie(previousMovie, movie);
        if (previousMovie.Id != movie.Id || isSwitchingMovies)
        {
            _scrollToTopOnLoad = !Root.ChangeView(null, 0, null, true);
        }
        _organizationRequests.Cancel();
        _metadataRequests.Cancel();
        _posterRequests.Cancel();
        _availabilityRequests.Cancel();
        _actionRequests.Cancel();
        _subtitleRequests.Cancel();
        SetMatchingState(false);
        _movie = movie;
        _preference = movie.Preference;
        _inWatchlist = movie.InWatchlist;

        _titleController.Initialize(movie.CanonicalTitle ?? movie.Title, movie.CustomDisplayTitle);
        MovieTitleText.Text = _titleController.DisplayTitle;
        MovieTitleCopiedText.Text = LocalizationService.Text("TitleCopied");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(MovieTitleText, _titleController.DisplayTitle);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(MovieTitleText, LocalizationService.Text("CustomTitleAccessibleHelp"));
        MatchedIdentityText.Text = movie.HasPendingMetadata ? string.Empty : (movie.CanonicalTitle ?? movie.Title) + (movie.Year > 0 ? " (" + LocalizationService.Digits(movie.Year.ToString(CultureInfo.InvariantCulture)) + ")" : string.Empty);
        YearButton.Visibility = movie.Year > 0 ? Visibility.Visible : Visibility.Collapsed;
        YearButtonText.Text = movie.Year > 0 ? LocalizationService.Digits(movie.Year.ToString(CultureInfo.InvariantCulture)) : string.Empty;
        MovieMetaText.Text = LocalizationService.Digits(string.IsNullOrWhiteSpace(movie.Runtime) ? string.Empty : movie.Runtime);
        RatingText.Text = movie.Rating > 0
            ? LocalizationService.Digits(movie.Rating.ToString("0.0", CultureInfo.InvariantCulture) + " / 10") : string.Empty;
        RatingPanel.Visibility = movie.Rating > 0 ? Visibility.Visible : Visibility.Collapsed;
        _pathExpanded = false;
        FilePathText.MaxLines = 2;
        OverviewText.Text = movie.Overview;
        _overviewExpanded = false;
        UpdateOverview();
        GenresControl.ItemsSource = movie.Genres.Select(LocalizationService.Genre).ToArray();
        GenresControl.Visibility = movie.Genres.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        TaglineText.Text = movie.Tagline?.Trim() ?? string.Empty;
        TaglineText.Visibility = string.IsNullOrWhiteSpace(movie.Tagline) ? Visibility.Collapsed : Visibility.Visible;

        // A movie registered from a file name has no overview yet. A heading with nothing under it
        // reads as a rendering fault, so the whole block goes away until there is text for it.
        var hasOverview = !string.IsNullOrWhiteSpace(movie.Overview);
        OverviewTitleText.Visibility = Visibility.Collapsed;
        OverviewText.Visibility = hasOverview ? Visibility.Visible : Visibility.Collapsed;
        OverviewSection.Visibility = hasOverview ? Visibility.Visible : Visibility.Collapsed;

        var hasFile = movie.HasLocalFile;
        _storageUnavailable = false;
        _fileAvailability.Clear();
        _fileSubtitles.Clear();
        foreach (var file in movie.Files) _fileAvailability[file.FilePath] = "UnknownMedia";
        FileNameText.Text = movie.FileName ?? string.Empty;
        FilePathText.Text = movie.FilePath ?? string.Empty;
        FileFactsText.Text = movie.FileFacts ?? string.Empty;
        FileFactsText.Visibility = string.IsNullOrWhiteSpace(movie.FileFacts) ? Visibility.Collapsed : Visibility.Visible;
        var hasMultipleFiles = movie.HasMultipleFilesListed;
        FilePresentPanel.Visibility = movie.FilePath is not null && !hasMultipleFiles ? Visibility.Visible : Visibility.Collapsed;
        NoFilePanel.Visibility = hasFile ? Visibility.Collapsed : Visibility.Visible;
        PresentPill.Visibility = movie.FilePath is not null ? Visibility.Visible : Visibility.Collapsed;
        // List every associated local file when the movie has more than one (multiple versions/copies);
        // FilePresentPanel is collapsed in that case so the primary file never appears twice.
        MediaFilesRepeater.ItemsSource = movie.Files.ToArray();
        AllFilesPanel.Visibility = hasMultipleFiles ? Visibility.Visible : Visibility.Collapsed;
        AllFilesHeadingText.Text = LocalizationService.Format("FilesCountFormat", Math.Max(movie.FileCount, movie.Files.Count));
        UpdatePlayButtonVisuals(hasFile && !_isOrganizing, !hasFile);
        OpenFolderButton.IsEnabled = hasFile && !_isOrganizing;
        OrganizeButton.IsEnabled = MoveMovieButton.IsEnabled = hasFile && !_isOrganizing;
        DownloadMovieSubtitlesButton.Visibility = hasFile ? Visibility.Visible : Visibility.Collapsed;
        DownloadMovieSubtitlesButton.IsEnabled = hasFile && !_isOrganizing;
        var isLocalCatalogEntry = movie.Id > 0;
        PlayButton.Visibility = isLocalCatalogEntry ? Visibility.Visible : Visibility.Collapsed;
        MatchButton.IsEnabled = isLocalCatalogEntry && !_isOrganizing && !_isMatching;
        RefreshMetadataMenuItem.IsEnabled = isLocalCatalogEntry && !_isOrganizing && !_isMatching;
        ChangeMatchButton.IsEnabled = isLocalCatalogEntry && !_isOrganizing && !_isMatching;
        MoreRefreshMetadataItem.IsEnabled = isLocalCatalogEntry && !_isOrganizing && !_isMatching;
        MoreChangeMatchItem.IsEnabled = isLocalCatalogEntry && !_isOrganizing && !_isMatching;
        MoveToSeriesItem.Visibility = isLocalCatalogEntry ? Visibility.Visible : Visibility.Collapsed;
        RemoveFromLibraryItem.Visibility = isLocalCatalogEntry ? Visibility.Visible : Visibility.Collapsed;
        AddToListButton.Visibility = isLocalCatalogEntry ? Visibility.Visible : Visibility.Collapsed;
        FavoriteButton.Visibility = isLocalCatalogEntry ? Visibility.Visible : Visibility.Collapsed;
        WatchlistButton.Visibility = isLocalCatalogEntry ? Visibility.Visible : Visibility.Collapsed;
        HeroRateButton.Visibility = isLocalCatalogEntry ? Visibility.Visible : Visibility.Collapsed;
        _userRating = isLocalCatalogEntry && AppServices.IsAvailable ? AppServices.GetPersonalRating("MOVIE", movie.Id) : null;
        UpdateHeroRateButtonVisuals();
        MarkWatchedSplitButton.Visibility = isLocalCatalogEntry ? Visibility.Visible : Visibility.Collapsed;
        MarkWatchedSplitButton.IsEnabled = isLocalCatalogEntry;
        WatchCard.Visibility = isLocalCatalogEntry ? Visibility.Visible : Visibility.Collapsed;
        FilesCard.Visibility = isLocalCatalogEntry ? Visibility.Visible : Visibility.Collapsed;
        CloudOnlyBanner.Visibility = isLocalCatalogEntry ? Visibility.Collapsed : Visibility.Visible;
        UpdateExternalLinksVisibility();
        MissingBadge.Visibility = isLocalCatalogEntry && !hasFile ? Visibility.Visible : Visibility.Collapsed;

        _history.Clear();
        foreach (var entry in movie.WatchHistory ?? [])
        {
            _history.Add(new WatchHistoryDisplayRecord(entry, LocalizationService.Text("RemoveWatchEvent")));
        }

        WatchedDatePicker.Date = null;
        MarkOnDateButton.IsEnabled = false;
        UpdatePosterVisuals();
        ApplyLocalization();
        ProbeStorageAvailability(movie);
        DiscoverSubtitlesAsync(movie);
        LoadCollectionStrip(movie);
        if (isSwitchingMovies)
        {
            PlayMovieTransition();
        }
        else if (!IsRealMovie(movie))
        {
            ResetMovieTransition();
        }
    }

    private static bool IsRealMovie(MovieRecord movie) =>
        movie.Id > 0 || !string.IsNullOrWhiteSpace(movie.ExternalId) || !string.IsNullOrWhiteSpace(movie.Title);

    private static bool IsDifferentRealMovie(MovieRecord previous, MovieRecord next)
    {
        if (!IsRealMovie(previous) || !IsRealMovie(next))
        {
            return false;
        }

        if (previous.Id > 0 && next.Id > 0)
        {
            return previous.Id != next.Id;
        }

        if (!string.IsNullOrWhiteSpace(previous.ExternalId) && !string.IsNullOrWhiteSpace(next.ExternalId))
        {
            return !string.Equals(previous.ExternalId, next.ExternalId, StringComparison.Ordinal);
        }

        return !string.Equals(previous.Title, next.Title, StringComparison.Ordinal);
    }

    private void ResetMovieTransition()
    {
        _transitionGeneration++;
        if (_activeMovieTransitionStoryboard is not null)
        {
            _activeMovieTransitionStoryboard.Stop();
            _activeMovieTransitionStoryboard = null;
        }

        PageContent.Opacity = 1.0;
        if (PageContent.RenderTransform is TranslateTransform pageTt)
        {
            pageTt.X = 0;
            pageTt.Y = 0;
        }

        MovieBodyPanel.Opacity = 1.0;
        if (MovieBodyPanel.RenderTransform is TranslateTransform bodyTt)
        {
            bodyTt.X = 0;
            bodyTt.Y = 0;
        }
    }

    private static TranslateTransform EnsureTranslateTransform(UIElement element)
    {
        if (element.RenderTransform is TranslateTransform existing)
        {
            return existing;
        }

        var created = new TranslateTransform();
        element.RenderTransform = created;
        return created;
    }

    private int FindCollectionPartIndex(MovieRecord record)
    {
        if (_loadedCollectionParts.Count == 0)
        {
            return -1;
        }

        int? tmdbId = int.TryParse(record.ExternalId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : (record.Id > 0 && AppServices.IsAvailable ? AppServices.GetMovieTmdbId(record.Id) : null);

        for (var i = 0; i < _loadedCollectionParts.Count; i++)
        {
            var entry = _loadedCollectionParts[i];
            if ((record.Id > 0 && entry.LocalId == record.Id)
                || (tmdbId is > 0 && entry.Part.TmdbId == tmdbId.Value))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Two-phase directional slide-out -> invisible swap -> slide-in on MovieBodyPanel (keeping
    /// CollectionSection rock-steady in place) when navigating between parts of the same collection,
    /// or gentle vertical lift on PageContent when switching between unrelated movies.
    /// </summary>
    private void PlayMovieTransition()
    {
        var direction = _pendingSlideInDirection;
        _pendingSlideInDirection = 0;
        ResetMovieTransition();

        UIElement target = direction != 0 ? MovieBodyPanel : PageContent;
        var translateTransform = EnsureTranslateTransform(target);
        if (!_uiSettings.AnimationsEnabled)
        {
            target.Opacity = 1.0;
            translateTransform.X = 0;
            translateTransform.Y = 0;
            return;
        }

        target.Opacity = 0.0;
        var duration = TimeSpan.FromMilliseconds(220);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var opacityAnim = new DoubleAnimation
        {
            From = 0.0,
            To = 1.0,
            Duration = duration,
            EasingFunction = ease
        };
        Storyboard.SetTarget(opacityAnim, target);
        Storyboard.SetTargetProperty(opacityAnim, "Opacity");

        DoubleAnimation slideAnim;
        if (direction != 0)
        {
            double visualDir = FlowDirection == FlowDirection.RightToLeft ? -direction : direction;
            double startX = 28.0 * visualDir;
            translateTransform.X = startX;
            translateTransform.Y = 0;
            slideAnim = new DoubleAnimation
            {
                From = startX,
                To = 0.0,
                Duration = duration,
                EasingFunction = ease
            };
            Storyboard.SetTarget(slideAnim, translateTransform);
            Storyboard.SetTargetProperty(slideAnim, "X");
        }
        else
        {
            translateTransform.X = 0;
            translateTransform.Y = 12.0;
            slideAnim = new DoubleAnimation
            {
                From = 12.0,
                To = 0.0,
                Duration = duration,
                EasingFunction = ease
            };
            Storyboard.SetTarget(slideAnim, translateTransform);
            Storyboard.SetTargetProperty(slideAnim, "Y");
        }

        var storyboard = new Storyboard();
        storyboard.Children.Add(opacityAnim);
        storyboard.Children.Add(slideAnim);

        storyboard.Completed += (_, _) =>
        {
            target.Opacity = 1.0;
            translateTransform.X = 0;
            translateTransform.Y = 0;
            if (ReferenceEquals(_activeMovieTransitionStoryboard, storyboard))
            {
                _activeMovieTransitionStoryboard = null;
            }
        };

        _activeMovieTransitionStoryboard = storyboard;
        try
        {
            storyboard.Begin();
        }
        catch
        {
            ResetMovieTransition();
        }
    }

    private void StartDirectionalCollectionSwitch(MovieRecord targetRecord, int direction)
    {
        if (!_uiSettings.AnimationsEnabled || direction == 0)
        {
            _pendingSlideInDirection = direction;
            MovieSelected?.Invoke(this, targetRecord);
            return;
        }

        ResetMovieTransition();
        var generation = _transitionGeneration;
        var translateTransform = EnsureTranslateTransform(MovieBodyPanel);
        double visualDir = FlowDirection == FlowDirection.RightToLeft ? -direction : direction;
        double exitX = -24.0 * visualDir;
        translateTransform.X = 0;
        translateTransform.Y = 0;

        var duration = TimeSpan.FromMilliseconds(110);
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };

        var opacityAnim = new DoubleAnimation
        {
            From = MovieBodyPanel.Opacity,
            To = 0.0,
            Duration = duration,
            EasingFunction = ease
        };
        Storyboard.SetTarget(opacityAnim, MovieBodyPanel);
        Storyboard.SetTargetProperty(opacityAnim, "Opacity");

        var slideAnim = new DoubleAnimation
        {
            From = 0.0,
            To = exitX,
            Duration = duration,
            EasingFunction = ease
        };
        Storyboard.SetTarget(slideAnim, translateTransform);
        Storyboard.SetTargetProperty(slideAnim, "X");

        var storyboard = new Storyboard();
        storyboard.Children.Add(opacityAnim);
        storyboard.Children.Add(slideAnim);

        storyboard.Completed += (_, _) =>
        {
            if (generation != _transitionGeneration)
            {
                return;
            }

            if (ReferenceEquals(_activeMovieTransitionStoryboard, storyboard))
            {
                _activeMovieTransitionStoryboard = null;
            }

            _pendingSlideInDirection = direction;
            MovieSelected?.Invoke(this, targetRecord);
        };

        _activeMovieTransitionStoryboard = storyboard;
        try
        {
            storyboard.Begin();
        }
        catch
        {
            ResetMovieTransition();
            MovieSelected?.Invoke(this, targetRecord);
        }
    }

    private void RenderCollectionStrip(
        int collectionId,
        string collectionName,
        IReadOnlyList<(TBDMovies.Domain.Metadata.Contracts.MovieCollectionPart Part, int? LocalId)> parts,
        int inLibraryCount,
        int currentTmdbId)
    {
        var transparentBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        var accentBrush = ThemeService.ResolveThemeBrush("AccentFillColorDefaultBrush", transparentBrush)!;
        var ownedBg = ThemeService.ResolveThemeBrush("SystemFillColorSuccessBackgroundBrush", transparentBrush)!;
        var ownedFg = ThemeService.ResolveThemeBrush("SystemFillColorSuccessBrush", transparentBrush)!;
        var missingBg = ThemeService.ResolveThemeBrush("LayerFillColorAltBrush", transparentBrush)!;
        var missingFg = ThemeService.ResolveThemeBrush("FigmaTextSecondaryBrush", transparentBrush)!;

        var cards = new List<CollectionPartCard>(parts.Count);
        foreach (var (part, localId) in parts)
        {
            bool isOwned = localId is > 0;
            bool isCurrent = currentTmdbId > 0 && part.TmdbId == currentTmdbId;
            var record = new MovieRecord(
                localId ?? 0,
                part.Title,
                part.Year ?? 0,
                string.Empty,
                part.Rating ?? 0,
                [],
                string.Empty,
                HasLocalFile: isOwned,
                PosterReference: part.PosterReference,
                ExternalId: part.TmdbId.ToString(CultureInfo.InvariantCulture),
                CollectionId: collectionId,
                CollectionName: collectionName);

            cards.Add(new CollectionPartCard(
                Record: record,
                Title: part.Title,
                YearText: part.Year is > 0 ? LocalizationService.Digits(part.Year.Value.ToString(CultureInfo.InvariantCulture)) : string.Empty,
                YearVisibility: part.Year is > 0 ? Visibility.Visible : Visibility.Collapsed,
                PosterSource: record.PosterSource,
                StatusLabel: LocalizationService.Text(isOwned ? "InLibrary" : "MissingFromLibrary"),
                BadgeBackground: isOwned ? ownedBg : missingBg,
                BadgeForeground: isOwned ? ownedFg : missingFg,
                CardBorderBrush: isCurrent ? accentBrush : transparentBrush,
                CardBorderThickness: isCurrent ? new Thickness(2) : new Thickness(0),
                IsCurrentMovie: isCurrent));
        }

        CollectionHeadingText.Text = LocalizationService.Format("CollectionSectionHeadingFormat", collectionName);
        CollectionCountText.Text = LocalizationService.Format("CollectionOwnedCountFormat", inLibraryCount, cards.Count);
        CollectionPartsRepeater.ItemsSource = cards.ToArray();
        CollectionSection.Visibility = Visibility.Visible;
    }

    private async void LoadCollectionStrip(MovieRecord movie)
    {
        var request = _collectionRequests.Begin();
        int.TryParse(movie.ExternalId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var currentTmdbId);

        var isSameLoadedCollection = _loadedCollectionId is > 0
            && _loadedCollectionParts.Count > 0
            && ((movie.CollectionId is > 0 && movie.CollectionId == _loadedCollectionId)
                || (movie.CollectionId is null or <= 0
                    && currentTmdbId > 0
                    && _loadedCollectionParts.Any(p => p.Part.TmdbId == currentTmdbId)));

        if (isSameLoadedCollection)
        {
            RenderCollectionStrip(
                _loadedCollectionId!.Value,
                _loadedCollectionName,
                _loadedCollectionParts,
                _loadedCollectionInLibraryCount,
                currentTmdbId);
            return;
        }

        _loadedCollectionId = null;
        _loadedCollectionName = string.Empty;
        _loadedCollectionInLibraryCount = 0;
        _loadedCollectionParts = [];
        CollectionSection.Visibility = Visibility.Collapsed;
        CollectionPartsRepeater.ItemsSource = Array.Empty<CollectionPartCard>();

        if (!AppServices.IsAvailable || AppServices.Metadata is not { IsConfigured: true } metadata)
        {
            return;
        }

        try
        {
            int? collectionId = movie.CollectionId;
            if (collectionId is null or <= 0 && currentTmdbId > 0)
            {
                var meta = await metadata.GetMovieAsync(currentTmdbId.ToString(CultureInfo.InvariantCulture), request.Token).ConfigureAwait(false);
                if (!request.IsCurrent || meta?.CollectionId is not > 0) return;
                collectionId = meta.CollectionId;
            }

            if (collectionId is not > 0) return;

            if (!_collectionCache.TryGetValue(collectionId.Value, out var collection))
            {
                collection = await metadata.GetMovieCollectionAsync(collectionId.Value, request.Token).ConfigureAwait(false);
                if (collection is not null)
                {
                    _collectionCache[collectionId.Value] = collection;
                }
            }

            if (!request.IsCurrent || collection is null || collection.Parts.Length <= 1) return;

            var localTmdbToId = await Task.Run(() =>
            {
                request.Token.ThrowIfCancellationRequested();
                var map = new Dictionary<int, int>();
                foreach (var localMovie in AppServices.Library.ListMovies())
                {
                    if (!string.IsNullOrWhiteSpace(localMovie.ExternalId) &&
                        int.TryParse(localMovie.ExternalId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var mTmdb) &&
                        mTmdb > 0)
                    {
                        map.TryAdd(mTmdb, localMovie.Id);
                    }
                }
                return map;
            }, request.Token).ConfigureAwait(false);

            var resolvedParts = new List<(TBDMovies.Domain.Metadata.Contracts.MovieCollectionPart Part, int? LocalId)>(collection.Parts.Length);
            int ownedCount = 0;
            foreach (var part in collection.Parts)
            {
                int? localId = localTmdbToId.TryGetValue(part.TmdbId, out var id) ? id : null;
                if (localId is > 0) ownedCount++;
                resolvedParts.Add((part, localId));
            }

            DispatcherQueue?.TryEnqueue(() =>
            {
                if (!request.IsCurrent) return;

                _loadedCollectionId = collectionId.Value;
                _loadedCollectionName = collection.Name;
                _loadedCollectionInLibraryCount = ownedCount;
                _loadedCollectionParts = resolvedParts;

                RenderCollectionStrip(
                    collectionId.Value,
                    collection.Name,
                    resolvedParts,
                    ownedCount,
                    currentTmdbId);
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MovieDetailsPage] LoadCollectionStrip failed: {ex.Message}");
        }
    }

    private void CollectionPart_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: CollectionPartCard card } && !card.IsCurrentMovie)
        {
            var currentIndex = FindCollectionPartIndex(_movie);
            var targetIndex = FindCollectionPartIndex(card.Record);
            var direction = currentIndex >= 0 && targetIndex >= 0 && targetIndex != currentIndex
                ? (targetIndex > currentIndex ? 1 : -1)
                : 0;
            StartDirectionalCollectionSwitch(card.Record, direction);
        }
    }

    private void GenreChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string genre } && !string.IsNullOrWhiteSpace(genre))
        {
            GenreRequested?.Invoke(this, genre);
        }
    }

    private void YearButton_Click(object sender, RoutedEventArgs e)
    {
        if (_movie.Year > 0)
        {
            YearRequested?.Invoke(this, _movie.Year);
        }
    }

    private void DiscoverSubtitlesAsync(MovieRecord movie)
    {
        var request = _subtitleRequests.Begin();
        MovieSubtitlesRepeater.ItemsSource = null;

        if (!movie.HasLocalFile || string.IsNullOrWhiteSpace(movie.FilePath)) return;

        var primaryPath = movie.FilePath;
        var files = movie.Files.ToList();

        _ = Task.Run(() =>
        {
            try
            {
                var primarySubs = AppServices.Subtitles.DetectSubtitles(primaryPath);
                var primaryBadges = primarySubs.Select(SubtitleBadgeModel.FromDetectedSubtitle).ToArray();

                var fileSubMap = new Dictionary<string, IReadOnlyList<SubtitleBadgeModel>>(StringComparer.OrdinalIgnoreCase);
                fileSubMap[primaryPath] = primaryBadges;

                foreach (var f in files)
                {
                    if (request.Token.IsCancellationRequested) return;
                    if (!string.IsNullOrWhiteSpace(f.FilePath) && !fileSubMap.ContainsKey(f.FilePath))
                    {
                        var subs = AppServices.Subtitles.DetectSubtitles(f.FilePath);
                        fileSubMap[f.FilePath] = subs.Select(SubtitleBadgeModel.FromDetectedSubtitle).ToArray();
                    }
                }

                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!request.IsCurrent || _movie.Id != movie.Id) return;

                    _fileSubtitles.Clear();
                    foreach (var pair in fileSubMap)
                    {
                        _fileSubtitles[pair.Key] = pair.Value;
                    }

                    var activePrimaryBadges = _movie.FilePath is not null
                        && _fileSubtitles.TryGetValue(_movie.FilePath, out var currentPrimary)
                        ? currentPrimary.ToArray()
                        : primaryBadges;
                    MovieSubtitlesRepeater.ItemsSource = activePrimaryBadges;

                    var updatedFiles = _movie.Files.Select(f =>
                        f with { Subtitles = _fileSubtitles.GetValueOrDefault(f.FilePath) ?? Array.Empty<SubtitleBadgeModel>() }
                    ).ToList();
                    _movie = _movie with { MediaFiles = updatedFiles };

                    if (updatedFiles.Count > 1)
                    {
                        MediaFilesRepeater.ItemsSource = updatedFiles.ToArray();
                    }
                });
            }
            catch
            {
                // Subtitle detection is purely additive; failures must never block details
            }
        });
    }

    private async void DownloadMovieSubtitlesButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_movie.FilePath) || _subtitleDialogOpen) return;

        // Claim before showing (B4-M7): a double-click queued a second dialog whose
        // download landed as a ".2." duplicate.
        _subtitleDialogOpen = true;
        try
        {
            var success = await SubtitleDialog.ShowAsync(
                parent: this,
                title: _movie.CanonicalTitle ?? _movie.Title,
                targetMediaFilePath: _movie.FilePath,
                externalId: _movie.ExternalId,
                mediaType: "movie");

            if (success)
            {
                DiscoverSubtitlesAsync(_movie);
            }
        }
        catch (Exception error)
        {
            ReportFailure(error);
        }
        finally
        {
            _subtitleDialogOpen = false;
        }
    }

    private async void DownloadFileSubtitlesButton_Click(object sender, RoutedEventArgs e)
    {
        if (_subtitleDialogOpen) return;
        if (sender is Button { Tag: MovieFileRecord fileRecord } && !string.IsNullOrWhiteSpace(fileRecord.FilePath))
        {
            _subtitleDialogOpen = true;
            try
            {
                var success = await SubtitleDialog.ShowAsync(
                    parent: this,
                    title: _movie.CanonicalTitle ?? _movie.Title,
                    targetMediaFilePath: fileRecord.FilePath,
                    externalId: _movie.ExternalId,
                    mediaType: "movie");

                if (success)
                {
                    DiscoverSubtitlesAsync(_movie);
                }
            }
            catch (Exception error)
            {
                ReportFailure(error);
            }
            finally
            {
                _subtitleDialogOpen = false;
            }
        }
    }

    private void SubtitleContextFlyout_Opening(object sender, object e)
    {
        if (sender is MenuFlyout flyout && flyout.Items.Count >= 2)
        {
            if (flyout.Items[0] is MenuFlyoutItem openItem)
            {
                openItem.Text = LocalizationService.Text("OpenFolder");
            }

            if (flyout.Items[1] is MenuFlyoutItem removeItem)
            {
                removeItem.Text = LocalizationService.Text("RemoveSubtitle");
            }
        }
    }

    private async void SubtitleOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { Tag: SubtitleBadgeModel badge } || string.IsNullOrWhiteSpace(badge.FilePath))
        {
            return;
        }

        var request = _actionRequests.Begin();
        try
        {
            var result = await AppServices.MediaFileActions.OpenContainingFolderAsync(badge.FilePath, request.Token);
            if (!request.IsCurrent) return;
            await PresentActionResultAsync(result.Status);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (request.IsCurrent) ReportFailure(error);
        }
    }

    private async void SubtitleRemove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { Tag: SubtitleBadgeModel badge } || string.IsNullOrWhiteSpace(badge.FilePath))
        {
            return;
        }

        try
        {
            var confirmDialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                RequestedTheme = ThemeService.ElementTheme,
                FlowDirection = LocalizationService.FlowDirection,
                Title = LocalizationService.Text("RemoveSubtitle"),
                Content = new TextBlock
                {
                    Text = LocalizationService.Format("RemoveSubtitleConfirm", badge.FileName),
                    TextWrapping = TextWrapping.Wrap
                },
                PrimaryButtonText = LocalizationService.Text("RemoveSubtitle"),
                CloseButtonText = LocalizationService.Text("Cancel"),
                DefaultButton = ContentDialogButton.Close
            };

            var choice = await ContentDialogCoordinator.ShowAsync(confirmDialog);
            if (choice != ContentDialogResult.Primary)
            {
                return;
            }

            var pathToDelete = badge.FilePath;
            var extension = Path.GetExtension(pathToDelete).ToLowerInvariant();
            if (extension is not (".srt" or ".ass" or ".vtt" or ".sub" or ".ssa"))
            {
                await ShowMessageAsync(
                    LocalizationService.Text("Failed"),
                    "Only subtitle files (.srt, .ass, .vtt, .sub, .ssa) can be removed.");
                return;
            }

            var approvedRoots = await Task.Run(() =>
                ApprovedRootsReader.ResolveApprovedRoots(
                    AppServices.SettingsStore,
                    dataFolder: null,
                    verifyDirectoryExists: true));

            Func<IReadOnlyList<string>, SmartCleanupDeleteResult>? batchDeleter =
                RecycleBinFileDeleter.IsRecycleBinSupportedPath(pathToDelete)
                    ? RecycleBinFileDeleter.RecycleFiles
                    : null;

            var deleteResult = await SmartCleanupService.DeleteFilesSafelyAsync(
                new[] { pathToDelete },
                approvedRoots,
                batchDeleter);

            if (deleteResult.Errors.Count > 0)
            {
                await ShowMessageAsync(
                    LocalizationService.Text("Failed"),
                    string.Join(Environment.NewLine, deleteResult.Errors));
            }

            DiscoverSubtitlesAsync(_movie);
        }
        catch (Exception error)
        {
            ReportFailure(error);
        }
    }

    /// <summary>
    /// Confirms off the UI thread whether the file's storage is reachable. When it is not, the page shows
    /// "storage unavailable" and disables the actions that imply an openable file, rather than presenting
    /// an offline-drive file as available. The catalog row is not changed. A stale result (the page moved
    /// to another movie) is ignored.
    /// </summary>
    private void ProbeStorageAvailability(MovieRecord movie)
    {
        if (movie.Files.Count == 0) return;
        var path = movie.FilePath;
        var request = _availabilityRequests.Begin();
        MediaFilesRepeater.ItemsSource = movie.Files.Select(file => file with
        {
            Availability = LocalizationService.Text("UnknownMedia"),
            AvailabilityKey = "UnknownMedia",
            IsPresent = false,
            Subtitles = _fileSubtitles.GetValueOrDefault(file.FilePath) ?? file.Subtitles
        }).ToArray();
        PresentText.Text = LocalizationService.Text("UnknownMedia");
        _ = Task.Run(() =>
        {
            IReadOnlySet<string>? unavailable = null;
            try
            {
                unavailable = AppServices.UnavailableStoragePaths(movie.Files.Select(file => file.FilePath), request.Token);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception) { /* Leave availability unknown; never mark storage failure as missing. */ }

            // Probe every listed file, not just the primary (B2-M6). A bare
            // File.Exists == false is ambiguous (access denied, path too long, a share
            // dropping between the root probe and the stat), so MISSING is persisted only
            // after a confirmed-reachable re-probe: storage still reachable, the parent
            // directory exists and can actually be listed, and the file is still absent.
            // Anything else stays Unknown and the catalog row is left untouched.
            var missingPaths = new HashSet<string>(StringComparer.Ordinal);
            var ambiguousPaths = new HashSet<string>(StringComparer.Ordinal);
            var presentPaths = new HashSet<string>(StringComparer.Ordinal);
            if (unavailable is not null)
            {
                foreach (var file in movie.Files)
                {
                    if (unavailable.Contains(file.FilePath))
                    {
                        continue;
                    }

                    try
                    {
                        if (File.Exists(file.FilePath))
                        {
                            presentPaths.Add(file.FilePath);
                            continue;
                        }

                        var parent = Path.GetDirectoryName(file.FilePath);
                        var parentListable = false;
                        if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                        {
                            try
                            {
                                using var entries = Directory.EnumerateFileSystemEntries(parent).GetEnumerator();
                                _ = entries.MoveNext();
                                parentListable = true;
                            }
                            catch (Exception)
                            {
                                parentListable = false;
                            }
                        }

                        var stillReachable = parentListable
                            && !AppServices.UnavailableStoragePaths([file.FilePath], request.Token)
                                .Contains(file.FilePath);
                        if (stillReachable && !File.Exists(file.FilePath))
                        {
                            missingPaths.Add(file.FilePath);
                            // Persist against the file's own id; the primary file may only
                            // carry its id on the movie record.
                            var persistId = file.MediaFileId > 0
                                ? file.MediaFileId
                                : string.Equals(file.FilePath, path, StringComparison.Ordinal)
                                    ? movie.MediaFileId
                                    : null;
                            if (persistId is int id && id > 0)
                            {
                                // D-A25: conditional on the probed path — a
                                // relink of this row during the slow probe
                                // must not mark the new path MISSING.
                                AppServices.MarkMediaFileMissingIfPathUnchanged(id, file.FilePath);
                            }
                        }
                        else
                        {
                            ambiguousPaths.Add(file.FilePath);
                        }
                    }
                    catch (OperationCanceledException) { return; }
                    catch (Exception)
                    {
                        ambiguousPaths.Add(file.FilePath);
                    }
                }
            }

            bool fileMissingOnDisk = path is not null && missingPaths.Contains(path);

            DispatcherQueue.TryEnqueue(() =>
            {
                if (!request.IsCurrent || _movie.Id != movie.Id
                    || !string.Equals(_movie.FilePath, path, StringComparison.Ordinal)) return;

                if (fileMissingOnDisk)
                {
                    _movie = _movie with { HasLocalFile = false };
                }

                foreach (var file in movie.Files)
                    _fileAvailability[file.FilePath] = unavailable is null ? "UnknownMedia" :
                        unavailable.Contains(file.FilePath) ? "StorageUnavailable" :
                        missingPaths.Contains(file.FilePath) ? "Missing" :
                        ambiguousPaths.Contains(file.FilePath) ? "UnknownMedia" :
                        presentPaths.Contains(file.FilePath) ? "Present" : file.AvailabilityKey;
                LocalizeFileAvailability();
                _storageUnavailable = path is not null && unavailable?.Contains(path) == true;
                var effectiveHasLocalFile = _movie.HasLocalFile && !fileMissingOnDisk;
                PresentText.Text = LocalizationService.Text(unavailable is null ? "UnknownMedia" :
                    _storageUnavailable ? "StorageUnavailable" : effectiveHasLocalFile ? "Present" : "Missing");

                var isLocalCatalogEntry = _movie.Id > 0;
                var canOpenFile = isLocalCatalogEntry && effectiveHasLocalFile && !_storageUnavailable && !_isOrganizing;
                PlayButton.Visibility = isLocalCatalogEntry ? Visibility.Visible : Visibility.Collapsed;
                UpdatePlayButtonVisuals(canOpenFile, isLocalCatalogEntry && !effectiveHasLocalFile);
                OpenFolderButton.IsEnabled = canOpenFile;
                OrganizeButton.IsEnabled = MoveMovieButton.IsEnabled = canOpenFile;
                DownloadMovieSubtitlesButton.Visibility = isLocalCatalogEntry && effectiveHasLocalFile ? Visibility.Visible : Visibility.Collapsed;
                DownloadMovieSubtitlesButton.IsEnabled = canOpenFile;
                MissingBadge.Visibility = isLocalCatalogEntry && !effectiveHasLocalFile ? Visibility.Visible : Visibility.Collapsed;
            });
        });
    }

    public static string AddSubtitleLabel => LocalizationService.Text("AddSubtitleShort");

    public void ApplyLocalization()
    {
        DownloadMovieSubtitlesText.Text = LocalizationService.Text("DownloadSubtitles");
        FlowDirection = LocalizationService.FlowDirection;
        Root.FlowDirection = LocalizationService.FlowDirection;
        var flyoutPlacement = LocalizationService.FlowDirection == FlowDirection.RightToLeft
            ? Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight
            : Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft;
        AddToListFlyout.Placement = flyoutPlacement;
        MatchFlyout.Placement = flyoutPlacement;
        MarkOnDateFlyout.Placement = flyoutPlacement;

        KindText.Text = LocalizationService.Text("Movie");
        MissingBadgeText.Text = LocalizationService.Text("Missing");
        MovieTitleCopiedText.Text = LocalizationService.Text("TitleCopied");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(MovieTitleText, LocalizationService.Text("CustomTitleAccessibleHelp"));
        Root.Language = LocalizationService.Culture.Name;
        OriginalTitleText.Text = string.IsNullOrWhiteSpace(_movie.OriginalTitle)
            ? string.Empty
            : LocalizationService.Format("OriginalTitleFormat", _movie.OriginalTitle);
        OriginalTitleText.Visibility = string.IsNullOrWhiteSpace(_movie.OriginalTitle) || string.Equals(_movie.Title, _movie.OriginalTitle, StringComparison.OrdinalIgnoreCase)
            ? Visibility.Collapsed
            : Visibility.Visible;

        UpdatePlayButtonVisuals(PlayButton.IsEnabled, _isRelinkMode);
        OpenFolderText.Text = LocalizationService.Text("OpenFolder");
        AddToListText.Text = LocalizationService.Text("AddToList");
        OrganizeText.Text = LocalizationService.Text("OrganizationRename");
        MoveMovieText.Text = LocalizationService.Text("MovieMoveAction");
        RefreshMetadataMenuItem.Text = LocalizationService.Text("RefreshMetadata");
        ChangeMatchButton.Text = LocalizationService.Text("DetailsChangeMatch");
        MoreRefreshMetadataItem.Text = LocalizationService.Text("RefreshMetadata");
        MoreChangeMatchItem.Text = LocalizationService.Text("DetailsChangeMatch");
        MoveToSeriesItem.Text = LocalizationService.Text("AddOrMoveToSeries");
        RemoveFromLibraryItem.Text = LocalizationService.Text("RemoveFromLibrary");
        MoreButton.SetValue(AutomationProperties.NameProperty, LocalizationService.Text("MoreOptions"));
        var moreOptionsLabel = LocalizationService.Text("MoreOptions");
        ToolTipService.SetToolTip(MoreButton, moreOptionsLabel);
        AutomationProperties.SetName(MoreButton, moreOptionsLabel);
        OpenOnTmdbItem.Text = LocalizationService.Text("OpenOnTmdb");
        OpenOnLetterboxdItem.Text = LocalizationService.Text("OpenOnLetterboxd");
        CloudOnlyNoticeText.Text = LocalizationService.Text("CloudOnlyDetailsNotice");
        UpdateExternalLinksVisibility();
        FileDetailsTitleText.Text = LocalizationService.Text(_movie.HasMultipleFilesListed || _movie.FileCount > 1 ? "DetailsLocalFiles" : "DetailsLocalFile");
        MetadataStatusText.Text = LocalizationService.Text(_movie.HasPendingMetadata ? "DetailsUnmatched" : _movie.ReviewMatch ? "ReviewMatch" : "Matched");
        DateAddedText.Text = _movie.DateAdded == default ? string.Empty : LocalizationService.Format("DetailsDateAdded",
            LocalizationService.Digits(_movie.DateAdded.ToLocalTime().ToString("d", LocalizationService.Culture)));
        DateAddedText.Visibility = _movie.DateAdded == default ? Visibility.Collapsed : Visibility.Visible;
        UpdateOverview();
        NoFileText.Text = LocalizationService.Text("NoLocalFile");
        NoFileHelpText.Text = LocalizationService.Text("NoLocalFileHelp");
        LocalizeFileAvailability();
        OverviewTitleText.Text = LocalizationService.Text("Overview");

        ActivityTitleText.Text = LocalizationService.Text("DetailsWatchActivity");
        ActivityHelpText.Text = LocalizationService.Text("ActivityHelp");
        WatchingTitleText.Text = LocalizationService.Text("Watching");
        MarkWatchedText.Text = LocalizationService.Text("MarkWatched");
        WatchedDateLabel.Text = LocalizationService.Text("PickCustomDate");
        WatchedDatePicker.Language = LocalizationService.Culture.Name;
        WatchedDatePicker.PlaceholderText = string.Empty;
        WatchedDatePicker.PlaceholderText = LocalizationService.Text("PickDate");
        MarkOnDateButton.Content = LocalizationService.Text("MarkOnDate");
        HistoryTitleText.Text = LocalizationService.Format("DetailsViewings", LocalizationService.Number(_history.Count));
        UpdatePathActionLabels();
        NoHistoryText.Text = LocalizationService.Text("NoWatchesHelp");

        UpdatePreferenceVisuals();
        UpdateWatchlistVisuals();
        UpdateHeroRateButtonVisuals();
        RelabelHistory();
        UpdateMatchButtonVisuals();
    }

    private bool _isRelinkMode;

    private void OnPlaybackEnded(object? sender, int mediaFileId)
    {
        var currentMovie = _movie;
        if (currentMovie.Id <= 0) return;
        var isOurFile = currentMovie.MediaFileId == mediaFileId || currentMovie.Files.Any(f => f.MediaFileId == mediaFileId);
        if (isOurFile)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_movie.Id == currentMovie.Id)
                {
                    UpdatePlayButtonVisuals(PlayButton.IsEnabled, _isRelinkMode);
                    ReloadPersonalState();
                }
            });
        }
    }

    private void UpdatePlayButtonVisuals(bool canOpenFile, bool isMissing)
    {
        _isRelinkMode = isMissing && !_storageUnavailable && !_isOrganizing && _movie.Id > 0;
        if (_isRelinkMode)
        {
            PlayButton.IsEnabled = true;
            PlayGlyph.Glyph = "\uE71B";
            PlayText.Text = LocalizationService.Text("Relink");
            ToolTipService.SetToolTip(PlayButton, LocalizationService.Text("RelinkTitle"));
            PlayButton.SetValue(AutomationProperties.NameProperty, LocalizationService.Text("RelinkTitle"));
        }
        else
        {
            PlayButton.IsEnabled = canOpenFile;
            var resumeSeconds = canOpenFile && _movie.Id > 0 && AppServices.IsAvailable
                ? AppServices.GetMovieResumeSeconds(_movie.Id)
                : null;
            var playLabel = resumeSeconds is double pos
                ? LocalizationService.Digits(LocalizationService.Format("ResumeFromFormat", AppServices.FormatResumeTimestamp(pos)))
                : LocalizationService.Text("PlayMovie");
            PlayGlyph.Glyph = "\uE768";
            PlayText.Text = playLabel;
            ToolTipService.SetToolTip(PlayButton, playLabel);
            PlayButton.SetValue(AutomationProperties.NameProperty, playLabel);
        }
    }

    private async Task RelinkMovieFileAsync()
    {
        var movieId = _movie.Id;
        var expectedPath = _movie.FilePath ?? string.Empty;
        var mediaFileId = _movie.MediaFileId ?? _movie.Files.FirstOrDefault()?.MediaFileId;
        if (movieId <= 0)
        {
            return;
        }

        var request = _actionRequests.Begin();
        string? pendingPreviewId = null;

        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            foreach (var extension in MediaFormatPolicy.SupportedVideoExtensions)
            {
                picker.FileTypeFilter.Add(extension);
            }
            WinRT.Interop.InitializeWithWindow.Initialize(picker, MainWindow.WindowHandle);

            var picked = await picker.PickSingleFileAsync();
            if (picked is null || !request.IsCurrent || _movie.Id != movieId)
            {
                return;
            }

            var candidatePath = picked.Path;
            if (mediaFileId is null)
            {
                var fileLength = await Task.Run(() => new FileInfo(candidatePath).Length);
                if (!request.IsCurrent || _movie.Id != movieId)
                {
                    return;
                }

                var linkMessage = LocalizationService.Format(
                    "RelinkConfirmMessage",
                    _movie.Title,
                    candidatePath,
                    fileLength);

                var linkDialog = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    RequestedTheme = ThemeService.ElementTheme,
                    FlowDirection = LocalizationService.FlowDirection,
                    Title = LocalizationService.Text("RelinkTitle"),
                    Content = linkMessage,
                    PrimaryButtonText = LocalizationService.Text("Confirm"),
                    CloseButtonText = LocalizationService.Text("Cancel"),
                    DefaultButton = ContentDialogButton.Primary,
                };

                var linkDialogResult = await ContentDialogCoordinator.ShowAsync(linkDialog);
                if (linkDialogResult != ContentDialogResult.Primary || !request.IsCurrent || _movie.Id != movieId)
                {
                    return;
                }

                var movieTitle = _movie.Title;
                await Task.Run(() =>
                {
                    // The no-file decision came from a snapshot taken before the picker/dialog;
                    // re-check so a file linked meanwhile is not duplicated/orphaned.
                    if (AppServices.MediaFilesForMovie(movieId).Count > 0)
                    {
                        throw new RelinkValidationException(
                            RelinkFailureKind.AlreadyLinked,
                            "Movie already has a linked media file.",
                            owningTitle: movieTitle);
                    }

                    AppServices.Reconciliation.LinkFileToMovie(
                        movieId,
                        candidatePath,
                        () => request.Token.IsCancellationRequested);
                });

                if (!request.IsCurrent || _movie.Id != movieId)
                {
                    return;
                }

                LoadMovie(movieId);
                ShowStatusToast(LocalizationService.Text("RelinkSuccess"));
                return;
            }

            var (relinkFileLength, prepared) = await Task.Run(() =>
            {
                var size = new FileInfo(candidatePath).Length;
                var preview = AppServices.Reconciliation.PrepareMediaRelink(
                    mediaFileId.Value,
                    candidatePath,
                    () => request.Token.IsCancellationRequested);
                return (size, preview);
            });
            pendingPreviewId = prepared.PreviewId;

            if (!request.IsCurrent || _movie.Id != movieId)
            {
                return;
            }

            var message = LocalizationService.Format(
                "RelinkConfirmMessage",
                expectedPath,
                candidatePath,
                relinkFileLength);

            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                RequestedTheme = ThemeService.ElementTheme,
                FlowDirection = LocalizationService.FlowDirection,
                Title = LocalizationService.Text("RelinkTitle"),
                Content = message,
                PrimaryButtonText = LocalizationService.Text("Confirm"),
                CloseButtonText = LocalizationService.Text("Cancel"),
                DefaultButton = ContentDialogButton.Primary,
            };

            var dialogResult = await ContentDialogCoordinator.ShowAsync(dialog);
            if (dialogResult != ContentDialogResult.Primary || !request.IsCurrent || _movie.Id != movieId)
            {
                return;
            }

            await Task.Run(() => AppServices.Reconciliation.ConfirmMediaRelink(
                prepared.PreviewId,
                () => request.Token.IsCancellationRequested));
            pendingPreviewId = null;

            if (!request.IsCurrent || _movie.Id != movieId)
            {
                return;
            }

            LoadMovie(movieId);

            ShowStatusToast(LocalizationService.Text("RelinkSuccess"));
        }
        catch (OperationCanceledException) { }
        catch (RelinkValidationException ex)
        {
            if (request.IsCurrent && _movie.Id == movieId)
            {
                await ShowMessageAsync(
                    LocalizationService.Text("Failed"),
                    FormatRelinkValidationError(ex));
            }
        }
        catch (Exception)
        {
            if (request.IsCurrent && _movie.Id == movieId)
            {
                await ShowMessageAsync(
                    LocalizationService.Text("Failed"),
                    LocalizationService.Text("RelinkFailedHelp"));
            }
        }
        finally
        {
            if (pendingPreviewId is not null)
            {
                AppServices.Reconciliation.DiscardMediaRelinkPreview(pendingPreviewId);
            }
        }
    }

    private static string FormatRelinkValidationError(RelinkValidationException ex) => ex.Kind switch
    {
        RelinkFailureKind.AlreadyLinked when !string.IsNullOrWhiteSpace(ex.OwningTitle) =>
            LocalizationService.Format("RelinkAlreadyLinkedFormat", ex.OwningTitle),
        RelinkFailureKind.SizeMismatch when ex.ExpectedSize is long expected && ex.ActualSize is long actual =>
            LocalizationService.Format(
                "RelinkSizeMismatchFormat",
                LocalizationService.Digits(StorageAnalysisService.FormatBytes(expected)),
                LocalizationService.Digits(StorageAnalysisService.FormatBytes(actual))),
        RelinkFailureKind.FileInaccessible =>
            LocalizationService.Text("RelinkInaccessibleHelp"),
        _ => LocalizationService.Text("RelinkFailedHelp"),
    };

    /// <summary>
    /// Hands the file to whatever the user has registered for it. ShellExecute is the only way to
    /// honour the user's default player, and UseShellExecute is required for that.
    /// </summary>
    public void TriggerPlayFromShortcut()
    {
        if (PlayButton.IsEnabled && PlayButton.Visibility == Visibility.Visible) PlayButton_Click(PlayButton, new RoutedEventArgs());
    }

    private async void PlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isRelinkMode)
        {
            await RelinkMovieFileAsync();
            return;
        }

        await PlayMovieAsync();
    }

    private async Task PlayMovieAsync()
    {
        if (string.IsNullOrWhiteSpace(_movie.FilePath) || !_movie.HasLocalFile)
        {
            PlayButton.IsEnabled = false;
            ReportMissingFile();
            return;
        }

        var matchedFile = _movie.Files.FirstOrDefault(f =>
            string.Equals(f.FilePath, _movie.FilePath, StringComparison.OrdinalIgnoreCase));
        var mediaFileId = matchedFile?.MediaFileId ?? _movie.MediaFileId ?? 0;
        await PlayMovieFileAsync(_movie.FilePath, mediaFileId);
    }

    private async Task PlayMovieFileAsync(string filePath, int mediaFileId)
    {
        double? durationSeconds = null;
        if (!string.IsNullOrWhiteSpace(_movie.Runtime))
        {
            var digits = new string(_movie.Runtime.TakeWhile(char.IsDigit).ToArray());
            if (int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes) && minutes > 0)
            {
                durationSeconds = minutes * 60.0;
            }
        }
        int? tmdbId = int.TryParse(_movie.ExternalId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;

        var target = new PlaybackMediaTarget(
            MediaFileId: mediaFileId,
            FilePath: filePath,
            TotalDurationSeconds: durationSeconds,
            IsMovie: true,
            MovieId: _movie.Id,
            MovieTmdbId: tmdbId,
            MovieTitle: _movie.Title,
            MovieYear: _movie.Year > 0 ? _movie.Year : null);

        var request = _actionRequests.Begin();
        try
        {
            var started = await AppServices.PlaybackTracking.StartPlaybackAsync(target, CancellationToken.None);
            if (!request.IsCurrent) return;
            if (started)
            {
                AppToastService.Show(
                    LocalizationService.Format("StartedPlayingFormat", _movie.Title),
                    InfoBarSeverity.Informational);
            }
            else
            {
                var result = await AppServices.PlayMediaFileAsync(filePath, request.Token);
                if (!request.IsCurrent) return;
                if (result.ErrorCode == "PlaybackActivityNotSaved")
                {
                    await ShowMessageAsync(LocalizationService.Text("Failed"), LocalizationService.Text("PlaybackActivityNotSaved"));
                    return;
                }
                if (result.Status == TBDMovies.Domain.Library.Availability.AvailabilityInspectionStatus.Present &&
                    string.IsNullOrEmpty(result.ErrorCode))
                {
                    AppToastService.Show(
                        LocalizationService.Format("StartedPlayingFormat", _movie.Title),
                        InfoBarSeverity.Informational);
                }
                await PresentActionResultAsync(result.Status);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (request.IsCurrent) ReportFailure(error);
        }
    }

    /// <summary>Opens the containing folder with the file selected, which is what the design implies.</summary>
    private async void OpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_movie.FilePath) || !_movie.HasLocalFile)
        {
            OpenFolderButton.IsEnabled = false;
            ReportMissingFile();
            return;
        }

        var request = _actionRequests.Begin();
        try
        {
            var result = await AppServices.MediaFileActions.OpenContainingFolderAsync(_movie.FilePath, request.Token);
            if (!request.IsCurrent) return;
            await PresentActionResultAsync(result.Status);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (request.IsCurrent) ReportFailure(error);
        }
    }

    private Task PresentActionResultAsync(TBDMovies.Domain.Library.Availability.AvailabilityInspectionStatus status) =>
        status switch
        {
            TBDMovies.Domain.Library.Availability.AvailabilityInspectionStatus.Missing =>
                ShowMessageAsync(LocalizationService.Text("NoLocalFile"), LocalizationService.Text("NoLocalFileHelp")),
            TBDMovies.Domain.Library.Availability.AvailabilityInspectionStatus.StorageUnavailable =>
                ShowMessageAsync(LocalizationService.Text("Failed"), LocalizationService.Text("StorageUnavailable")),
            TBDMovies.Domain.Library.Availability.AvailabilityInspectionStatus.Error =>
                ShowMessageAsync(LocalizationService.Text("Failed"), LocalizationService.Text("Failed")),
            _ => Task.CompletedTask,
        };

    /// <summary>
    /// Collects one physical-file choice and confirms a journalled rename or explicit move.
    /// <para>
    /// The preview is prepared, the move is confirmed with the real source and destination in front of
    /// the user, and only then does the transfer run - on a worker thread, because the engine copies and
    /// hashes the file when the destination is on another volume and that would otherwise freeze the
    /// window for as long as the copy takes. Declining the confirmation discards the preview, so no
    /// operation is left parked in the service. The journal, the approved-root check and the
    /// no-overwrite rule are the coordinator's, untouched: this only decides when they run.
    /// </para>
    /// </summary>
    private async void OrganizeButton_Click(object sender, RoutedEventArgs e) => await RunOrganizationAsync(false);

    private async void MoveMovieButton_Click(object sender, RoutedEventArgs e) => await RunOrganizationAsync(true);

    private async Task RunOrganizationAsync(bool move)
    {
        if (_isOrganizing)
        {
            return;
        }

        if (_movie.MediaFileId is null || _movie.FilePath is null)
        {
            ReportMissingFile();
            return;
        }

        var movieId = _movie.Id;
        var request = _organizationRequests.Begin();
        TBDMovies.Application.Dto.OrganizationPreview? preview = null;
        IOrganizationUiActions? organization = null;
        SetOrganizing(true, move: move);

        try
        {
            organization = AppServices.Organization;
            var details = await Task.Run(() => AppServices.Library.GetMovieDetails(movieId));
            if (!request.IsCurrent) return;
            if (!details.MediaFiles.Any(f => f.Status == TBDMovies.Domain.Library.Movies.MediaFileStatus.Present))
            {
                AppToastService.Show(LocalizationService.Text("NoLocalFileHelp"), InfoBarSeverity.Warning);
                return;
            }
            var editor = new MovieOrganizationDialog(details, move, () => request.IsCurrent) { XamlRoot = XamlRoot };
            while (request.IsCurrent)
            {
                preview = await editor.ShowEditorAsync();
                if (preview is null || !request.IsCurrent) return;
                var decision = await ConfirmOrganizeAsync(preview);
                if (!request.IsCurrent || decision == ContentDialogResult.None) return;
                if (decision == ContentDialogResult.Primary) break;
                organization.DiscardOrganizationPreview(preview.PreviewId);
                preview = null; // Back returns to the same editor values and prepares a fresh identity snapshot.
            }
            if (preview is null || !request.IsCurrent) return;
            SetOrganizing(true, executing: true, move: move);
            // There is no active-transfer cancellation contract. Confirmation starts the durable operation.
            var result = await Task.Run(() => organization.ConfirmOrganization(preview.PreviewId));
            if (result.Record.State != TBDMovies.Domain.Core.Operations.OperationState.Committed)
                throw new InvalidOperationException("Operation is not committed.");
            MediaPathChanged?.Invoke(this, EventArgs.Empty);
            if (!request.IsCurrent) return;
            LoadMovie(movieId);
            if (!IsLoadedSuccessfully || _movie.Id != movieId) return;
            // In-place reload cancels the old lifetime. Guard focus during the success dialog with a fresh one.
            if (IsLoadedSuccessfully && _movie.Id == movieId) request = _organizationRequests.Begin();
            var destination = preview.Plan.Destination;
            var toastMessage = move
                ? LocalizationService.Format("MovedToFormat", destination)
                : LocalizationService.Format("RenamedToFormat", Path.GetFileName(destination));
            AppToastService.Show(
                toastMessage,
                InfoBarSeverity.Success,
                LocalizationService.Text("ViewOperationsLogAction"),
                () => AppToastService.Navigate("operations-log"));
        }
        catch (Exception)
        {
            if (request.IsCurrent)
                await ShowMessageAsync(LocalizationService.Text("NeedsAttention"), LocalizationService.Text("OrganizationExecutionAttention"));
        }
        finally
        {
            if (preview is not null) organization?.DiscardOrganizationPreview(preview.PreviewId);
            SetOrganizing(false);
            if (request.IsCurrent) (move ? MoveMovieButton : OrganizeButton).Focus(FocusState.Programmatic);
        }
    }

    /// <summary>
    /// Locks the file actions for the duration of a move and swaps the button's glyph for a ring. The
    /// three actions all address the same file, so none of them may run while it is being moved.
    /// </summary>
    private void SetOrganizing(bool isOrganizing, bool executing = false, bool move = false)
    {
        _isOrganizing = isOrganizing;

        var renameExecuting = executing && !move;
        var moveExecuting = executing && move;
        OrganizeProgress.IsActive = renameExecuting;
        OrganizeProgress.Visibility = renameExecuting ? Visibility.Visible : Visibility.Collapsed;
        OrganizeGlyph.Visibility = renameExecuting ? Visibility.Collapsed : Visibility.Visible;
        OrganizeText.Text = LocalizationService.Text(renameExecuting ? "OrganizationWorking" : "OrganizationRename");
        MoveMovieProgress.IsActive = moveExecuting;
        MoveMovieProgress.Visibility = moveExecuting ? Visibility.Visible : Visibility.Collapsed;
        MoveMovieGlyph.Visibility = moveExecuting ? Visibility.Collapsed : Visibility.Visible;
        MoveMovieText.Text = LocalizationService.Text(moveExecuting ? "OrganizationWorking" : "MovieMoveAction");

        var canAct = !isOrganizing && _movie.HasLocalFile && !_storageUnavailable;
        OrganizeButton.IsEnabled = MoveMovieButton.IsEnabled = canAct;
        DownloadMovieSubtitlesButton.IsEnabled = canAct;
        PlayButton.IsEnabled = canAct;
        OpenFolderButton.IsEnabled = canAct;
        MatchButton.IsEnabled = !isOrganizing && !_isMatching;
        RefreshMetadataMenuItem.IsEnabled = !isOrganizing && !_isMatching;
        ChangeMatchButton.IsEnabled = !isOrganizing && !_isMatching;
        MoreRefreshMetadataItem.IsEnabled = !isOrganizing && !_isMatching;
        MoreChangeMatchItem.IsEnabled = !isOrganizing && !_isMatching;
        MoveToSeriesItem.IsEnabled = !isOrganizing;
    }

    /// <summary>Reviews the exact validated operation. Back retains the editor values.</summary>
    private async Task<ContentDialogResult> ConfirmOrganizeAsync(TBDMovies.Application.Dto.OrganizationPreview preview)
    {
        var rename = preview.Plan.OperationType == TBDMovies.Domain.Core.Operations.OperationType.Rename;
        var renameDuringMove = !rename && !StringComparer.Ordinal.Equals(Path.GetFileName(preview.Plan.Source), Path.GetFileName(preview.Plan.Destination));
        var oldFileName = Path.GetFileName(preview.Plan.Source);
        var newFileName = Path.GetFileName(preview.Plan.Destination);
        var sidecarCount = preview.SidecarSubtitles?.Count ?? 0;

        var stack = new StackPanel { Spacing = 8, MaxWidth = rename ? 440 : 520 };
        if (rename)
        {
            stack.Children.Add(new TextBlock
            {
                Text = oldFileName,
                Opacity = 0.7,
                TextWrapping = TextWrapping.Wrap,
            });
            stack.Children.Add(new TextBlock
            {
                Text = $"\u2192 {newFileName}",
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
            });
        }
        else
        {
            stack.Children.Add(new TextBlock
            {
                Text = LocalizationService.Format("OrganizationMoveSimple", oldFileName, preview.Plan.Destination),
                TextWrapping = TextWrapping.Wrap,
            });
        }

        if (sidecarCount > 0)
        {
            var noteText = sidecarCount == 1
                ? LocalizationService.Text("OrganizationSidecarSubtitleSingleNote")
                : string.Format(
                    CultureInfo.InvariantCulture,
                    LocalizationService.Text("OrganizationSidecarSubtitlesNoteFormat"),
                    LocalizationService.Number(sidecarCount));
            stack.Children.Add(new TextBlock
            {
                Text = noteText,
                Opacity = 0.78,
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0),
            });
        }

        object content = stack;

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ThemeService.ElementTheme,
            FlowDirection = LocalizationService.FlowDirection,
            Title = LocalizationService.Text(rename ? "OrganizationConfirmRename" : renameDuringMove ? "MovieMoveRenameConfirm" : "MovieMoveConfirm"),
            Content = content,
            PrimaryButtonText = LocalizationService.Text(rename ? "OrganizationRename" : renameDuringMove ? "MovieMoveAndRename" : "MovieMoveAction"),
            SecondaryButtonText = rename ? string.Empty : LocalizationService.Text("MovieOrganizationBack"),
            CloseButtonText = LocalizationService.Text("Cancel"),
            DefaultButton = ContentDialogButton.Primary,
        };
        AutomationProperties.SetAutomationId(dialog, "MovieOrganizationConfirmation");

        return await ContentDialogCoordinator.ShowAsync(dialog);
    }

    private void ReportMissingFile() => AppToastService.Show(
        LocalizationService.Text("NoLocalFileHelp"),
        InfoBarSeverity.Warning);

    private void FavoriteButton_Click(object sender, RoutedEventArgs e)
    {
        TBDMovies.UI.Helpers.MotionHelper.AnimatePulse(FavoriteButton);
        WritePreference(_preference == "liked" ? null : "liked");
    }

    private void HeroRateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_movie.Id <= 0 || !AppServices.IsAvailable) return;
        RatingFlyoutHelper.Show(HeroRateButton, _userRating, ApplyPersonalRating);
    }

    private void UpdateHeroRateButtonVisuals()
    {
        if (_userRating is int rating)
        {
            HeroRateGlyph.Glyph = "\uE735";
            HeroRateGlyph.Foreground = ThemeService.ResolveThemeBrush("FigmaStatusStorageGoldBrush")
                ?? ThemeService.ResolveThemeBrush("AccentTextFillColorPrimaryBrush");
            HeroRateText.Text = RatingFlyoutHelper.FormatFiveScaleCompact(rating);
            HeroRateButton.Style = (Style)Resources["DetailsSelectedButtonStyle"];
            var label = LocalizationService.Digits(LocalizationService.Format("PersonalRatingFormat", RatingFlyoutHelper.FormatFiveScaleValue(rating)));
            AutomationProperties.SetName(HeroRateButton, label);
            ToolTipService.SetToolTip(HeroRateButton, label);
        }
        else
        {
            HeroRateGlyph.Glyph = "\uE734";
            HeroRateGlyph.ClearValue(FontIcon.ForegroundProperty);
            var label = LocalizationService.Text("RateTitle");
            HeroRateText.Text = label;
            HeroRateButton.Style = (Style)Resources["DetailsButtonStyle"];
            AutomationProperties.SetName(HeroRateButton, label);
            ToolTipService.SetToolTip(HeroRateButton, label);
        }
    }

    private void ApplyPersonalRating(int? rating)
    {
        if (_movie.Id <= 0 || !AppServices.IsAvailable) return;
        _userRating = rating;
        AppServices.SetPersonalRating("MOVIE", _movie.Id, rating);
        TBDMovies.UI.Helpers.MotionHelper.AnimatePulse(HeroRateButton);
        UpdateHeroRateButtonVisuals();

        var tmdbId = (int.TryParse(_movie.ExternalId, out var parsed) && parsed > 0 ? (int?)parsed : null) ?? AppServices.GetMovieTmdbId(_movie.Id);
        if (tmdbId is > 0 && AppServices.Trakt is { } trakt)
        {
            var auth = trakt.GetSyncState().AuthState;
            if (auth.IsConnected || auth.RequiresReconnect)
            {
                var ratedAt = DateTimeOffset.UtcNow;
                EnqueueTraktPush(RegisterPending(trakt, service => service.RegisterPendingMovieRating(tmdbId.Value, rating, ratedAt)), () => trakt.PushMovieRatingAsync(tmdbId.Value, rating, ratedAt));
            }
        }
    }

    /// <summary>
    /// Writes the preference through the personal library and then redraws from the snapshot the
    /// store returned, so the button state is the stored state and never a local guess.
    /// </summary>
    private void WritePreference(string? preference)
    {
        if (_movie.Id <= 0)
        {
            return;
        }

        try
        {
            var wasLiked = _preference == "liked";
            var snapshot = preference switch
            {
                "liked" => AppServices.Personal.SetPersonalPreference(_movie.Id, PersonalPreference.Liked),
                "blacklisted" => AppServices.Personal.SetPersonalPreference(_movie.Id, PersonalPreference.Blacklisted),
                _ => AppServices.Personal.ClearPersonalPreference(_movie.Id),
            };

            _preference = snapshot.Preference switch
            {
                PersonalPreference.Liked => "liked",
                PersonalPreference.Blacklisted => "blacklisted",
                _ => null,
            };

            if (_preference == "liked")
            {
                AppToastService.Show(LocalizationService.Text("AddedToFavoritesToast"), InfoBarSeverity.Success);
            }
            else if (wasLiked && _preference is null)
            {
                AppToastService.Show(LocalizationService.Text("RemovedFromFavoritesToast"), InfoBarSeverity.Informational);
            }
        }
        catch (Exception error)
        {
            ReportFailure(error);
        }

        UpdatePreferenceVisuals();

        var tmdbId = AppServices.GetMovieTmdbId(_movie.Id);
        if (tmdbId is > 0 && AppServices.Trakt is { } trakt)
        {
            var isFav = _preference == "liked";
            EnqueueTraktPush(RegisterPending(trakt, service => service.RegisterPendingMovieFavorite(tmdbId.Value, isFav)), () => trakt.PushMovieFavoriteAsync(tmdbId.Value, isFav));
        }
    }

    private void WatchlistButton_Click(object sender, RoutedEventArgs e)
    {
        if (_movie.Id <= 0)
        {
            return;
        }
        TBDMovies.UI.Helpers.MotionHelper.AnimatePulse(WatchlistButton);

        try
        {
            var snapshot = _inWatchlist
                ? AppServices.Personal.RemoveFromWatchlist(_movie.Id)
                : AppServices.Personal.AddToWatchlist(_movie.Id);
            _inWatchlist = snapshot.Watchlisted;
            AppToastService.Show(
                LocalizationService.Text(_inWatchlist ? "AddedToWatchlistToast" : "RemovedFromWatchlistToast"),
                _inWatchlist ? InfoBarSeverity.Success : InfoBarSeverity.Informational);

            var tmdbId = AppServices.GetMovieTmdbId(_movie.Id);
            if (tmdbId is > 0 && AppServices.Trakt is { } trakt)
            {
                var watchlisted = _inWatchlist;
                EnqueueTraktPush(RegisterPending(trakt, service => service.RegisterPendingMovieWatchlist(tmdbId.Value, watchlisted)), () => trakt.PushMovieWatchlistAsync(tmdbId.Value, watchlisted));
            }
        }
        catch (Exception error)
        {
            ReportFailure(error);
        }

        UpdateWatchlistVisuals();
    }

    /// <summary>
    /// Builds the "Add to list" menu each time it opens, so it reflects the current membership. It lists
    /// the user's custom lists only (Watchlist and Favorites have their own controls and are not
    /// duplicated here), each with a check for current membership. The list id is kept on the item and
    /// never shown. Toggling persists through the personal library.
    /// </summary>
    private void AddToListFlyout_Opening(object sender, object e)
    {
        AddToListFlyout.Items.Clear();
        if (_movie.Id <= 0) return;

        try
        {
            var lists = AppServices.Personal.ListCustomLists();
            var memberIds = AppServices.Personal.GetCustomListIdsForMovie(_movie.Id);
            if (lists.Count == 0)
            {
                AddToListFlyout.Items.Add(DisabledItem(LocalizationService.Text("NoCustomLists")));
            }
            else
            {
                foreach (var list in lists)
                {
                    var item = BuildListItem(list.Name, memberIds.Contains(list.Id), ToggleCustomListFromMenu);
                    item.Tag = list.Id;
                    AddToListFlyout.Items.Add(item);
                }
            }
        }
        catch (Exception)
        {
            AddToListFlyout.Items.Add(DisabledItem(LocalizationService.Text("NoCustomLists")));
        }
    }

    private static MenuFlyoutItem DisabledItem(string text) => new() { Text = text, IsEnabled = false };

    private static ToggleMenuFlyoutItem BuildListItem(string text, bool isChecked, RoutedEventHandler onClick)
    {
        var item = new ToggleMenuFlyoutItem { Text = text, IsChecked = isChecked };
        item.Click += onClick;
        return item;
    }

    private void ToggleCustomListFromMenu(object sender, RoutedEventArgs e)
    {
        if (_movie.Id <= 0 || sender is not ToggleMenuFlyoutItem { Tag: int listId } item) return;
        try
        {
            // Decide from the stored membership, not the toggle's new visual state, so a stale menu
            // cannot double-add or wrongly remove.
            var isMember = AppServices.Personal.GetCustomListIdsForMovie(_movie.Id).Contains(listId);
            if (isMember)
            {
                AppServices.Personal.RemoveMovieFromCustomList(listId, _movie.Id);
                AppToastService.Show(
                    LocalizationService.Format("RemovedFromListToastFormat", _movie.Title, item.Text),
                    InfoBarSeverity.Informational);
            }
            else
            {
                AppServices.Personal.AddMovieToCustomList(listId, _movie.Id);
                AppToastService.Show(
                    LocalizationService.Format("AddedToListToastFormat", _movie.Title, item.Text),
                    InfoBarSeverity.Success);
            }

            var tmdbId = AppServices.GetMovieTmdbId(_movie.Id);
            if (tmdbId is > 0 && AppServices.Trakt is { } trakt)
            {
                EnqueueTraktPush(null, () => trakt.PushCustomListItemAsync(listId, TraktMediaKind.Movie, tmdbId.Value, !isMember));
            }
        }
        catch (Exception error)
        {
            ReportFailure(error);
        }
    }

    private static WatchDiaryService CreateWatchDiaryService() =>
        new(new ViewingActivityRepository(AppServices.LibraryConnectionString(), AppServices.RevisionTracker));

    private void MarkWatchedSplitButton_Click(SplitButton sender, SplitButtonClickEventArgs args)
    {
        TBDMovies.UI.Helpers.MotionHelper.AnimatePulse(MarkWatchedSplitButton);
        AddWatch(DateTimeOffset.Now);
    }

    private void MarkOnDateButton_Click(object sender, RoutedEventArgs e)
    {
        if (WatchedDatePicker.Date is DateTimeOffset date)
        {
            AddWatch(date);
            WatchedDatePicker.Date = null;
            MarkOnDateButton.IsEnabled = false;
            MarkOnDateFlyout.Hide();
        }
    }

    private void WatchedDatePicker_DateChanged(CalendarDatePicker sender, CalendarDatePickerDateChangedEventArgs args) =>
        MarkOnDateButton.IsEnabled = sender.Date is not null;

    private void EditHistoryDateButton_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Button button)
        {
            var label = LocalizationService.Text("WatchDiaryEditDate");
            ToolTipService.SetToolTip(button, label);
            AutomationProperties.SetName(button, label);
        }
    }

    private async void EditHistoryDateButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: WatchHistoryDisplayRecord entry } || entry.Entry.EventId is not int eventId)
        {
            return;
        }

        // Capture identity before the modal await: _movie can be swapped by
        // navigation while the dialog is open, and the toast/Trakt push must
        // stay bound to the movie whose history entry was edited.
        var movieId = _movie.Id;
        var movieTitle = _movie.Title;
        var tmdbId = AppServices.GetMovieTmdbId(movieId);

        DateTimeOffset initialDate = DateTimeOffset.Now;
        try
        {
            var existing = AppServices.Personal.ListWatchEvents(movieId).FirstOrDefault(ev => ev.Id == eventId);
            if (existing is not null)
            {
                initialDate = existing.WatchedAt.ToLocalTime();
            }
        }
        catch
        {
            // Fallback to current date if lookup fails.
        }

        var picker = new CalendarDatePicker
        {
            Date = initialDate,
            MaxDate = DateTimeOffset.Now,
            Language = LocalizationService.Culture.Name,
            PlaceholderText = LocalizationService.Text("PickDate"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinWidth = 240,
        };

        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(new TextBlock
        {
            Text = LocalizationService.Text("PickCustomDate"),
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(picker);

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ThemeService.ElementTheme,
            FlowDirection = LocalizationService.FlowDirection,
            Title = LocalizationService.Text("WatchDiaryEditDateTitle"),
            Content = panel,
            PrimaryButtonText = LocalizationService.Text("Save"),
            CloseButtonText = LocalizationService.Text("Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = picker.Date is not null,
        };
        picker.DateChanged += (s, _) => dialog.IsPrimaryButtonEnabled = s.Date is not null;

        var result = await ContentDialogCoordinator.ShowAsync(dialog);
        if (result != ContentDialogResult.Primary || picker.Date is not DateTimeOffset selectedDate)
        {
            return;
        }

        try
        {
            var dateEdit = CreateWatchDiaryService().UpdateWatchEventDateReturningPrevious(eventId, selectedDate);
            AppToastService.Show(
                LocalizationService.Format("WatchDiaryDateUpdatedToast", movieTitle),
                InfoBarSeverity.Success);
            if (tmdbId is > 0 && AppServices.Trakt is { } trakt)
            {
                EnqueueTraktPush(null, () => trakt.PushMovieWatchDateEditAsync(tmdbId.Value, dateEdit.PreviousWatchedAt, dateEdit.NewWatchedAt));
            }
        }
        catch (Exception error)
        {
            ReportFailure(error);
        }

        ReloadPersonalState();
    }

    private void RemoveHistoryButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: WatchHistoryDisplayRecord entry })
        {
            return;
        }

        if (entry.Entry.EventId is not int eventId)
        {
            return;
        }

        try
        {
            var deleteResult = CreateWatchDiaryService().DeleteWatchEvent(eventId);
            AppToastService.Show(
                LocalizationService.Format(
                    deleteResult.IsStillWatched ? "WatchDiaryEventRemovedToast" : "MarkedUnwatchedToastFormat",
                    _movie.Title),
                InfoBarSeverity.Informational);
            var tmdbId = AppServices.GetMovieTmdbId(_movie.Id);
            // Only push the whole-state unwatch when this was the last local watch
            // event. PushMovieWatchedAsync(isWatched: false) sends a timestamp-less
            // history/remove, which deletes ALL plays for the movie on Trakt; with
            // other local entries remaining that would wipe remote history the user
            // still has locally. Removing one of several plays has no safe Trakt
            // equivalent here, so push nothing in that case.
            if (tmdbId is > 0 && AppServices.Trakt is { } trakt && !deleteResult.IsStillWatched)
            {
                var watchedAt = deleteResult.WatchedAt;
                EnqueueTraktPush(RegisterPending(trakt, service => service.RegisterPendingMovieWatched(tmdbId.Value, watchedAt, isWatched: false)), () => trakt.PushMovieWatchedAsync(tmdbId.Value, watchedAt, isWatched: false));
            }
        }
        catch (Exception error)
        {
            ReportFailure(error);
        }

        ReloadPersonalState();
    }

    /// <summary>Records a watch, then reloads so the row order and the labels come from the store.</summary>
    private bool AddWatch(DateTimeOffset date)
    {
        if (_movie.Id <= 0)
        {
            return false;
        }

        // Double-submit window (B2-M2): the repository only dedupes the exact instant, so a
        // double-click milliseconds apart logged a phantom rewatch locally and on Trakt.
        // A deliberate rewatch a moment later still works.
        var now = DateTimeOffset.UtcNow;
        if (_lastMarkWatchedMovieId == _movie.Id && now - _lastMarkWatchedAt < TimeSpan.FromSeconds(2))
        {
            return false;
        }

        _lastMarkWatchedMovieId = _movie.Id;
        _lastMarkWatchedAt = now;

        bool recorded = false;
        try
        {
            AppServices.Personal.RecordWatch(_movie.Id, date);
            recorded = true;
            AppToastService.Show(
                LocalizationService.Format("MarkedWatchedToastFormat", _movie.Title),
                InfoBarSeverity.Success);
            UpdatePlayButtonVisuals(PlayButton.IsEnabled, _isRelinkMode);
            var tmdbId = AppServices.GetMovieTmdbId(_movie.Id);
            if (tmdbId is > 0 && AppServices.Trakt is { } trakt)
            {
                EnqueueTraktPush(RegisterPending(trakt, service => service.RegisterPendingMovieWatched(tmdbId.Value, date, isWatched: true)), () => trakt.PushMovieWatchedAsync(tmdbId.Value, date, isWatched: true));
            }
        }
        catch (Exception error)
        {
            ReportFailure(error);
        }

        ReloadPersonalState();
        return recorded;
    }

    /// <summary>Re-reads preference, watchlist and history for the current movie.</summary>
    private void ReloadPersonalState()
    {
        if (_movie.Id <= 0)
        {
            return;
        }

        try
        {
            var snapshot = AppServices.Personal.GetPersonalSnapshot(_movie.Id);
            var events = AppServices.Personal.ListWatchEvents(_movie.Id);

            _preference = snapshot.Preference switch
            {
                PersonalPreference.Liked => "liked",
                PersonalPreference.Blacklisted => "blacklisted",
                _ => null,
            };
            _inWatchlist = snapshot.Watchlisted;

            _movie = _movie with
            {
                Preference = _preference,
                InWatchlist = _inWatchlist,
                WatchHistory = LibraryProjection.ToWatchHistory(events),
            };

            _history.Clear();
            foreach (var entry in _movie.WatchHistory ?? [])
            {
                _history.Add(new WatchHistoryDisplayRecord(entry, LocalizationService.Text("RemoveWatchEvent")));
            }
        }
        catch (Exception error)
        {
            ReportFailure(error);
        }

        UpdatePreferenceVisuals();
        UpdateWatchlistVisuals();
        UpdateHistoryVisibility();
    }

    private void ReportFailure(Exception error) =>
        _ = ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));

    /// <summary>
    /// One themed message surface for this page. A ContentDialog is hosted outside the window's
    /// content root, so it is stamped with the active theme and flow direction explicitly.
    /// </summary>
    private async Task ShowMessageAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ThemeService.ElementTheme,
            FlowDirection = LocalizationService.FlowDirection,
            Title = title,
            Content = message,
            CloseButtonText = LocalizationService.Text("Close"),
        };

        await ContentDialogCoordinator.ShowAsync(dialog);
    }

    /// <summary>Active states use the native accent / critical button styles, never literal colors.</summary>
    private void UpdatePreferenceVisuals()
    {
        var label = LocalizationService.Text(_preference == "liked" ? "RemoveFromFavorites" : "AddToFavorites");
        ToolTipService.SetToolTip(FavoriteButton, label);
        AutomationProperties.SetName(FavoriteButton, label);
        FavoriteButton.Style = (Style)Resources[
            _preference == "liked" ? "DetailsSelectedButtonStyle" : "DetailsButtonStyle"];
        FavoriteGlyph.Glyph = _preference == "liked" ? "\uEB52" : "\uEB51";
    }

    private void UpdateWatchlistVisuals()
    {
        var label = LocalizationService.Text(_inWatchlist ? "RemoveFromWatchLater" : "AddToWatchLater");
        WatchlistButton.Style = (Style)Resources[
            _inWatchlist ? "DetailsSelectedButtonStyle" : "DetailsButtonStyle"];
        WatchlistGlyph.Glyph = "\uE8FD";
        ToolTipService.SetToolTip(WatchlistButton, label);
        AutomationProperties.SetName(WatchlistButton, label);
    }

    /// <summary>Re-stamps the localized remove-button label on rows created under another language.</summary>
    private void RelabelHistory()
    {
        var removeLabel = LocalizationService.Text("RemoveWatchEvent");
        for (var index = 0; index < _history.Count; index++)
        {
            if (_history[index].RemoveLabel != removeLabel)
            {
                _history[index] = _history[index] with { RemoveLabel = removeLabel };
            }
        }

        UpdateHistoryVisibility();
    }

    private void UpdateHistoryVisibility()
    {
        var isWatched = _history.Count > 0;
        var hasRewatches = _history.Count >= 2;
        HistoryTitleText.Text = LocalizationService.Format("DetailsViewings", LocalizationService.Number(_history.Count));
        WatchingTitleText.Text = LocalizationService.Text(isWatched ? "DetailsWatched" : "DetailsNotWatched");
        WatchedCountBadge.Visibility = hasRewatches ? Visibility.Visible : Visibility.Collapsed;
        if (hasRewatches)
        {
            WatchedCountBadgeText.Text = LocalizationService.Format(
                "WatchDiaryWatchedCountFormat",
                LocalizationService.Number(_history.Count));
        }

        NoHistoryText.Visibility = isWatched ? Visibility.Collapsed : Visibility.Visible;
        HistoryRepeater.Visibility = isWatched ? Visibility.Visible : Visibility.Collapsed;
        var markWatchedLabel = LocalizationService.Text(isWatched ? "DetailsWatched" : "MarkWatched");
        MarkWatchedText.Text = markWatchedLabel;
        ToolTipService.SetToolTip(MarkWatchedSplitButton, LocalizationService.Text("MarkWatched"));
        AutomationProperties.SetName(MarkWatchedSplitButton, markWatchedLabel);
    }

    private bool _pathExpanded;

    private void FilePathText_IsTextTrimmedChanged(TextBlock sender, IsTextTrimmedChangedEventArgs args) =>
        UpdatePathActionLabels();

    private void UpdatePathActionLabels()
    {
        CopyPathButton.SetValue(AutomationProperties.NameProperty, LocalizationService.Text("DetailsCopyPath"));
        ExpandPathButton.SetValue(AutomationProperties.NameProperty,
            LocalizationService.Text(_pathExpanded ? "DetailsCollapsePath" : "DetailsExpandPath"));
        ToolTipService.SetToolTip(CopyPathButton, LocalizationService.Text("DetailsCopyPath"));
        ToolTipService.SetToolTip(ExpandPathButton,
            LocalizationService.Text(_pathExpanded ? "DetailsCollapsePath" : "DetailsExpandPath"));
        ExpandPathGlyph.Glyph = _pathExpanded ? "\uE70E" : "\uE70D";
        ExpandPathButton.Visibility = (_pathExpanded || FilePathText.IsTextTrimmed)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void ExpandPathButton_Click(object sender, RoutedEventArgs e)
    {
        _pathExpanded = !_pathExpanded;
        FilePathText.MaxLines = _pathExpanded ? 0 : 2;
        UpdatePathActionLabels();
    }

    private void ShowStatusToast(string message, InfoBarSeverity severity = InfoBarSeverity.Success)
    {
        AppToastService.Show(message, severity);
    }

    private void CopyPathButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_movie.FilePath)) return;
        try
        {
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetText(_movie.FilePath);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
            ShowStatusToast($"{LocalizationService.Text("PathCopied")}: {_movie.FilePath}");
        }
        catch (Exception error) { ReportFailure(error); }
    }

    private async void PlayFile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: MovieFileRecord fileRecord }) return;
        if (string.IsNullOrWhiteSpace(fileRecord.FilePath) || !fileRecord.CanPlayOrOpen)
        {
            ReportMissingFile();
            return;
        }

        // Never substitute the primary file's id: progress would be recorded against a
        // different edition than the one actually playing.
        var mediaFileId = fileRecord.MediaFileId > 0 ? fileRecord.MediaFileId : 0;
        await PlayMovieFileAsync(fileRecord.FilePath, mediaFileId);
    }

    private async void OpenFileFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: MovieFileRecord fileRecord }) return;
        if (string.IsNullOrWhiteSpace(fileRecord.FilePath) || !fileRecord.CanPlayOrOpen)
        {
            ReportMissingFile();
            return;
        }

        var request = _actionRequests.Begin();
        try
        {
            var result = await AppServices.MediaFileActions.OpenContainingFolderAsync(fileRecord.FilePath, request.Token);
            if (!request.IsCurrent) return;
            await PresentActionResultAsync(result.Status);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (request.IsCurrent) ReportFailure(error);
        }
    }

    private void CopyFilePath_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: MovieFileRecord fileRecord }) return;
        if (string.IsNullOrWhiteSpace(fileRecord.FilePath)) return;
        try
        {
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetText(fileRecord.FilePath);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
        }
        catch (Exception error) { ReportFailure(error); }
    }

    private void SetPrimaryFile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: MovieFileRecord fileRecord }) return;
        if (!fileRecord.CanPlayOrOpen) return;

        LibraryProjection.SetPreferredMediaFileId(_movie.Id, fileRecord.MediaFileId);

        var updatedFiles = _movie.Files.Select(f => f with
        {
            IsPrimary = f.MediaFileId == fileRecord.MediaFileId,
            Subtitles = _fileSubtitles.GetValueOrDefault(f.FilePath) ?? f.Subtitles
        }).ToList();

        _movie = _movie with
        {
            FilePath = fileRecord.FilePath,
            FileName = fileRecord.FileName,
            FileFacts = fileRecord.Facts,
            MediaFileId = fileRecord.MediaFileId,
            MediaFiles = updatedFiles,
            HasLocalFile = fileRecord.IsPresent
        };

        FileNameText.Text = _movie.FileName ?? string.Empty;
        FilePathText.Text = _movie.FilePath ?? string.Empty;
        UpdatePathActionLabels();
        FileFactsText.Text = _movie.FileFacts ?? string.Empty;
        FileFactsText.Visibility = string.IsNullOrWhiteSpace(_movie.FileFacts) ? Visibility.Collapsed : Visibility.Visible;

        var canOpen = fileRecord.CanPlayOrOpen && !_isOrganizing;
        PlayButton.IsEnabled = canOpen;
        OpenFolderButton.IsEnabled = canOpen;
        OrganizeButton.IsEnabled = MoveMovieButton.IsEnabled = canOpen;
        DownloadMovieSubtitlesButton.IsEnabled = canOpen;

        if (_fileSubtitles.TryGetValue(fileRecord.FilePath, out var primarySubs))
        {
            MovieSubtitlesRepeater.ItemsSource = primarySubs.ToArray();
        }

        MediaFilesRepeater.ItemsSource = updatedFiles.ToArray();
    }

    private void UpdatePosterVisuals()
    {
        if (string.IsNullOrWhiteSpace(_movie.PosterReference) || !AppServices.IsAvailable)
        {
            PosterImage.Source = null;
            PosterGlyph.Visibility = Visibility.Visible;
            return;
        }

        var posterRef = _movie.PosterReference;
        var cachedPath = AppServices.Poster.GetCachedPosterPath("TMDB", posterRef);
        if (cachedPath != null)
        {
            PosterImage.Source = new BitmapImage
            {
                DecodePixelType = DecodePixelType.Logical,
                DecodePixelWidth = 340,
                UriSource = new Uri(cachedPath),
            };
            PosterGlyph.Visibility = Visibility.Collapsed;
        }
        else
        {
            PosterImage.Source = null;
            PosterGlyph.Visibility = Visibility.Visible;

            var request = _posterRequests.Begin();
            _ = Task.Run(async () =>
            {
                try
                {
                    var downloadedPath = await AppServices.Poster.EnsurePosterCachedAsync("TMDB", posterRef, request.Token);
                    if (request.IsCurrent && downloadedPath != null && File.Exists(downloadedPath))
                    {
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            if (request.IsCurrent && _movie.PosterReference == posterRef)
                            {
                                PosterImage.Source = new BitmapImage
                                {
                                    DecodePixelType = DecodePixelType.Logical,
                                    DecodePixelWidth = 340,
                                    UriSource = new Uri(downloadedPath),
                                };
                                PosterGlyph.Visibility = Visibility.Collapsed;
                            }
                        });
                    }
                }
                catch (Exception)
                {
                    // Poster artwork is optional. Keep the fallback glyph visible and do not open a
                    // second ContentDialog: this worker can finish while MatchMediaDialog is open,
                    // and WinUI permits only one ContentDialog per XamlRoot.
                }
            });
        }
    }

    private bool _overviewExpanded;
    private bool _scrollToTopOnLoad;
    private void LocalizeFileAvailability()
    {
        var localizedFiles = _movie.Files.Select(file => file with
        {
            Availability = LocalizationService.Text(_fileAvailability.GetValueOrDefault(file.FilePath, "UnknownMedia")),
            AvailabilityKey = _fileAvailability.GetValueOrDefault(file.FilePath, "UnknownMedia"),
            IsPresent = _fileAvailability.GetValueOrDefault(file.FilePath, "UnknownMedia") == "Present",
            Subtitles = _fileSubtitles.GetValueOrDefault(file.FilePath) ?? file.Subtitles
        }).ToList();
        _movie = _movie with { MediaFiles = localizedFiles };
        MediaFilesRepeater.ItemsSource = localizedFiles.ToArray();
        PresentText.Text = LocalizationService.Text(_movie.FilePath is null ? "UnknownMedia" :
            _fileAvailability.GetValueOrDefault(_movie.FilePath, "UnknownMedia"));
        if (!_movie.HasLocalFile && _movie.Files.Count > 0)
        {
            var key = _movie.FilePath is null ? "UnknownMedia" : _fileAvailability.GetValueOrDefault(_movie.FilePath, "UnknownMedia");
            NoFileText.Text = LocalizationService.Text(key);
            NoFileHelpText.Text = LocalizationService.Text(key == "StorageUnavailable" ? "DetailsOfflineHelp" :
                key == "UnknownMedia" ? "DetailsUnknownHelp" : "DetailsMissingHelp");
        }
    }

    private void OverviewToggleButton_Click(object sender, RoutedEventArgs e)
    {
        _overviewExpanded = !_overviewExpanded;
        UpdateOverview();
    }

    private void UpdateOverview()
    {
        OverviewText.MaxLines = _overviewExpanded ? 0 : 5;
        UpdateOverviewToggle();
        OverviewToggleButton.Content = LocalizationService.Text(_overviewExpanded ? "DetailsShowLess" : "DetailsShowMore");
    }

    private void UpdateOverviewToggle() => OverviewToggleButton.Visibility =
        !string.IsNullOrWhiteSpace(_movie.Overview) && (_overviewExpanded || OverviewText.IsTextTrimmed)
            ? Visibility.Visible : Visibility.Collapsed;


    private void UpdateDetailsLayout()
    {
        // Measure the page, not the window. Expanded navigation consumes content width.
        // Use a constant baseline horizontal padding (32 + 32 = 64) to prevent visual state oscillation (hysteresis) across breakpoints.
        const double BaseHorizontalPadding = 64.0;
        var available = Math.Max(0, Root.ActualWidth - BaseHorizontalPadding);
        var targetState = available >= 950 ? "DetailsWideState" : available >= 820 ? "DetailsMediumState" : available >= 620 ? "DetailsNarrowState" : "DetailsCompactState";
        if (_currentVisualState != targetState)
        {
            _currentVisualState = targetState;
            VisualStateManager.GoToState(this, targetState, false);
        }
    }

    private bool HasExternalId()
    {
        try
        {
            if (_movie.Id <= 0 || !AppServices.IsAvailable)
            {
                return false;
            }

            var item = AppServices.Library.GetMovieItem(_movie.Id);
            return !item.HasPendingMetadata;
        }
        catch
        {
            return !string.IsNullOrWhiteSpace(_movie.PosterReference);
        }
    }

    private void UpdateMatchButtonVisuals()
    {
        var hasId = HasExternalId();
        MatchText.Text = LocalizationService.Text(hasId ? "RefreshMetadata" : "MatchMetadata");
        MatchButton.Visibility = _movie.Id > 0 && (!hasId || _isMatching)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void SetMatchingState(bool isMatching)
    {
        _isMatching = isMatching;
        MatchButton.IsEnabled = !isMatching && !_isOrganizing;
        RefreshMetadataMenuItem.IsEnabled = !isMatching && !_isOrganizing;
        ChangeMatchButton.IsEnabled = !isMatching && !_isOrganizing;
        MoreRefreshMetadataItem.IsEnabled = !isMatching && !_isOrganizing;
        MoreChangeMatchItem.IsEnabled = !isMatching && !_isOrganizing;
        MatchProgress.IsActive = isMatching;
        MatchProgress.Visibility = isMatching ? Visibility.Visible : Visibility.Collapsed;
        MatchGlyph.Visibility = isMatching ? Visibility.Collapsed : Visibility.Visible;
        if (isMatching)
        {
            MatchText.Text = LocalizationService.Text("MatchingProgress");
            MatchButton.Visibility = _movie.Id > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            UpdateMatchButtonVisuals();
        }
    }

    private async void RefreshMetadataMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_isOrganizing || _isMatching) return;
        if (!AppServices.Settings.IsTmdbConfigured())
        {
            await ShowMessageAsync(
                LocalizationService.Text("MatchWithTmdb"),
                LocalizationService.Text("TmdbNotConfiguredPrompt"));
            return;
        }

        await RefreshMovieMetadataAsync();
    }

    private async void ChangeMatchButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isOrganizing || _isMatching) return;
        if (!AppServices.Settings.IsTmdbConfigured())
        {
            await ShowMessageAsync(
                LocalizationService.Text("MatchWithTmdb"),
                LocalizationService.Text("TmdbNotConfiguredPrompt"));
            return;
        }

        await FixMovieMatchAsync();
    }

    private async Task RefreshMovieMetadataAsync()
    {
        var movieId = _movie.Id;
        var request = _metadataRequests.Begin();
        SetMatchingState(true);
        try
        {
            var refreshed = await Task.Run(() => AppServices.Matching.RefreshMovieMetadataAsync(movieId, request.Token));
            if (request.IsCurrent && refreshed != null)
            {
                if (!string.IsNullOrWhiteSpace(refreshed.PosterReference))
                {
                    try
                    {
                        await AppServices.Poster.EnsurePosterCachedAsync(refreshed.Provider ?? "TMDB", refreshed.PosterReference, request.Token);
                    }
                    catch { }
                }
                SetMatchingState(false);
                LoadMovie(movieId);
            }
        }
        catch (Exception error)
        {
            if (request.IsCurrent) ReportFailure(error);
        }
        finally
        {
            if (request.IsCurrent) SetMatchingState(false);
        }
    }

    private async Task FixMovieMatchAsync()
    {
        var movieId = _movie.Id;
        var request = _metadataRequests.Begin();
        // Claim the busy state before showing the dialog (B4-M7): previously _isMatching
        // was only set after a candidate was chosen, so a double-click queued a second
        // dialog, superseded the first request, and discarded the first choice.
        SetMatchingState(true);
        try
        {
            var candidate = await MatchMediaDialog.ShowForMovieAsync(this, _movie.CanonicalTitle ?? _movie.Title, _movie.Year > 0 ? _movie.Year : null);
            if (!request.IsCurrent) return;
            if (candidate == null) return;
            try
            {
                // The service returns the canonical movie: normally this same movie, but if this was an
                // unmatched duplicate whose chosen identity is already owned, it is merged into the owner
                // and that owner is returned — so load whatever id came back, not the original.
                var canonical = await Task.Run(() => AppServices.Matching.MatchMovieAsync(movieId, candidate, request.Token));
                if (request.IsCurrent)
                {
                    if (!string.IsNullOrWhiteSpace(canonical.PosterReference))
                    {
                        try
                        {
                            await AppServices.Poster.EnsurePosterCachedAsync(canonical.Provider ?? "TMDB", canonical.PosterReference, request.Token);
                        }
                        catch { }
                    }
                    SetMatchingState(false);
                    LoadMovie(canonical.Id);
                }
            }
            catch (Exception error)
            {
                if (request.IsCurrent) ReportFailure(error);
            }
            finally
            {
                if (request.IsCurrent) SetMatchingState(false);
            }
        }
        catch (Exception error)
        {
            if (request.IsCurrent) ReportFailure(error);
        }
        finally
        {
            if (request.IsCurrent) SetMatchingState(false);
        }
    }

    /// <summary>
    /// Manual repair: moves this movie's file(s) into an existing series as an episode. Season/episode are
    /// inferred from the file name when possible and confirmed by the user. On success the movie is gone,
    /// so the page navigates to the target show.
    /// </summary>
    private async void MoveToSeriesButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isOrganizing) return;
        var movieId = _movie.Id;
        if (movieId <= 0)
        {
            return;
        }

        var request = _actionRequests.Begin();
        try
        {
            var shows = AppServices.Tv.ListShows();
            if (shows.Count == 0)
            {
                await ShowMessageAsync(
                    LocalizationService.Text("AddOrMoveToSeries"),
                    LocalizationService.Text("NoSeriesInLibrary"));
                return;
            }

            int? inferredSeason = null;
            int? inferredEpisode = null;
            // Infer from the ORIGINAL local filename (never the cleaned movie title), reusing the discovery
            // parser so SxxEyy / 1x02 / "Episode N" / "الحلقة N" / Arabic-Indic digits are all understood.
            var fileName = !string.IsNullOrWhiteSpace(_movie.FileName)
                ? _movie.FileName
                : _movie.FilePath is { Length: > 0 } filePath ? Path.GetFileName(filePath) : null;
            if (AppServices.InferSeasonEpisode(fileName) is var inferred && inferred is { } se)
            {
                inferredSeason = se.Season;
                inferredEpisode = se.Episode;
            }

            var choice = await MoveToSeriesDialog.ShowAsync(this, shows, inferredSeason, inferredEpisode);
            if (choice is not { } target || !request.IsCurrent || _movie.Id != movieId)
            {
                return;
            }

            var result = await Task.Run(() =>
                AppServices.Repair.MoveMovieToSeries(movieId, target.ShowId, target.Season, target.Episode));

            if (!request.IsCurrent || _movie.Id != movieId)
            {
                return;
            }

            ShowRequested?.Invoke(this, result.ShowId);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (request.IsCurrent && _movie.Id == movieId)
            {
                ReportFailure(error);
            }
        }
    }

    /// <summary>
    /// Manual repair: removes this movie from the catalog only. The file on disk is never deleted. On
    /// success the page leaves, since the movie no longer exists.
    /// </summary>
    private int? ResolveMovieTmdbId()
    {
        if (_movie.Id > 0 && AppServices.IsAvailable && AppServices.GetMovieTmdbId(_movie.Id) is int dbTmdb && dbTmdb > 0)
        {
            return dbTmdb;
        }

        return int.TryParse(_movie.ExternalId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : null;
    }

    private void UpdateExternalLinksVisibility()
    {
        var externalVisibility = ResolveMovieTmdbId() is > 0 ? Visibility.Visible : Visibility.Collapsed;
        OpenOnTmdbItem.Visibility = externalVisibility;
        OpenOnLetterboxdItem.Visibility = externalVisibility;
        var hasExternal = externalVisibility == Visibility.Visible;
        var hasLocal = _movie.Id > 0;
        MoreRefreshMetadataItem.Visibility = hasLocal ? Visibility.Visible : Visibility.Collapsed;
        MoreChangeMatchItem.Visibility = hasLocal ? Visibility.Visible : Visibility.Collapsed;
        MoreMetadataSeparator.Visibility = hasLocal ? Visibility.Visible : Visibility.Collapsed;
        MoveToSeriesItem.Visibility = hasLocal ? Visibility.Visible : Visibility.Collapsed;
        RemoveFromLibraryItem.Visibility = hasLocal ? Visibility.Visible : Visibility.Collapsed;
        MoreExternalSeparator.Visibility = hasExternal && hasLocal ? Visibility.Visible : Visibility.Collapsed;
        MoreDangerSeparator.Visibility = hasLocal ? Visibility.Visible : Visibility.Collapsed;
        MoreButton.Visibility = hasExternal || hasLocal
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void OpenOnTmdbButton_Click(object sender, RoutedEventArgs e)
    {
        if (ResolveMovieTmdbId() is int tmdbId)
        {
            _ = Windows.System.Launcher.LaunchUriAsync(new Uri($"https://www.themoviedb.org/movie/{tmdbId}"));
        }
    }

    private void OpenOnLetterboxdButton_Click(object sender, RoutedEventArgs e)
    {
        if (ResolveMovieTmdbId() is int tmdbId)
        {
            _ = Windows.System.Launcher.LaunchUriAsync(new Uri($"https://letterboxd.com/tmdb/{tmdbId}"));
        }
    }

    private async void RemoveFromLibraryButton_Click(object sender, RoutedEventArgs e)
    {
        var movieId = _movie.Id;
        var movieTitle = _movie.Title;
        if (movieId <= 0)
        {
            return;
        }

        var request = _actionRequests.Begin();
        try
        {
            var confirm = new ContentDialog
            {
                XamlRoot = XamlRoot,
                RequestedTheme = ThemeService.ElementTheme,
                FlowDirection = LocalizationService.FlowDirection,
                Title = LocalizationService.Text("RemoveFromLibrary"),
                Content = LocalizationService.Text("RemoveFromLibraryConfirm"),
                PrimaryButtonText = LocalizationService.Text("RemoveFromLibrary"),
                CloseButtonText = LocalizationService.Text("Cancel"),
                DefaultButton = ContentDialogButton.Close,
            };

            if (await ContentDialogCoordinator.ShowAsync(confirm) != ContentDialogResult.Primary
                || !request.IsCurrent
                || _movie.Id != movieId)
            {
                return;
            }

            var pathsToIgnore = AppServices.MediaFilesForMovie(movieId)
                .Select(file => file.CurrentPath)
                .ToArray();
            await Task.Run(() => AppServices.Repair.RemoveMovieFromLibrary(movieId));
            AppSettingsStore.AddInboundIgnoredPathsIfUnderInbound(pathsToIgnore);
            AppToastService.Show(
                LocalizationService.Format("RemovedFromLibraryToastFormat", movieTitle),
                InfoBarSeverity.Informational);
            if (request.IsCurrent && _movie.Id == movieId)
            {
                BackRequested?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (request.IsCurrent && _movie.Id == movieId)
            {
                ReportFailure(error);
            }
        }
    }

    private void MovieTitleText_PointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse &&
            !e.GetCurrentPoint((UIElement)sender).Properties.IsLeftButtonPressed)
            return;
        _titleController.HandleSingleClick();
    }

    private void MovieTitleText_DoubleTapped(object sender, Microsoft.UI.Xaml.Input.DoubleTappedRoutedEventArgs e)
    {
        _titleController.HandleDoubleClick();
    }

    public void TriggerRenameFromShortcut() => _titleController.HandleKeyF2();

    public void OpenRenameFileDialog()
    {
        if (_movie is not null)
        {
            _ = RunOrganizationAsync(move: false);
        }
    }

    private void MovieTitleText_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.F2)
        {
            _titleController.HandleKeyF2();
            e.Handled = true;
        }
        else if (e.Key == Windows.System.VirtualKey.C &&
                 Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
        {
            _titleController.HandleKeyCtrlC();
            e.Handled = true;
        }
    }

    private void MovieTitleEditBox_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            _titleController.HandleKeyEnter(MovieTitleEditBox.Text);
            e.Handled = true;
        }
        else if (e.Key == Windows.System.VirtualKey.Escape)
        {
            _titleController.HandleKeyEscape();
            e.Handled = true;
        }
    }

    private void MovieTitleEditBox_LostFocus(object sender, RoutedEventArgs e)
    {
        _titleController.HandleBlur(MovieTitleEditBox.Text);
    }
}

public sealed record CollectionPartCard(
    MovieRecord Record,
    string Title,
    string YearText,
    Visibility YearVisibility,
    Microsoft.UI.Xaml.Media.ImageSource? PosterSource,
    string StatusLabel,
    Microsoft.UI.Xaml.Media.Brush BadgeBackground,
    Microsoft.UI.Xaml.Media.Brush BadgeForeground,
    Microsoft.UI.Xaml.Media.Brush CardBorderBrush,
    Thickness CardBorderThickness,
    bool IsCurrentMovie);
