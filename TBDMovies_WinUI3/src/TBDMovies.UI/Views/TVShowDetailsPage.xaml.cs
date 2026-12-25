using System.Globalization;
using System.IO;
using System.Linq;
using TBDMovies.Application.Diagnostics;
using TBDMovies.Application.Playback;
using TBDMovies.Application.Services;
using TBDMovies.Application.Trakt;
using TBDMovies.Domain.Playback;
using TBDMovies.FileSystem.Safety;
using TBDMovies.UI.Models;
using TBDMovies.UI.Services;
using TBDMovies.Domain.Media;
using TBDMovies.Domain.Library.Movies;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;

namespace TBDMovies.UI.Views;

/// <summary>
/// TV show details.
/// <para>
/// The hierarchy comes from the catalog: the show is re-read by id on every navigation, its seasons and
/// episodes are the persisted rows, and an episode's state is derived from the media files registered
/// against it. Play and Open Folder act on the registered file; an episode whose file has disappeared
/// stays listed and is marked missing rather than being dropped.
/// </para>
/// <para>
/// Watched badges come from persisted episode watch events. The season line and the progress figure
/// continue to report local availability, while Play remains separate from the explicit watch action.
/// </para>
/// </summary>
public sealed partial class TVShowDetailsPage : Page, ILocalizableView, IActivatableView, IDeactivatableView
{
    private TVShowRecord _show = new(0, string.Empty, 0, [], string.Empty, []);
    private string _returnDestination = "library";
    private bool _isMatching;
    private bool _showFavorite;
    private bool _showWatchLater;
    private int? _showRating;
    private bool _showPersonalAvailable;
    private bool _playbackTrackingSubscribed;
    private bool _scrollToTopOnLoad;
    private readonly PostHandoffRequestLifetime _metadataRequests = new();
    private readonly PostHandoffRequestLifetime _posterRequests = new();
    private readonly PostHandoffRequestLifetime _seasonPosterPreloadRequests = new();
    private readonly PostHandoffRequestLifetime _episodeStillPreloadRequests = new();
    private readonly PostHandoffRequestLifetime _enrichmentRequests = new();
    private readonly PostHandoffRequestLifetime _availabilityRequests = new();
    private readonly PostHandoffRequestLifetime _actionRequests = new();
    private readonly PostHandoffRequestLifetime _subtitleRequests = new();
    private readonly PostHandoffRequestLifetime _batchSubtitleRequests = new();
    private bool _isBatchDownloadingSubtitles;
    private bool _skipNextActivateRefresh;
    private string? _activePosterReference;
    private string? _inFlightPosterReference;
    private static readonly Dictionary<int, int> _selectedSeasonByShowId = new();
    private int _activeSeasonNumber;
    private TvSeasonEpisodeFilter _activeSeasonFilter = TvSeasonEpisodeFilter.All;
    public int ActiveSeasonNumber => _activeSeasonNumber;
    public static IReadOnlyDictionary<int, int> SelectedSeasonByShowId => _selectedSeasonByShowId;
    private IReadOnlyList<SeasonDisplayRecord> _seasons = [];
    private IReadOnlyList<SeasonTabItem> _seasonTabs = [];
    private readonly TitleInteractionController _titleController;
    private (int SeasonNumber, EpisodeRecord? Episode) _nextMissingEpisode;
    private readonly HashSet<int> _cloudHydrationAttemptedShowIds = [];
    private EpisodeRecord? _upNextEpisode;
    private int _upNextSeasonNumber;
    private CancellationTokenSource? _upNextCountdownCts;
    private int _upNextCountdownRemaining;
    private const int AutoPlayCountdownSeconds = 5;
    private bool _hasStartedWatchingShow;
    private readonly Windows.UI.ViewManagement.UISettings _uiSettings = new();
    private Storyboard? _activeSeasonTransitionStoryboard;
    private string _currentVisualState = string.Empty;

    public TVShowDetailsPage()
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
            EnsurePlaybackTrackingSubscribed();
            UpdateDetailsLayout();
            if (_scrollToTopOnLoad)
            {
                Root.ChangeView(null, 0, null, true);
                _scrollToTopOnLoad = false;
            }
        };
        Unloaded += (_, _) => Deactivate();
        _titleController.OnDisplayTitleChanged = title =>
        {
            ShowTitleText.Text = title;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ShowTitleText, title);
        };
        _titleController.OnEditModeChanged = editing =>
        {
            if (editing)
            {
                ShowTitleViewPanel.Visibility = Visibility.Collapsed;
                ShowTitleEditBox.Visibility = Visibility.Visible;
                ShowTitleEditBox.Text = _titleController.DisplayTitle;
                ShowTitleEditBox.PlaceholderText = _titleController.CanonicalTitle;
                ShowTitleEditBox.Focus(FocusState.Programmatic);
                ShowTitleEditBox.SelectAll();
            }
            else
            {
                ShowTitleEditBox.Visibility = Visibility.Collapsed;
                ShowTitleViewPanel.Visibility = Visibility.Visible;
                ShowTitleText.Focus(FocusState.Programmatic);
            }
        };
        _titleController.OnCopyBadgeVisibilityChanged = visible =>
        {
            ShowTitleCopiedBadge.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        };
        _titleController.SaveHandler = customTitle =>
        {
            if (_show.Id <= 0) return false;
            AppServices.Tv.SetCustomDisplayTitle(_show.Id, customTitle);
            _show = _show with
            {
                CustomDisplayTitle = customTitle,
                Title = !string.IsNullOrWhiteSpace(customTitle) ? customTitle : (_show.CanonicalTitle ?? _show.Title)
            };
            return true;
        };
        SetShow(_show);
    }

    public event EventHandler? BackRequested;
    public event EventHandler<string>? GenreRequested;
    public event EventHandler<int>? YearRequested;

    public void Deactivate()
    {
        UnsubscribePlaybackTracking();
        _metadataRequests.Cancel();
        _posterRequests.Cancel();
        _seasonPosterPreloadRequests.Cancel();
        _episodeStillPreloadRequests.Cancel();
        _enrichmentRequests.Cancel();
        _availabilityRequests.Cancel();
        _actionRequests.Cancel();
        _subtitleRequests.Cancel();
        _batchSubtitleRequests.Cancel();
        _isBatchDownloadingSubtitles = false;
        _skipNextActivateRefresh = false;
        DownloadSeasonSubtitlesText.Text = LocalizationService.Text("DownloadSeasonSubtitles");
        CancelUpNextCountdown(hideStrip: true);
        MissingEpisodeGapsInfoBar.IsOpen = false;
        MissingEpisodeGapsInfoBar.Visibility = Visibility.Collapsed;
        _activeSeasonFilter = TvSeasonEpisodeFilter.All;
        SeasonFilterPillBar.Visibility = Visibility.Collapsed;
        _activePosterReference = null;
        _inFlightPosterReference = null;
        _activeSeasonTransitionStoryboard?.Stop();
        _activeSeasonTransitionStoryboard = null;
        EpisodesRepeater.Opacity = 1.0;
        if (EpisodesRepeater.RenderTransform is TranslateTransform tt)
        {
            tt.Y = 0;
        }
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
        if (_skipNextActivateRefresh)
        {
            _skipNextActivateRefresh = false;
            return;
        }

        RefreshEpisodeProgress();
        if (_show.Id > 0 && AppServices.IsAvailable)
        {
            ReloadShowPersonalState();
            UpdateShowPersonalVisuals();
        }
    }

    private void RefreshEpisodeProgress(TBDMovies.Application.Dto.TvShowDetails? prefetchedDetails = null)
    {
        if (_show.Id <= 0 || !AppServices.IsAvailable) return;

        try
        {
            var details = prefetchedDetails ?? AppServices.Tv.GetShowDetails(_show.Id);
            _show = AppServices.LocalizeShow(TvProjection.ToDetails(details));
        }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine($"[TVShowDetails] RefreshEpisodeProgress failed: {error.Message}");
        }

        if (_seasons.Count > 0)
        {
            var allEpisodes = _seasons.SelectMany(s => s.Episodes).ToList();
            var watchedEpisodeIds = _show.Seasons.SelectMany(s => s.Episodes).Where(e => e.Watched).Select(e => e.Id).ToHashSet();
            foreach (var ep in allEpisodes)
            {
                ep.Watched = watchedEpisodeIds.Contains(ep.EpisodeId);
            }
            foreach (var seasonDisplay in _seasons)
            {
                var modelSeason = _show.Seasons.FirstOrDefault(s => s.Number == seasonDisplay.Number);
                if (modelSeason is not null)
                {
                    seasonDisplay.UpdateWatchedCount(modelSeason.WatchedCount);
                }
            }
            foreach (var tab in _seasonTabs)
            {
                tab.NotifyProgressChanged();
            }
            UpdateNextEpisodeHighlights();
            UpdateShowSummary();
            UpdateMarkShowWatchedItem();
            var activeSeason = _seasons.FirstOrDefault(s => s.Number == _activeSeasonNumber);
            UpdateMarkSeasonWatchedButton(activeSeason);
            ApplySeasonFilter(activeSeason);
        }
    }

    private void OnPlaybackEnded(object? sender, int mediaFileId)
    {
        if (mediaFileId <= 0) return;

        DispatcherQueue?.TryEnqueue(() =>
        {
            if (_show.Id <= 0 || !AppServices.IsAvailable) return;

            TBDMovies.Application.Dto.TvShowDetails showDetails;
            try
            {
                showDetails = AppServices.Tv.GetShowDetails(_show.Id);
            }
            catch (Exception error)
            {
                System.Diagnostics.Debug.WriteLine($"[TVShowDetails] OnPlaybackEnded failed: {error.Message}");
                return;
            }

            var finishedEpisode = showDetails.Seasons
                .SelectMany(s => s.Episodes.Select(ep => (SeasonNumber: s.Number, Episode: ep)))
                .FirstOrDefault(x => x.Episode.MediaFiles.Any(f => f.Id == mediaFileId));
            if (finishedEpisode.Episode is null)
            {
                return;
            }

            RefreshEpisodeProgress(showDetails);

            if (!AppServices.PlaybackTracking.ShouldOfferUpNext(mediaFileId))
            {
                return;
            }

            var candidates = _show.Seasons
                .SelectMany(s => s.Episodes.Select(ep => new UpNextEpisodeCandidate(
                    ep.Id,
                    s.Number,
                    ep.Number,
                    ep.HasLocalFile,
                    ep.IsFileMissing)))
                .ToArray();

            var nextCandidate = PlaybackTrackingService.FindNextLocalEpisode(
                candidates,
                finishedEpisode.SeasonNumber,
                finishedEpisode.Episode.Number);
            if (nextCandidate is null)
            {
                return;
            }

            var nextEpisode = _show.Seasons
                .Where(s => s.Number == nextCandidate.SeasonNumber)
                .SelectMany(s => s.Episodes)
                .FirstOrDefault(ep => ep.Id == nextCandidate.EpisodeId);
            if (nextEpisode is null)
            {
                return;
            }

            ShowUpNextStrip(nextCandidate.SeasonNumber, nextEpisode);
        });
    }

    private void ShowUpNextStrip(int seasonNumber, EpisodeRecord nextEpisode)
    {
        CancelUpNextCountdown(hideStrip: false);
        _upNextEpisode = nextEpisode;
        _upNextSeasonNumber = seasonNumber;
        UpdateUpNextStripText();
        UpNextStripBorder.Visibility = Visibility.Visible;
        TBDMovies.UI.Helpers.MotionHelper.AnimatePageEntrance(UpNextStripBorder);

        if (AppServices.IsAvailable && AppServices.PlaybackTracking.IsAutoPlayNextEpisodeEnabled())
        {
            _ = RunUpNextAutoPlayCountdownAsync(nextEpisode);
        }
        else
        {
            _upNextCountdownRemaining = 0;
            UpNextCountdownText.Visibility = Visibility.Collapsed;
            UpNextDismissButton.Content = LocalizationService.Text("Dismiss");
        }
    }

    private void UpdateUpNextStripText()
    {
        if (_upNextEpisode is null) return;
        var episodeCode = string.Create(
            CultureInfo.InvariantCulture,
            $"S{_upNextSeasonNumber:D2}E{_upNextEpisode.Number:D2}");
        UpNextStripTitleText.Text = LocalizationService.Digits(
            LocalizationService.Format("UpNextEpisodeFormat", episodeCode, _upNextEpisode.Title));
        UpNextPlayButton.Content = LocalizationService.Text("UpNextPlayNow");
        if (_upNextCountdownCts is not null && _upNextCountdownRemaining > 0)
        {
            UpNextCountdownText.Text = LocalizationService.Digits(
                LocalizationService.Format("UpNextAutoPlayCountdownFormat", _upNextCountdownRemaining));
            UpNextCountdownText.Visibility = Visibility.Visible;
            UpNextDismissButton.Content = LocalizationService.Text("Cancel");
        }
        else
        {
            UpNextCountdownText.Visibility = Visibility.Collapsed;
            UpNextDismissButton.Content = LocalizationService.Text("Dismiss");
        }
    }

    private async Task RunUpNextAutoPlayCountdownAsync(EpisodeRecord targetEpisode)
    {
        var cts = new CancellationTokenSource();
        _upNextCountdownCts = cts;
        var token = cts.Token;

        try
        {
            UpNextDismissButton.Content = LocalizationService.Text("Cancel");
            UpNextCountdownText.Visibility = Visibility.Visible;

            for (var remaining = AutoPlayCountdownSeconds; remaining > 0; remaining--)
            {
                if (token.IsCancellationRequested || _upNextEpisode?.Id != targetEpisode.Id)
                {
                    return;
                }

                _upNextCountdownRemaining = remaining;
                UpNextCountdownText.Text = LocalizationService.Digits(
                    LocalizationService.Format("UpNextAutoPlayCountdownFormat", remaining));

                await Task.Delay(1000, token);
            }

            if (token.IsCancellationRequested || _upNextEpisode?.Id != targetEpisode.Id)
            {
                return;
            }

            CancelUpNextCountdown(hideStrip: true);
            await PlayEpisodeAsync(targetEpisode);
        }
        catch (OperationCanceledException)
        {
            // Cancelled by user or page deactivation.
        }
        catch (Exception error)
        {
            SecurityDiagnostics.Record("UpNextAutoPlay", error, AppServices.DataFolder);
            CancelUpNextCountdown(hideStrip: true);
        }
        finally
        {
            if (ReferenceEquals(_upNextCountdownCts, cts))
            {
                _upNextCountdownCts = null;
                _upNextCountdownRemaining = 0;
            }
            cts.Dispose();
        }
    }

    private void CancelUpNextCountdown(bool hideStrip)
    {
        var cts = _upNextCountdownCts;
        _upNextCountdownCts = null;
        _upNextCountdownRemaining = 0;
        if (cts is not null)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
            cts.Dispose();
        }

        if (hideStrip)
        {
            _upNextEpisode = null;
            _upNextSeasonNumber = 0;
            UpNextStripBorder.Visibility = Visibility.Collapsed;
            UpNextCountdownText.Visibility = Visibility.Collapsed;
        }
    }

    private async void UpNextPlayButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var episode = _upNextEpisode ?? _show.NextPlayableEpisode?.Episode;
            CancelUpNextCountdown(hideStrip: true);
            if (episode is not null)
            {
                await PlayEpisodeAsync(episode);
            }
        }
        catch (Exception error)
        {
            SecurityDiagnostics.Record("UpNextPlay", error, AppServices.DataFolder);
            _ = ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
    }

    private void UpNextDismissButton_Click(object sender, RoutedEventArgs e)
    {
        CancelUpNextCountdown(hideStrip: true);
    }

    public void SetReturnDestination(string destination)
    {
        _returnDestination = destination;
    }

    /// <summary>Loads one show's hierarchy from the catalog.</summary>
    public bool IsLoadedSuccessfully { get; private set; }

    public void LoadShow(int showId)
    {
        IsLoadedSuccessfully = false;
        _metadataRequests.Cancel();
        try
        {
            var details = AppServices.LocalizeShow(TvProjection.ToDetails(AppServices.Tv.GetShowDetails(showId)));
            SetShow(details);
            _skipNextActivateRefresh = true;
            BeginSeasonEnrichment(showId);
            IsLoadedSuccessfully = true;
            if ((details.MetadataStatus == MetadataStatus.Pending || details.Seasons.Count == 0 || details.EpisodeCount == 0)
                && !details.Seasons.Any(s => s.Episodes.Any(e => e.HasLocalFile))
                && !string.IsNullOrWhiteSpace(details.ExternalId)
                // Hydration reloads the show on completion; without this guard a show TMDB
                // legitimately reports with 0 episodes would re-hydrate in an endless loop.
                && _cloudHydrationAttemptedShowIds.Add(showId))
            {
                HydrateCloudShowMetadata(showId);
            }
        }
        catch (Exception error)
        {
            SetShow(new TVShowRecord(0, string.Empty, 0, [], string.Empty, []));
            _ = ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
    }

    private void HydrateCloudShowMetadata(int showId)
    {
        if (showId <= 0 || !AppServices.IsAvailable || AppServices.Metadata is not { IsConfigured: true })
        {
            return;
        }

        var request = _metadataRequests.Begin();
        _ = Task.Run(async () =>
        {
            try
            {
                var refreshed = await AppServices.Matching.RefreshTvShowMetadataAsync(showId, fetchEpisodes: true, request.Token).ConfigureAwait(false);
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

                if (request.Token.IsCancellationRequested)
                {
                    return;
                }

                DispatcherQueue?.TryEnqueue(() =>
                {
                    if (request.IsCurrent && _show.Id == showId)
                    {
                        LoadShow(showId);
                    }
                });
            }
            catch
            {
                // Cloud metadata hydration is best-effort; keep the local shell if offline or canceled.
            }
        });
    }

    public void LoadCloudShow(TVShowRecord cloudShow)
    {
        ArgumentNullException.ThrowIfNull(cloudShow);
        if (AppServices.IsAvailable
            && cloudShow.Id <= 0
            && !string.IsNullOrWhiteSpace(cloudShow.ExternalId)
            && !string.IsNullOrWhiteSpace(cloudShow.Title))
        {
            var upfrontId = AppServices.EnsureCloudShow(cloudShow);
            if (upfrontId is > 0)
            {
                LoadShow(upfrontId.Value);
                return;
            }
        }

        SetShow(cloudShow);
        IsLoadedSuccessfully = true;

        if (!AppServices.IsAvailable || AppServices.Metadata is not { IsConfigured: true })
        {
            return;
        }

        var request = _metadataRequests.Begin();
        _ = Task.Run(async () =>
        {
            try
            {
                TBDMovies.Domain.Metadata.Contracts.TvShowMetadata? metadata = null;
                if (!string.IsNullOrWhiteSpace(cloudShow.ExternalId))
                {
                    metadata = await AppServices.Metadata.GetTvShowAsync(cloudShow.ExternalId, request.Token).ConfigureAwait(false);
                }
                else if (!string.IsNullOrWhiteSpace(cloudShow.Title))
                {
                    var query = new TBDMovies.Domain.Metadata.Contracts.TvSearchQuery(
                        cloudShow.Title,
                        cloudShow.Year > 0 ? cloudShow.Year : null);
                    var candidates = await AppServices.Metadata.SearchTvAsync(query, request.Token).ConfigureAwait(false);
                    var top = candidates.FirstOrDefault();
                    if (top is not null && !string.IsNullOrWhiteSpace(top.ExternalId))
                    {
                        metadata = await AppServices.Metadata.GetTvShowAsync(top.ExternalId, request.Token).ConfigureAwait(false);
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

                var seasons = metadata.Seasons
                    .OrderBy(s => s.SeasonNumber)
                    .Select(s => new SeasonRecord(
                        0,
                        s.SeasonNumber,
                        s.Episodes.Select(ep => new EpisodeRecord(
                            0,
                            ep.EpisodeNumber,
                            string.IsNullOrWhiteSpace(ep.Title) ? $"Episode {ep.EpisodeNumber}" : ep.Title!,
                            ep.RuntimeMinutes is int mins && mins > 0 ? $"{mins} min" : string.Empty,
                            Watched: false,
                            HasLocalFile: false,
                            IsFileMissing: false,
                            Overview: ep.Overview ?? string.Empty,
                            StillReference: ep.StillReference)).ToArray(),
                        s.PosterReference))
                    .ToArray();

                var updated = cloudShow with
                {
                    Title = string.IsNullOrWhiteSpace(cloudShow.CustomDisplayTitle) && !string.IsNullOrWhiteSpace(metadata.Title)
                        ? metadata.Title
                        : cloudShow.Title,
                    CanonicalTitle = metadata.Title ?? cloudShow.CanonicalTitle,
                    Year = metadata.FirstAirYear ?? cloudShow.Year,
                    Genres = metadata.Genres.Length > 0 ? metadata.Genres : cloudShow.Genres,
                    Overview = metadata.Overview ?? cloudShow.Overview,
                    Rating = metadata.Rating,
                    PosterReference = metadata.PosterReference ?? cloudShow.PosterReference,
                    BackdropReference = metadata.BackdropReference ?? cloudShow.BackdropReference,
                    Seasons = seasons.Length > 0 ? seasons : cloudShow.Seasons,
                    ExternalId = metadata.ExternalId ?? cloudShow.ExternalId,
                    OriginalTitle = metadata.OriginalTitle ?? cloudShow.OriginalTitle,
                    Tagline = metadata.Tagline ?? cloudShow.Tagline,
                };

                var materializedId = AppServices.EnsureCloudShow(updated);
                if (materializedId is > 0)
                {
                    AppServices.LocalizedMetadata?.UpsertBilingual(
                        "show",
                        materializedId.Value,
                        metadata.OriginalLanguage,
                        metadata.EnglishText,
                        metadata.ArabicText);
                }
                DispatcherQueue?.TryEnqueue(() =>
                {
                    if (!request.IsCurrent || _show.Id > 0)
                    {
                        return;
                    }

                    if (materializedId is > 0)
                    {
                        LoadShow(materializedId.Value);
                    }
                    else
                    {
                        SetShow(updated);
                    }
                });
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception error)
            {
                System.Diagnostics.Debug.WriteLine($"[TVShowDetailsPage] LoadCloudShow metadata failed: {error.Message}");
            }
        }, request.Token);
    }

    public void SetShow(TVShowRecord show)
    {
        _metadataRequests.Cancel();
        _posterRequests.Cancel();
        _seasonPosterPreloadRequests.Cancel();
        _episodeStillPreloadRequests.Cancel();
        _enrichmentRequests.Cancel();
        _availabilityRequests.Cancel();
        _actionRequests.Cancel();
        _subtitleRequests.Cancel();
        _batchSubtitleRequests.Cancel();
        _isBatchDownloadingSubtitles = false;
        DownloadSeasonSubtitlesText.Text = LocalizationService.Text("DownloadSeasonSubtitles");
        CancelUpNextCountdown(hideStrip: true);
        MissingEpisodeGapsInfoBar.IsOpen = false;
        MissingEpisodeGapsInfoBar.Visibility = Visibility.Collapsed;
        _activeSeasonFilter = TvSeasonEpisodeFilter.All;
        SeasonFilterPillBar.Visibility = Visibility.Collapsed;
        _activePosterReference = null;
        _inFlightPosterReference = null;
        _seasons = [];
        _seasonTabs = [];
        _activeSeasonNumber = 0;
        SetMatchingState(false);
        if (_show.Id != show.Id || !string.Equals(_show.ExternalId, show.ExternalId, StringComparison.Ordinal))
        {
            _scrollToTopOnLoad = !Root.ChangeView(null, 0, null, true);
        }
        _show = show;
        ReloadShowPersonalState();
        _titleController.Initialize(show.CanonicalTitle ?? show.Title, show.CustomDisplayTitle);
        ShowTitleText.Text = _titleController.DisplayTitle;
        ShowTitleCopiedText.Text = LocalizationService.Text("TitleCopied");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ShowTitleText, _titleController.DisplayTitle);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(ShowTitleText, LocalizationService.Text("CustomTitleAccessibleHelp"));
        OverviewText.Text = show.Overview;
        GenresControl.ItemsSource = show.Genres.Select(LocalizationService.Genre).ToArray();
        GenresControl.Visibility = show.Genres.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        TaglineText.Text = show.Tagline?.Trim() ?? string.Empty;
        TaglineText.Visibility = string.IsNullOrWhiteSpace(show.Tagline) ? Visibility.Collapsed : Visibility.Visible;

        // A show registered from file names has no overview yet; a heading with nothing under it reads
        // as a rendering fault, so the block goes away until there is text for it.
        var hasOverview = !string.IsNullOrWhiteSpace(show.Overview);
        OverviewText.Visibility = hasOverview ? Visibility.Visible : Visibility.Collapsed;
        _overviewExpanded = false;
        UpdateOverview();

        UpdateShowSummary();
        var isLocalCatalogEntry = show.Id > 0;
        MatchButton.IsEnabled = isLocalCatalogEntry && !_isMatching;
        RefreshMetadataMenuItem.IsEnabled = isLocalCatalogEntry && !_isMatching;
        ChangeMatchMenuItem.IsEnabled = isLocalCatalogEntry && !_isMatching;
        MoreRefreshMetadataItem.IsEnabled = isLocalCatalogEntry && !_isMatching;
        MoreChangeMatchItem.IsEnabled = isLocalCatalogEntry && !_isMatching;
        MoreRefreshMetadataItem.Visibility = isLocalCatalogEntry ? Visibility.Visible : Visibility.Collapsed;
        MoreChangeMatchItem.Visibility = isLocalCatalogEntry ? Visibility.Visible : Visibility.Collapsed;
        MoreMetadataSeparator.Visibility = isLocalCatalogEntry ? Visibility.Visible : Visibility.Collapsed;
        AddToListButton.Visibility = isLocalCatalogEntry ? Visibility.Visible : Visibility.Collapsed;
        ShowFavoriteButton.Visibility = isLocalCatalogEntry ? Visibility.Visible : Visibility.Collapsed;
        ShowWatchLaterButton.Visibility = isLocalCatalogEntry ? Visibility.Visible : Visibility.Collapsed;
        HeroRateButton.Visibility = isLocalCatalogEntry ? Visibility.Visible : Visibility.Collapsed;
        _showRating = isLocalCatalogEntry && AppServices.IsAvailable ? AppServices.GetPersonalRating("SHOW", show.Id) : null;
        CloudOnlyBanner.Visibility = isLocalCatalogEntry ? Visibility.Collapsed : Visibility.Visible;
        UpdateExternalLinksVisibility();
        ApplyLocalization();
        if (_seasons.Count == 0)
        {
            UpdatePosterVisuals();
        }
        PreloadSeasonPosters(show);
    }

    public static Style EpisodePlayButtonStyle(bool isNextEpisode)
    {
        return (Style)Microsoft.UI.Xaml.Application.Current.Resources[
            isNextEpisode ? "AccentControlButtonStyle" : "SubtleControlButtonStyle"];
    }

    public static Style SeasonTabButtonStyle(bool isSelected)
    {
        return (Style)Microsoft.UI.Xaml.Application.Current.Resources[
            isSelected ? "AccentControlButtonStyle" : "SubtleControlButtonStyle"];
    }

    public static Brush EpisodeWatchedBrush(bool watched)
    {
        var key = watched ? "AccentTextFillColorPrimaryBrush" : "FigmaTextSecondaryBrush";
        return ThemeService.ResolveThemeBrush(key)
            ?? ThemeService.ResolveThemeBrush("TextFillColorSecondaryBrush")
            ?? new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    private bool _overviewExpanded;

    private void OverviewText_IsTextTrimmedChanged(TextBlock sender, IsTextTrimmedChangedEventArgs args)
        => UpdateOverviewToggle();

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
        !string.IsNullOrWhiteSpace(_show?.Overview) && (_overviewExpanded || OverviewText.IsTextTrimmed)
            ? Visibility.Visible : Visibility.Collapsed;

    public void ApplyLocalization()
    {
        UpdateOverview();
        FlowDirection = LocalizationService.FlowDirection;
        Root.FlowDirection = LocalizationService.FlowDirection;
        HeroGrid.FlowDirection = LocalizationService.FlowDirection;
        HeroCopyPanel.FlowDirection = LocalizationService.FlowDirection;
        ReadingPane.FlowDirection = LocalizationService.FlowDirection;
        AddToListFlyout.Placement = LocalizationService.FlowDirection == FlowDirection.RightToLeft
            ? Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight
            : Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft;
        MatchFlyout.Placement = AddToListFlyout.Placement;

        KindText.Text = LocalizationService.Text("TvShow");
        OriginalTitleText.Text = string.IsNullOrWhiteSpace(_show.OriginalTitle)
            ? string.Empty
            : LocalizationService.Format("OriginalTitleFormat", _show.OriginalTitle);
        OriginalTitleText.Visibility = string.IsNullOrWhiteSpace(_show.OriginalTitle) || string.Equals(_show.Title, _show.OriginalTitle, StringComparison.OrdinalIgnoreCase)
            ? Visibility.Collapsed
            : Visibility.Visible;
        CloudOnlyNoticeText.Text = LocalizationService.Text("CloudOnlyDetailsNotice");
        ShowTitleCopiedText.Text = LocalizationService.Text("TitleCopied");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(ShowTitleText, LocalizationService.Text("CustomTitleAccessibleHelp"));
        ProgressLabelText.Text = LocalizationService.Text("EpisodesOnDisk");
        ContinueWatchingCardTitleText.Text = LocalizationService.Text("ContinueWatching");
        PlayNextText.Text = LocalizationService.Text("PlayNextEpisode");
        AddToListText.Text = LocalizationService.Text("AddToList");
        RefreshMetadataMenuItem.Text = LocalizationService.Text("RefreshMetadata");
        ChangeMatchMenuItem.Text = LocalizationService.Text("DetailsChangeMatch");
        MoreRefreshMetadataItem.Text = LocalizationService.Text("RefreshMetadata");
        MoreChangeMatchItem.Text = LocalizationService.Text("DetailsChangeMatch");
        UpdateShowPersonalVisuals();
        UpdateNextAirDateVisuals();
        MoreButton.SetValue(AutomationProperties.NameProperty, LocalizationService.Text("MoreOptions"));
        ToolTipService.SetToolTip(MoreButton, LocalizationService.Text("MoreOptions"));
        UpdateMarkShowWatchedItem();
        RemoveShowFromLibraryItem.Text = LocalizationService.Text("RemoveFromLibrary");
        RemoveShowFromLibraryItem.IsEnabled = _show.Id > 0;
        OpenOnTmdbItem.Text = LocalizationService.Text("OpenOnTmdb");
        UpdateExternalLinksVisibility();
        UpdateSeasonsHeadingAndTabsVisibility();
        if (!_isBatchDownloadingSubtitles)
        {
            DownloadSeasonSubtitlesText.Text = LocalizationService.Text("DownloadSeasonSubtitles");
        }

        UpdateShowSummary();
        UpdateUpNextStripText();
        UpdateMetadataFooter();
        UpdateSeasonsUI(BuildSeasons(_show));
        UpdateMatchButtonVisuals();
        ProbeEpisodeStorageAvailability(_show);
    }

    private void UpdateShowSummary()
    {
        var seasonLabel = LocalizationService.Format(
            _show.SeasonCount == 1 ? "SeasonCountFormat" : "SeasonsCountFormat",
            _show.SeasonCount);
        var episodeLabel = $"{LocalizationService.Number(_show.EpisodeCount)} {LocalizationService.Text("Episodes")}";
        YearButton.Visibility = _show.Year > 0 ? Visibility.Visible : Visibility.Collapsed;
        YearButtonText.Text = _show.Year > 0 ? LocalizationService.Digits(_show.Year.ToString(CultureInfo.InvariantCulture)) : string.Empty;
        ShowMetaText.Text = string.Join(
            " · ",
            new[] { seasonLabel, episodeLabel }
                .Where(value => !string.IsNullOrWhiteSpace(value)));

        if (_show.Rating is { } rating && rating > 0)
        {
            RatingText.Text = LocalizationService.Digits(rating.ToString("0.0", CultureInfo.InvariantCulture));
            RatingPanel.Visibility = Visibility.Visible;
        }
        else
        {
            RatingPanel.Visibility = Visibility.Collapsed;
        }

        ProgressValueText.Text = _show.ProgressLine;
        if (_show.EpisodeCount > 0)
        {
            ShowWatchedProgressPanel.Visibility = Visibility.Visible;
            ShowWatchedProgressText.Text = _show.WatchedProgressLine;
            ShowWatchedProgressBar.Value = _show.WatchedPercent;
        }
        else
        {
            ShowWatchedProgressPanel.Visibility = Visibility.Collapsed;
        }

        var hasResumeProgress = false;
        var next = _show.NextPlayableEpisode;
        if (next is not null)
        {
            _nextMissingEpisode = default;
            var episodeCode = string.Create(
                CultureInfo.InvariantCulture,
                $"S{next.SeasonNumber:D2}E{next.EpisodeNumber:D2}");
            var resumeSeconds = AppServices.IsAvailable
                ? AppServices.GetEpisodeResumeSeconds(next.Episode.Id)
                : null;
            hasResumeProgress = resumeSeconds is > 0;
            var playLabel = resumeSeconds is double pos
                ? LocalizationService.Digits(LocalizationService.Format("ResumeFromFormat", AppServices.FormatResumeTimestamp(pos)))
                : LocalizationService.Text("PlayNextEpisode");
            var heroPlayLabel = resumeSeconds is double heroPos
                ? LocalizationService.Digits(LocalizationService.Format("ResumeFromFormat", AppServices.FormatResumeTimestamp(heroPos)))
                : LocalizationService.Format("PlayEpisodeFormat", episodeCode);

            HeroRelinkNextButton.IsEnabled = true;
            HeroRelinkNextButton.Visibility = Visibility.Visible;
            HeroRelinkNextGlyph.Glyph = "\uE768";
            HeroRelinkNextText.Text = heroPlayLabel;
            ToolTipService.SetToolTip(HeroRelinkNextButton, heroPlayLabel);
            HeroRelinkNextButton.SetValue(AutomationProperties.NameProperty, heroPlayLabel);

            PlayNextButton.IsEnabled = true;
            PlayNextButton.Visibility = Visibility.Visible;
            PlayNextGlyph.Glyph = "\uE768";
            PlayNextText.Text = playLabel;
            ToolTipService.SetToolTip(PlayNextButton, playLabel);
            PlayNextButton.SetValue(AutomationProperties.NameProperty, playLabel);

            PlayNextEpisodeText.Text = LocalizationService.Digits(LocalizationService.Format(
                "HomeContinueEpisodeFormat",
                next.SeasonNumber,
                next.EpisodeNumber,
                next.Episode.Title));
            PlayNextEpisodeText.Visibility = Visibility.Visible;
        }
        else
        {
            var relinkCandidates = _show.Id > 0
                ? _show.Seasons
                    .OrderBy(s => s.Number == 0 ? int.MaxValue : s.Number)
                    .SelectMany(s => s.Episodes
                        .OrderBy(e => e.Number)
                        .Select(e => (SeasonNumber: s.Number, Episode: (EpisodeRecord?)e)))
                    .Where(pair => pair.Episode is not null
                        && pair.Episode.Id > 0
                        && (!pair.Episode.HasLocalFile || pair.Episode.IsFileMissing))
                    .ToList()
                : [];

            var targetEpisode = relinkCandidates.FirstOrDefault(pair => !pair.Episode!.Watched);
            if (targetEpisode.Episode is null && relinkCandidates.Count > 0)
            {
                targetEpisode = relinkCandidates[0];
            }

            if (targetEpisode.Episode is not null)
            {
                _nextMissingEpisode = targetEpisode;
                var episodeCode = string.Create(
                    CultureInfo.InvariantCulture,
                    $"S{targetEpisode.SeasonNumber:D2}E{targetEpisode.Episode.Number:D2}");
                var relinkLabel = LocalizationService.Format("RelinkEpisodeFormat", episodeCode);
                HeroRelinkNextButton.IsEnabled = true;
                HeroRelinkNextButton.Visibility = Visibility.Visible;
                HeroRelinkNextGlyph.Glyph = "\uE71B";
                HeroRelinkNextText.Text = relinkLabel;
                ToolTipService.SetToolTip(HeroRelinkNextButton, relinkLabel);
                HeroRelinkNextButton.SetValue(AutomationProperties.NameProperty, relinkLabel);

                PlayNextButton.IsEnabled = true;
                PlayNextButton.Visibility = Visibility.Visible;
                PlayNextGlyph.Glyph = "\uE71B";
                PlayNextText.Text = relinkLabel;
                PlayNextEpisodeText.Text = LocalizationService.Digits(LocalizationService.Format(
                    "HomeContinueEpisodeFormat",
                    targetEpisode.SeasonNumber,
                    targetEpisode.Episode.Number,
                    targetEpisode.Episode.Title));
                PlayNextEpisodeText.Visibility = Visibility.Visible;

                ToolTipService.SetToolTip(PlayNextButton, relinkLabel);
                PlayNextButton.SetValue(AutomationProperties.NameProperty, relinkLabel);
            }
            else
            {
                _nextMissingEpisode = default;
                HeroRelinkNextButton.IsEnabled = false;
                HeroRelinkNextButton.Visibility = Visibility.Collapsed;
                PlayNextButton.IsEnabled = false;
                PlayNextButton.Visibility = Visibility.Collapsed;
                PlayNextGlyph.Glyph = "\uE768";
                PlayNextText.Text = LocalizationService.Text("PlayNextEpisode");
                PlayNextEpisodeText.Text = string.Empty;
                PlayNextEpisodeText.Visibility = Visibility.Collapsed;

                ToolTipService.SetToolTip(PlayNextButton, LocalizationService.Text("PlayNextEpisode"));
                PlayNextButton.SetValue(AutomationProperties.NameProperty, LocalizationService.Text("PlayNextEpisode"));
            }
        }

        _hasStartedWatchingShow = _show.WatchedEpisodeCount > 0 || hasResumeProgress;
        UpdateContinueWatchingCardVisibility();
    }

    private void UpdateContinueWatchingCardVisibility()
    {
        var hasContent =
            ShowWatchedProgressPanel.Visibility == Visibility.Visible
            || PlayNextEpisodeText.Visibility == Visibility.Visible
            || NextAirDateText.Visibility == Visibility.Visible
            || PlayNextButton.Visibility == Visibility.Visible;

        ContinueWatchingCard.Visibility = _hasStartedWatchingShow && hasContent
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void UpdateMetadataFooter()
    {
        var hasPendingMetadata = string.IsNullOrWhiteSpace(_show.ExternalId)
            || _show.MetadataStatus is MetadataStatus.Pending or MetadataStatus.Failed;
        var needsReview = _show.MetadataStatus == MetadataStatus.NeedsMatch;

        MetadataStatusText.Text = LocalizationService.Text(
            hasPendingMetadata ? "DetailsUnmatched" : needsReview ? "ReviewMatch" : "Matched");

        var identityText = hasPendingMetadata
            ? string.Empty
            : (_show.CanonicalTitle ?? _show.Title)
              + (_show.Year > 0 ? " (" + LocalizationService.Digits(_show.Year.ToString(CultureInfo.InvariantCulture)) + ")" : string.Empty);
        MatchedIdentityText.Text = identityText;
        MatchedIdentityText.Visibility = string.IsNullOrWhiteSpace(identityText)
            ? Visibility.Collapsed
            : Visibility.Visible;

        DateAddedText.Text = _show.DateAdded == default
            ? string.Empty
            : LocalizationService.Format(
                "DetailsDateAdded",
                LocalizationService.Digits(_show.DateAdded.ToLocalTime().ToString("d", LocalizationService.Culture)));
        DateAddedText.Visibility = _show.DateAdded == default
            ? Visibility.Collapsed
            : Visibility.Visible;

        MetadataFooter.Visibility = _show.Id > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateNextAirDateVisuals()
    {
        var todayUtc = DateTime.UtcNow.Date;
        var nextUpcoming = _show.Seasons
            .Where(s => s.Number > 0)
            .SelectMany(s => s.Episodes.Select(ep => (SeasonNumber: s.Number, Episode: ep)))
            .Select(pair =>
            {
                var parsed = !string.IsNullOrWhiteSpace(pair.Episode.AirDate) &&
                    DateTimeOffset.TryParse(pair.Episode.AirDate, System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var dto)
                    ? dto
                    : (DateTimeOffset?)null;
                return (pair.SeasonNumber, pair.Episode, AirDate: parsed);
            })
            .Where(x => x.AirDate.HasValue && x.AirDate.Value.UtcDateTime.Date >= todayUtc)
            .OrderBy(x => x.AirDate!.Value)
            .ThenBy(x => x.SeasonNumber)
            .ThenBy(x => x.Episode.Number)
            .FirstOrDefault();

        if (nextUpcoming.AirDate is DateTimeOffset airDate)
        {
            var countdown = LocalizationService.FormatUpcomingCountdown(airDate, todayUtc);
            NextAirDateText.Text = LocalizationService.Digits(LocalizationService.Format(
                "NextEpisodeAirsFormat",
                nextUpcoming.SeasonNumber,
                nextUpcoming.Episode.Number,
                countdown));
            NextAirDateText.Visibility = Visibility.Visible;
        }
        else if (AppServices.IsAvailable && AppServices.GetCachedCalendarNextEpisode(_show.Title, _show.Year) is { } calEp)
        {
            var countdown = LocalizationService.FormatUpcomingCountdown(calEp.AirDate, todayUtc);
            NextAirDateText.Text = LocalizationService.Digits(LocalizationService.Format(
                "NextEpisodeAirsFormat",
                calEp.SeasonNumber,
                calEp.EpisodeNumber,
                countdown));
            NextAirDateText.Visibility = Visibility.Visible;
        }
        else
        {
            NextAirDateText.Text = string.Empty;
            NextAirDateText.Visibility = Visibility.Collapsed;
        }

        UpdateContinueWatchingCardVisibility();
    }

    private void ReloadShowPersonalState()
    {
        _showFavorite = false;
        _showWatchLater = false;
        _showPersonalAvailable = false;
        if (_show.Id <= 0) return;
        try
        {
            var state = AppServices.ShowPersonal.GetState(_show.Id);
            _showFavorite = state.IsFavorite;
            _showWatchLater = state.WatchLater;
            _showPersonalAvailable = true;
        }
        catch (Exception error)
        {
            _ = ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
    }

    private void UpdateShowPersonalVisuals()
    {
        ShowFavoriteButton.IsEnabled = _showPersonalAvailable;
        ShowWatchLaterButton.IsEnabled = _showPersonalAvailable;
        ShowFavoriteGlyph.Glyph = _showFavorite ? "\uEB52" : "\uEB51";
        ShowWatchLaterGlyph.Glyph = _showWatchLater ? "\uE735" : "\uE734";
        ShowFavoriteButton.Style = (Style)Resources[_showFavorite ? "TvDetailsSelectedButtonStyle" : "TvDetailsButtonStyle"];
        ShowWatchLaterButton.Style = (Style)Resources[_showWatchLater ? "TvDetailsSelectedButtonStyle" : "TvDetailsButtonStyle"];
        var favoriteLabel = LocalizationService.Text(_showFavorite ? "RemoveFromFavorites" : "AddToFavorites");
        var watchLaterLabel = LocalizationService.Text(_showWatchLater ? "RemoveFromWatchLater" : "AddToWatchLater");
        ToolTipService.SetToolTip(ShowFavoriteButton, favoriteLabel);
        AutomationProperties.SetName(ShowFavoriteButton, favoriteLabel);
        ToolTipService.SetToolTip(ShowWatchLaterButton, watchLaterLabel);
        AutomationProperties.SetName(ShowWatchLaterButton, watchLaterLabel);
        UpdateHeroRateButtonVisuals();
    }

    private void HeroRateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_show.Id <= 0 || !AppServices.IsAvailable) return;
        RatingFlyoutHelper.Show(HeroRateButton, _showRating, ApplyShowRating);
    }

    private void UpdateHeroRateButtonVisuals()
    {
        if (_showRating is int rating)
        {
            HeroRateGlyph.Glyph = "\uE735";
            HeroRateGlyph.Foreground = ThemeService.ResolveThemeBrush("FigmaStatusStorageGoldBrush")
                ?? ThemeService.ResolveThemeBrush("AccentTextFillColorPrimaryBrush");
            HeroRateText.Text = RatingFlyoutHelper.FormatFiveScaleCompact(rating);
            HeroRateButton.Style = (Style)Resources["TvDetailsSelectedButtonStyle"];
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
            HeroRateButton.Style = (Style)Resources["TvDetailsButtonStyle"];
            AutomationProperties.SetName(HeroRateButton, label);
            ToolTipService.SetToolTip(HeroRateButton, label);
        }
    }

    private void ApplyShowRating(int? rating)
    {
        if (_show.Id <= 0 || !AppServices.IsAvailable) return;
        _showRating = rating;
        AppServices.SetPersonalRating("SHOW", _show.Id, rating);
        UpdateHeroRateButtonVisuals();

        int? showTmdbId = ResolveShowTmdbId();
        if (showTmdbId is > 0 && AppServices.Trakt is { } trakt)
        {
            var auth = trakt.GetSyncState().AuthState;
            if (auth.IsConnected || auth.RequiresReconnect)
            {
                var ratedAt = DateTimeOffset.UtcNow;
                _ = Task.Run(async () =>
                {
                    try { await trakt.PushShowRatingAsync(showTmdbId.Value, rating, ratedAt).ConfigureAwait(false); }
                    catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[TVShowDetailsPage] PushShowRatingAsync failed: {ex.Message}"); }
                });
            }
        }
    }

    private void ApplyEpisodeRating(EpisodeDisplayRecord row, int? rating)
    {
        if (row.EpisodeId <= 0 || !AppServices.IsAvailable) return;
        row.UserRating = rating;
        AppServices.SetPersonalRating("EPISODE", row.EpisodeId, rating);

        int? showTmdbId = ResolveShowTmdbId();
        if (showTmdbId is > 0 && AppServices.Trakt is { } trakt)
        {
            var auth = trakt.GetSyncState().AuthState;
            if (auth.IsConnected || auth.RequiresReconnect)
            {
                var ratedAt = DateTimeOffset.UtcNow;
                _ = Task.Run(async () =>
                {
                    try { await trakt.PushEpisodeRatingAsync(showTmdbId.Value, row.SeasonNumber, row.EpisodeNumber, rating, ratedAt).ConfigureAwait(false); }
                    catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[TVShowDetailsPage] PushEpisodeRatingAsync failed: {ex.Message}"); }
                });
            }
        }
    }

    private void ShowFavoriteButton_Click(object sender, RoutedEventArgs e)
    {
        TBDMovies.UI.Helpers.MotionHelper.AnimatePulse(ShowFavoriteButton);
        ToggleShowPersonal(favorite: true);
    }

    private void ShowWatchLaterButton_Click(object sender, RoutedEventArgs e)
    {
        TBDMovies.UI.Helpers.MotionHelper.AnimatePulse(ShowWatchLaterButton);
        ToggleShowPersonal(favorite: false);
    }

    private void ToggleShowPersonal(bool favorite)
    {
        if (_show.Id <= 0) return;
        try
        {
            var current = AppServices.ShowPersonal.GetState(_show.Id);
            var saved = favorite
                ? AppServices.ShowPersonal.SetFavorite(_show.Id, !current.IsFavorite)
                : AppServices.ShowPersonal.SetWatchLater(_show.Id, !current.WatchLater);
            _showFavorite = saved.IsFavorite;
            _showWatchLater = saved.WatchLater;
            _showPersonalAvailable = true;
            UpdateShowPersonalVisuals();

            AppToastService.Show(LocalizationService.Text(favorite
                ? (_showFavorite ? "AddedToFavoritesToast" : "RemovedFromFavoritesToast")
                : (_showWatchLater ? "AddedToWatchlistToast" : "RemovedFromWatchlistToast")));

            int? showTmdbId = (int.TryParse(_show.ExternalId, out var parsedId) && parsedId > 0 ? (int?)parsedId : null) ?? AppServices.GetShowTmdbId(_show.Id);
            if (showTmdbId is > 0 && AppServices.Trakt is { } trakt)
            {
                var isFavorite = _showFavorite;
                var isWatchLater = _showWatchLater;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        if (favorite)
                        {
                            await trakt.PushShowFavoriteAsync(showTmdbId.Value, isFavorite).ConfigureAwait(false);
                        }
                        else
                        {
                            await trakt.PushShowWatchlistAsync(showTmdbId.Value, isWatchLater).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[TVShowDetailsPage] Trakt PushShowFavorite/Watchlist failed: {ex.Message}");
                    }
                });
            }
        }
        catch (Exception error)
        {
            _ = ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
    }

    /// <summary>
    /// Confirms off the UI thread which episode files sit on unreachable storage, probing each distinct
    /// root once. Present files on an offline drive stay PRESENT in the catalog, so the rows are rebuilt
    /// to show "storage unavailable" and to disable file-open actions (Mark Watched stays available). A
    /// stale result for a show the page has navigated away from is ignored.
    /// </summary>
    private void ProbeEpisodeStorageAvailability(TVShowRecord show)
    {
        var episodesWithFiles = show.Seasons
            .SelectMany(season => season.Episodes)
            .Where(episode => episode.HasLocalFile && !string.IsNullOrWhiteSpace(episode.FilePath))
            .ToArray();
        if (episodesWithFiles.Length == 0) return;

        var paths = episodesWithFiles
            .Select(episode => episode.FilePath!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var showId = show.Id;
        var request = _availabilityRequests.Begin();
        _ = Task.Run(() =>
        {
            IReadOnlySet<string> unavailable;
            try
            {
                unavailable = AppServices.UnavailableStoragePaths(paths, request.Token);
            }
            catch (OperationCanceledException) { return; }

            // Silent background verification of episode files on reachable storage
            var missingEpisodeIds = new List<int>();
            foreach (var ep in episodesWithFiles)
            {
                if (request.Token.IsCancellationRequested) return;
                var path = ep.FilePath!;
                if (unavailable.Contains(path)) continue; // Disconnected drive: keep present with storage-unavailable badge

                try
                {
                    if (!File.Exists(path))
                    {
                        missingEpisodeIds.Add(ep.Id);
                        var registeredFiles = SafeEpisodeFiles(ep.Id);
                        foreach (var rf in registeredFiles)
                        {
                            if (rf.CurrentPath == path || string.Equals(rf.CurrentPath, path, StringComparison.OrdinalIgnoreCase))
                            {
                                AppServices.MarkMediaFileMissing(rf.Id);
                            }
                        }
                    }
                }
                catch { }
            }

            if (unavailable.Count == 0 && missingEpisodeIds.Count == 0) return;

            DispatcherQueue.TryEnqueue(() =>
            {
                if (!request.IsCurrent || _show.Id != showId) return;

                // Update storage unavailable state in-place on existing display records
                if (_seasons.Count > 0)
                {
                    foreach (var s in _seasons)
                    {
                        foreach (var ep in s.Episodes)
                        {
                            var epRecord = FindEpisode(ep);
                            if (epRecord?.FilePath is { Length: > 0 } epPath && unavailable.Contains(epPath))
                            {
                                ep.StorageUnavailable = true;
                            }
                            if (missingEpisodeIds.Contains(ep.EpisodeId))
                            {
                                ep.IsFileMissing = true;
                            }
                        }
                    }
                }

                foreach (var epId in missingEpisodeIds)
                {
                    UpdateShowEpisodeMissing(epId);
                }
            });
        }, request.Token);
    }

    /// <summary>
    /// Enriches the already-rendered local hierarchy with provider-confirmed season/episode data, off the UI
    /// thread. The page stays fully usable while this runs, and it is never required for the page to open. A
    /// result is applied only while it is still the current request for the same show, so navigating away or
    /// reloading can never let a stale provider response update the wrong page. Provider slowness, offline
    /// state, timeout, or failure returns nothing and the local representation is kept.
    /// </summary>
    private void BeginSeasonEnrichment(int showId)
    {
        if (showId <= 0) return;
        var request = _enrichmentRequests.Begin();
        _ = Task.Run(async () =>
        {
            try
            {
                var enriched = await AppServices.Tv.GetShowDetailsEnrichedAsync(showId, request.Token);
                if (enriched is null || !request.IsCurrent) return;
                var record = AppServices.LocalizeShow(TvProjection.ToDetails(enriched));
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (request.IsCurrent && _show.Id == showId)
                    {
                        ApplyEnrichedShow(record);
                    }
                });
            }
            catch
            {
                // Keep the local representation: provider work must never disturb an open page.
            }
        });
    }

    /// <summary>
    /// Applies a provider-enriched hierarchy to the open page: the seasons/episodes, the on-disk progress
    /// figure, and the Play-next state are refreshed from it. Title, overview, matching state, and show-level
    /// identity are unchanged because enrichment reads the same show row. Enriched season artwork updates the
    /// hero poster when present. It never cancels in-flight user requests.
    /// </summary>
    private void ApplyEnrichedShow(TVShowRecord enriched)
    {
        _show = enriched;
        UpdateShowSummary();
        UpdateUpNextStripText();
        UpdateMetadataFooter();
        UpdateSeasonsUI(BuildSeasons(_show));
        ProbeEpisodeStorageAvailability(_show);
        PreloadSeasonPosters(enriched);
    }

    /// <summary>
    /// Builds the "Add to list" menu each time it opens, listing the user's custom lists only, each with a
    /// check for this show's current membership. The list id is kept on the item and never shown. Toggling
    /// adds or removes the show through the personal library by stable list id.
    /// </summary>
    private void AddToListFlyout_Opening(object sender, object e)
    {
        AddToListFlyout.Items.Clear();
        if (_show.Id <= 0) return;

        try
        {
            var lists = AppServices.Personal.ListCustomLists();
            var memberIds = AppServices.Personal.GetCustomListIdsForShow(_show.Id);
            if (lists.Count == 0)
            {
                AddToListFlyout.Items.Add(new MenuFlyoutItem { Text = LocalizationService.Text("NoCustomLists"), IsEnabled = false });
            }
            else
            {
                foreach (var list in lists)
                {
                    var item = new ToggleMenuFlyoutItem { Text = list.Name, IsChecked = memberIds.Contains(list.Id), Tag = list.Id };
                    item.Click += ToggleCustomListFromMenu;
                    AddToListFlyout.Items.Add(item);
                }
            }
        }
        catch (Exception)
        {
            AddToListFlyout.Items.Add(new MenuFlyoutItem { Text = LocalizationService.Text("NoCustomLists"), IsEnabled = false });
        }
    }

    private void ToggleCustomListFromMenu(object sender, RoutedEventArgs e)
    {
        if (_show.Id <= 0 || sender is not ToggleMenuFlyoutItem { Tag: int listId } menuItem) return;
        try
        {
            // Decide from stored membership, not the toggle's new visual state, so a stale menu is safe.
            var isMember = AppServices.Personal.GetCustomListIdsForShow(_show.Id).Contains(listId);
            if (isMember)
            {
                AppServices.Personal.RemoveShowFromCustomList(listId, _show.Id);
            }
            else
            {
                AppServices.Personal.AddShowToCustomList(listId, _show.Id);
            }

            AppToastService.Show(LocalizationService.Format(
                isMember ? "RemovedFromListToastFormat" : "AddedToListToastFormat",
                _show.Title,
                menuItem.Text));

            var tmdbId = AppServices.GetShowTmdbId(_show.Id);
            if (tmdbId is > 0 && AppServices.Trakt is { } trakt)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await trakt.PushCustomListItemAsync(listId, TraktMediaKind.Show, tmdbId.Value, !isMember).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[TVShowDetailsPage] Trakt PushCustomListItemAsync failed: {ex.Message}");
                    }
                });
            }
        }
        catch (Exception error)
        {
            _ = ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
    }

    private int? ResolveShowTmdbId()
    {
        if (_show.Id > 0 && AppServices.IsAvailable && AppServices.GetShowTmdbId(_show.Id) is int dbTmdb && dbTmdb > 0)
        {
            return dbTmdb;
        }

        return int.TryParse(_show.ExternalId, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : null;
    }

    private void UpdateExternalLinksVisibility()
    {
        OpenOnTmdbItem.Visibility = ResolveShowTmdbId() is > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OpenOnTmdbItem_Click(object sender, RoutedEventArgs e)
    {
        if (ResolveShowTmdbId() is int tmdbId)
        {
            _ = Windows.System.Launcher.LaunchUriAsync(new Uri($"https://www.themoviedb.org/tv/{tmdbId}"));
        }
    }

    private async void RemoveShowFromLibrary_Click(object sender, RoutedEventArgs e)
    {
        MoreButton.Flyout?.Hide();
        var showId = _show.Id;
        if (showId <= 0) return;
        var request = _actionRequests.Begin();
        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ThemeService.ElementTheme,
            FlowDirection = LocalizationService.FlowDirection,
            Title = LocalizationService.Text("RemoveFromLibrary"),
            Content = LocalizationService.Text("RemoveShowFromLibraryConfirm"),
            PrimaryButtonText = LocalizationService.Text("RemoveFromLibrary"),
            CloseButtonText = LocalizationService.Text("Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };

        try
        {
            if (await ContentDialogCoordinator.ShowAsync(confirm) != ContentDialogResult.Primary
                || !request.IsCurrent) return;
            RemoveShowFromLibraryItem.IsEnabled = false;
            var pathsToIgnore = AppServices.ListEpisodeMediaFilesByShow(showId)
                .Values
                .SelectMany(files => files)
                .Select(file => file.CurrentPath)
                .ToArray();
            await Task.Run(() => AppServices.Repair.RemoveShowFromLibrary(showId));
            AppSettingsStore.AddInboundIgnoredPathsIfUnderInbound(pathsToIgnore);
            AppToastService.Show(LocalizationService.Format("RemovedFromLibraryToastFormat", _show.Title));
            if (request.IsCurrent) BackRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception error)
        {
            if (request.IsCurrent)
                await ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
        finally
        {
            if (request.IsCurrent) RemoveShowFromLibraryItem.IsEnabled = true;
        }
    }

    private bool IsShowFullyWatched()
    {
        var episodes = _show.Seasons.SelectMany(s => s.Episodes).ToList();
        return episodes.Count > 0 && episodes.All(e => e.Watched);
    }

    private void UpdateMarkShowWatchedItem()
    {
        if (MarkShowWatchedItem is null) return;
        var allWatched = _show.Id > 0 && IsShowFullyWatched();
        MarkShowWatchedItem.Text = LocalizationService.Text(allWatched ? "MarkUnwatched" : "MarkWatched");
        MarkShowWatchedItem.IsEnabled = _show.Id > 0;
        if (MarkShowWatchedItem.Icon is FontIcon icon)
        {
            icon.Glyph = allWatched ? "\uE711" : "\uE73E";
        }
    }

    private void MarkShowWatchedItem_Click(object sender, RoutedEventArgs e)
    {
        if (_show.Id <= 0 || !AppServices.IsAvailable) return;
        try
        {
            var targetWatched = !IsShowFullyWatched();
            if (targetWatched)
            {
                AppServices.WatchHistory.RecordShowWatch(_show.Id);
            }
            else
            {
                foreach (var season in _show.Seasons)
                {
                    AppServices.WatchHistory.RemoveSeasonWatch(_show.Id, season.Number);
                }
            }
            RefreshEpisodeProgress();
            AppToastService.Show(LocalizationService.Format(
                targetWatched ? "MarkedWatchedToastFormat" : "MarkedUnwatchedToastFormat",
                _show.Title));

            var totalEpisodes = _seasons.Sum(s => s.Episodes.Count);
            int? showTmdbId = ResolveShowTmdbId();
            if (totalEpisodes > 0 && showTmdbId is > 0 && AppServices.Trakt is { } trakt)
            {
                var auth = trakt.GetSyncState().AuthState;
                if (auth.IsConnected || auth.RequiresReconnect)
                {
                    var watchedAt = DateTimeOffset.UtcNow;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await trakt.PushShowWatchedAsync(showTmdbId.Value, watchedAt, isWatched: targetWatched).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            System.Diagnostics.Debug.WriteLine($"[TVShowDetailsPage] Trakt show watch sync failed: {ex.Message}");
                        }
                    });
                }
            }
        }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine($"[TVShowDetailsPage] RecordShowWatch failed: {error.Message}");
        }
    }

    private static bool AreSeasonEpisodesWatched(SeasonDisplayRecord season)
    {
        var persisted = season.Episodes.Where(ep => ep.EpisodeId > 0).ToList();
        var target = persisted.Count > 0 ? persisted : season.Episodes.ToList();
        return target.Count > 0 && target.All(ep => ep.Watched);
    }

    private void UpdateMarkSeasonWatchedButton(SeasonDisplayRecord? season)
    {
        if (_show.Id <= 0 || season is null || season.Episodes.Count == 0)
        {
            MarkSeasonWatchedButton.Visibility = Visibility.Collapsed;
            return;
        }

        var allWatched = AreSeasonEpisodesWatched(season);
        MarkSeasonWatchedGlyph.Glyph = allWatched ? "\uE711" : "\uE73E";
        MarkSeasonWatchedText.Text = LocalizationService.Text(allWatched ? "MarkSeasonUnwatched" : "MarkSeasonWatched");
        MarkSeasonWatchedButton.Visibility = Visibility.Visible;
    }

    private async void MarkSeasonWatchedButton_Click(object sender, RoutedEventArgs e)
    {
        if (_show.Id <= 0 || !AppServices.IsAvailable) return;
        var activeSeason = _seasons.FirstOrDefault(s => s.Number == _activeSeasonNumber);
        if (activeSeason is null || activeSeason.Episodes.Count == 0) return;

        var allWatched = AreSeasonEpisodesWatched(activeSeason);
        var targetWatched = !allWatched;
        var seasonNumber = activeSeason.Number;
        var episodeNumbers = activeSeason.Episodes
            .Where(ep => ep.EpisodeId > 0 && ep.Watched != targetWatched)
            .Select(ep => ep.EpisodeNumber)
            .ToArray();

        try
        {
            if (targetWatched)
            {
                AppServices.WatchHistory.RecordSeasonWatch(_show.Id, seasonNumber);
            }
            else
            {
                AppServices.WatchHistory.RemoveSeasonWatch(_show.Id, seasonNumber);
            }

            RefreshEpisodeProgress();
            AppToastService.Show(LocalizationService.Format(
                targetWatched ? "MarkedWatchedToastFormat" : "MarkedUnwatchedToastFormat",
                $"{_show.Title} — {activeSeason.Title}"));

            int? showTmdbId = ResolveShowTmdbId();
            if (showTmdbId is > 0 && episodeNumbers.Length > 0 && AppServices.Trakt is { } trakt && trakt.GetSyncState().AuthState.IsConnected)
            {
                var watchedAt = DateTimeOffset.UtcNow;
                _ = Task.Run(async () =>
                {
                    foreach (var epNum in episodeNumbers)
                    {
                        try
                        {
                            await trakt.PushEpisodeWatchedAsync(showTmdbId.Value, seasonNumber, epNum, watchedAt, targetWatched).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            System.Diagnostics.Debug.WriteLine($"[TVShowDetailsPage] Trakt season watch sync failed for S{seasonNumber:D2}E{epNum:D2}: {ex.Message}");
                        }
                    }
                });
            }
        }
        catch (Exception error)
        {
            await ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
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
        if (_show.Year > 0)
        {
            YearRequested?.Invoke(this, _show.Year);
        }
    }

    public void TriggerPlayFromShortcut()
    {
        if (PlayNextButton.IsEnabled && PlayNextButton.Visibility == Visibility.Visible)
        {
            PlayNextButton_Click(PlayNextButton, new RoutedEventArgs());
        }
        else if (HeroRelinkNextButton.IsEnabled && HeroRelinkNextButton.Visibility == Visibility.Visible)
        {
            HeroRelinkNextButton_Click(HeroRelinkNextButton, new RoutedEventArgs());
        }
    }

    private async void HeroRelinkNextButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_nextMissingEpisode.Episode is not null)
            {
                await RelinkEpisodeAsync(_nextMissingEpisode.Episode.Id);
                return;
            }

            if (_show.NextPlayableEpisode is { } selection)
            {
                await PlayEpisodeAsync(selection.Episode);
            }
        }
        catch (Exception error)
        {
            SecurityDiagnostics.Record("HeroRelinkNextEpisode", error, AppServices.DataFolder);
            _ = ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
    }

    /// <summary>Plays the first episode of the show that has a file on disk, or relinks if missing.</summary>
    private async void PlayNextButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_nextMissingEpisode.Episode is not null)
            {
                await RelinkEpisodeAsync(_nextMissingEpisode.Episode.Id);
                return;
            }

            if (_show.NextPlayableEpisode is { } selection)
            {
                await PlayEpisodeAsync(selection.Episode);
            }
        }
        catch (Exception error)
        {
            SecurityDiagnostics.Record("PlayNextEpisode", error, AppServices.DataFolder);
            _ = ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
    }

    private void EpisodeRowGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not Grid grid || grid.Children.Count < 3) return;
        if (grid.Children[0] is not Button thumbButton ||
            grid.Children[1] is not FrameworkElement infoPanel ||
            grid.Children[2] is not FrameworkElement actionsPanel)
        {
            return;
        }

        bool isCompactRow = e.NewSize.Width < 640;
        int targetActionsRow = isCompactRow ? 1 : 0;
        if (Grid.GetRow(actionsPanel) == targetActionsRow) return;

        if (thumbButton.Content is Border thumbBorder)
        {
            thumbBorder.Width = isCompactRow ? 128 : 192;
            thumbBorder.Height = isCompactRow ? 72 : 108;
        }

        if (isCompactRow)
        {
            Grid.SetColumnSpan(infoPanel, 2);
            Grid.SetRow(actionsPanel, 1);
            Grid.SetColumn(actionsPanel, 0);
            Grid.SetColumnSpan(actionsPanel, 3);
        }
        else
        {
            Grid.SetColumnSpan(infoPanel, 1);
            Grid.SetRow(actionsPanel, 0);
            Grid.SetColumn(actionsPanel, 2);
            Grid.SetColumnSpan(actionsPanel, 1);
        }
    }

    private async void EpisodePlay_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is Button { Tag: EpisodeDisplayRecord row })
            {
                if (row.IsMissing)
                {
                    await RelinkEpisodeAsync(row);
                    return;
                }
                if (!row.CanOpenFile) return;
                await PlayEpisodeAsync(FindEpisode(row), row);
            }
        }
        catch (Exception error)
        {
            SecurityDiagnostics.Record("EpisodePlay", error, AppServices.DataFolder);
            _ = ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
    }

    private async Task RelinkEpisodeAsync(EpisodeDisplayRecord row)
    {
        var episode = FindEpisode(row);
        if (episode is null) return;
        await RelinkEpisodeAsync(episode.Id);
    }

    private async Task RelinkEpisodeAsync(int episodeId)
    {
        var showId = _show.Id;
        if (showId <= 0 || episodeId <= 0) return;

        var files = SafeEpisodeFiles(episodeId);
        var missingFile = files.FirstOrDefault(f => f.Status == MediaFileStatus.Missing);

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
            if (picked is null || !request.IsCurrent || _show.Id != showId) return;

            var candidatePath = picked.Path;
            if (missingFile is null)
            {
                var fileLength = await Task.Run(() => new FileInfo(candidatePath).Length);
                if (!request.IsCurrent || _show.Id != showId) return;

                var episodeLabel = FormatEpisodeRelinkDisplayName(episodeId);
                var linkMessage = LocalizationService.Format(
                    "RelinkConfirmMessage",
                    episodeLabel,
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
                if (linkDialogResult != ContentDialogResult.Primary || !request.IsCurrent || _show.Id != showId)
                {
                    return;
                }

                await Task.Run(() =>
                {
                    // The no-file decision came from a snapshot taken before the picker/dialog;
                    // re-check so a file linked meanwhile is not duplicated/orphaned.
                    if (AppServices.Tv.ListEpisodeFiles(episodeId).Count > 0)
                    {
                        throw new TBDMovies.Application.Services.RelinkValidationException(
                            TBDMovies.Application.Services.RelinkFailureKind.AlreadyLinked,
                            "Episode already has a linked media file.",
                            owningTitle: episodeLabel);
                    }

                    AppServices.Reconciliation.LinkFileToEpisode(
                        showId,
                        episodeId,
                        candidatePath,
                        () => request.Token.IsCancellationRequested);
                });

                if (!request.IsCurrent || _show.Id != showId) return;

                LoadShow(showId);
                ShowStatusInfoBar(LocalizationService.Text("RelinkSuccess"));
                return;
            }

            var (candidateSizeBytes, prepared) = await Task.Run(() =>
            {
                var size = new FileInfo(candidatePath).Length;
                var preview = AppServices.Reconciliation.PrepareMediaRelink(
                    missingFile.Id,
                    candidatePath,
                    () => request.Token.IsCancellationRequested);
                return (size, preview);
            });
            pendingPreviewId = prepared.PreviewId;

            if (!request.IsCurrent || _show.Id != showId) return;

            var message = LocalizationService.Format(
                "RelinkConfirmMessage",
                missingFile.CurrentPath,
                candidatePath,
                candidateSizeBytes);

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
            if (dialogResult != ContentDialogResult.Primary || !request.IsCurrent || _show.Id != showId)
            {
                return;
            }

            await Task.Run(() => AppServices.Reconciliation.ConfirmMediaRelink(
                prepared.PreviewId,
                () => request.Token.IsCancellationRequested));
            pendingPreviewId = null;

            if (!request.IsCurrent || _show.Id != showId) return;

            LoadShow(showId);

            ShowStatusInfoBar(LocalizationService.Text("RelinkSuccess"));
        }
        catch (OperationCanceledException) { }
        catch (TBDMovies.Application.Services.RelinkValidationException ex)
        {
            if (request.IsCurrent && _show.Id == showId)
            {
                await ShowMessageAsync(
                    LocalizationService.Text("Failed"),
                    FormatRelinkValidationError(ex));
            }
        }
        catch (Exception)
        {
            if (request.IsCurrent && _show.Id == showId)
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

    private string FormatEpisodeRelinkDisplayName(int episodeId)
    {
        foreach (var season in _show.Seasons)
        {
            var episode = season.Episodes.FirstOrDefault(e => e.Id == episodeId);
            if (episode is not null)
            {
                var code = string.Create(CultureInfo.InvariantCulture, $"S{season.Number:D2}E{episode.Number:D2}");
                return string.IsNullOrWhiteSpace(episode.Title)
                    ? $"{_show.Title} {code}"
                    : $"{_show.Title} {code} — {episode.Title}";
            }
        }

        return _show.Title;
    }

    private static string FormatRelinkValidationError(TBDMovies.Application.Services.RelinkValidationException ex) => ex.Kind switch
    {
        TBDMovies.Application.Services.RelinkFailureKind.AlreadyLinked when !string.IsNullOrWhiteSpace(ex.OwningTitle) =>
            LocalizationService.Format("RelinkAlreadyLinkedFormat", ex.OwningTitle),
        TBDMovies.Application.Services.RelinkFailureKind.SizeMismatch when ex.ExpectedSize is long expected && ex.ActualSize is long actual =>
            LocalizationService.Format(
                "RelinkSizeMismatchFormat",
                LocalizationService.Digits(TBDMovies.Application.Services.StorageAnalysisService.FormatBytes(expected)),
                LocalizationService.Digits(TBDMovies.Application.Services.StorageAnalysisService.FormatBytes(actual))),
        TBDMovies.Application.Services.RelinkFailureKind.FileInaccessible =>
            LocalizationService.Text("RelinkInaccessibleHelp"),
        _ => LocalizationService.Text("RelinkFailedHelp"),
    };

    private void UpdateSeasonsUI(IReadOnlyList<SeasonDisplayRecord> seasons)
    {
        _seasons = seasons;
        if (seasons.Count == 0)
        {
            _activeSeasonNumber = 0;
            _activeSeasonFilter = TvSeasonEpisodeFilter.All;
            SeasonFilterPillBar.Visibility = Visibility.Collapsed;
            SeasonsSection.Visibility = Visibility.Collapsed;
            MarkSeasonWatchedButton.Visibility = Visibility.Collapsed;
            DownloadSeasonSubtitlesButton.Visibility = Visibility.Collapsed;
            EpisodesRepeater.ItemsSource = null;
            CurrentSeasonMetaText.Text = string.Empty;
            UpdateMissingEpisodeGapsBanner(null);
            _seasonTabs = [];
            UpdateSeasonsHeadingAndTabsVisibility();
            return;
        }

        SeasonsSection.Visibility = Visibility.Visible;
        _seasonTabs = [];

        // Requirement 4: Remember selected season in session dictionary.
        // Default to saved season for that showId (or Season 1 / lowest season if none saved).
        int targetSeasonNumber = -1;
        if (_show.Id > 0 && _selectedSeasonByShowId.TryGetValue(_show.Id, out var saved) && seasons.Any(s => s.Number == saved))
        {
            targetSeasonNumber = saved;
        }
        else if (seasons.Any(s => s.Number == 1))
        {
            targetSeasonNumber = 1;
        }
        else
        {
            targetSeasonNumber = seasons[0].Number;
        }

        SelectSeason(targetSeasonNumber, animate: false);
        PopulateEpisodesSubtitlesAsync(seasons);
    }

    private void PopulateEpisodesSubtitlesAsync(IReadOnlyList<SeasonDisplayRecord> seasons)
    {
        var request = _subtitleRequests.Begin();
        var currentShowId = _show.Id;

        var episodesToScan = seasons
            .SelectMany(s => s.Episodes)
            .Where(e => e.HasLocalFile && !string.IsNullOrWhiteSpace(e.FilePath))
            .ToList();

        if (episodesToScan.Count == 0) return;

        _ = Task.Run(() =>
        {
            foreach (var ep in episodesToScan)
            {
                if (request.Token.IsCancellationRequested) return;

                try
                {
                    if (ep.FilePath is not null)
                    {
                        var subs = AppServices.Subtitles.DetectSubtitles(ep.FilePath, ep.SeasonNumber, ep.EpisodeNumber);
                        if (subs.Count > 0)
                        {
                            DispatcherQueue.TryEnqueue(() =>
                            {
                                if (!request.IsCurrent || _show.Id != currentShowId) return;
                                ep.Subtitles = subs;
                            });
                        }
                    }
                }
                catch
                {
                    // Subtitle detection is purely additive; failures must never block details
                }
            }
        });
    }

    private async Task DownloadEpisodeSubtitlesAsync(EpisodeDisplayRecord ep)
    {
        if (string.IsNullOrWhiteSpace(ep.FilePath))
        {
            return;
        }

        var epTitle = $"{_show.CanonicalTitle ?? _show.Title} - S{ep.SeasonNumber:D2}E{ep.EpisodeNumber:D2}";
        var success = await SubtitleDialog.ShowAsync(
            parent: this,
            title: epTitle,
            targetMediaFilePath: ep.FilePath,
            externalId: _show.ExternalId,
            mediaType: "tv",
            season: ep.SeasonNumber,
            episode: ep.EpisodeNumber);

        if (success)
        {
            var subs = await Task.Run(() => AppServices.Subtitles.DetectSubtitles(ep.FilePath, ep.SeasonNumber, ep.EpisodeNumber));
            ep.Subtitles = subs;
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
            if (request.IsCurrent)
            {
                _ = ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
            }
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

            var matchingEpisode = _seasons
                .SelectMany(s => s.Episodes)
                .FirstOrDefault(ep => ep.Subtitles.Any(s => string.Equals(s.FilePath, pathToDelete, StringComparison.OrdinalIgnoreCase)));

            if (matchingEpisode is not null && !string.IsNullOrWhiteSpace(matchingEpisode.FilePath))
            {
                var updatedSubs = await Task.Run(() =>
                    AppServices.Subtitles.DetectSubtitles(matchingEpisode.FilePath, matchingEpisode.SeasonNumber, matchingEpisode.EpisodeNumber));
                matchingEpisode.Subtitles = updatedSubs;
            }
            else
            {
                PopulateEpisodesSubtitlesAsync(_seasons);
            }
        }
        catch (Exception error)
        {
            _ = ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
    }

    private async void DownloadSeasonSubtitlesButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBatchDownloadingSubtitles)
        {
            _batchSubtitleRequests.Cancel();
            _isBatchDownloadingSubtitles = false;
            DownloadSeasonSubtitlesText.Text = LocalizationService.Text("DownloadSeasonSubtitles");
            return;
        }

        if (!AppSettingsStore.IsSubDlConfigured())
        {
            AppToastService.Show(LocalizationService.Text("SubDlKeyRequired"), InfoBarSeverity.Warning);
            return;
        }

        var activeSeason = _seasons.FirstOrDefault(s => s.Number == _activeSeasonNumber);
        if (activeSeason is null)
        {
            return;
        }

        var localEpisodes = activeSeason.Episodes
            .Where(ep => ep.HasLocalFile && !ep.StorageUnavailable && !ep.IsFileMissing && !string.IsNullOrWhiteSpace(ep.FilePath))
            .ToArray();
        if (localEpisodes.Length == 0)
        {
            return;
        }

        var preferredLang = AppServices.IsAvailable
            ? AppServices.Settings.CurrentPreferredSubtitleLanguage()
            : "ar,en";

        var request = _batchSubtitleRequests.Begin();
        _isBatchDownloadingSubtitles = true;
        DownloadSeasonSubtitlesText.Text = LocalizationService.Format("CancelSeasonSubtitles", 0, localEpisodes.Length);
        var showId = _show.Id;
        var showExternalId = _show.ExternalId;
        var showTitle = _show.CanonicalTitle ?? _show.Title;

        try
        {
            var missing = await Task.Run(() =>
            {
                var list = new List<EpisodeDisplayRecord>();
                foreach (var ep in localEpisodes)
                {
                    request.Token.ThrowIfCancellationRequested();
                    var detected = AppServices.Subtitles.DetectSubtitles(ep.FilePath!, ep.SeasonNumber, ep.EpisodeNumber);
                    var hasPreferred = preferredLang switch
                    {
                        "ar" => detected.Any(s => string.Equals(s.LanguageCode, "AR", StringComparison.OrdinalIgnoreCase)),
                        "en" => detected.Any(s => string.Equals(s.LanguageCode, "EN", StringComparison.OrdinalIgnoreCase)),
                        _ => detected.Any(s =>
                            string.Equals(s.LanguageCode, "AR", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(s.LanguageCode, "EN", StringComparison.OrdinalIgnoreCase))
                    };
                    if (!hasPreferred)
                    {
                        list.Add(ep);
                    }
                }
                return list;
            }, request.Token);

            if (!request.IsCurrent || _show.Id != showId)
            {
                return;
            }

            if (missing.Count == 0)
            {
                AppToastService.Show(LocalizationService.Text("SeasonSubtitlesNoMissing"), InfoBarSeverity.Informational);
                return;
            }

            string? queryId = null;
            var rawExternalId = showExternalId?.Trim();
            var isLocalPlaceholder = string.IsNullOrWhiteSpace(rawExternalId) ||
                                     rawExternalId.StartsWith("local:", StringComparison.OrdinalIgnoreCase);

            if (!isLocalPlaceholder && rawExternalId is not null)
            {
                if (rawExternalId.StartsWith("tt", StringComparison.OrdinalIgnoreCase))
                {
                    queryId = rawExternalId;
                }
                else if (AppServices.TmdbClient.IsConfigured)
                {
                    try
                    {
                        queryId = await AppServices.TmdbClient.GetImdbIdAsync(
                            "tv", rawExternalId, season: null, episode: null, request.Token);
                    }
                    catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        // GetImdbIdAsync now surfaces auth/network failures instead of
                        // returning null; fall back to the TMDB id / title below.
                        queryId = null;
                    }
                }
            }

            queryId ??= (!isLocalPlaceholder ? rawExternalId : null) ?? showTitle;

            var downloaded = 0;
            for (var i = 0; i < missing.Count; i++)
            {
                if (!request.IsCurrent || request.Token.IsCancellationRequested || _show.Id != showId)
                {
                    break;
                }

                var ep = missing[i];
                DownloadSeasonSubtitlesText.Text = LocalizationService.Format("CancelSeasonSubtitles", i + 1, missing.Count);

                try
                {
                    var candidates = await AppServices.SubtitleClient.SearchAsync(
                        queryId, "tv", ep.SeasonNumber, ep.EpisodeNumber, preferredLang, request.Token);
                    var best = candidates?
                        .OrderBy(c => preferredLang == "en"
                            ? (string.Equals(c.LanguageCode, "en", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                            : (string.Equals(c.LanguageCode, "ar", StringComparison.OrdinalIgnoreCase) ? 0 : string.Equals(c.LanguageCode, "en", StringComparison.OrdinalIgnoreCase) ? 1 : 2))
                        .FirstOrDefault();
                    if (best is null || string.IsNullOrWhiteSpace(best.DownloadUrl))
                    {
                        continue;
                    }

                    var archiveBytes = await AppServices.SubtitleClient.DownloadArchiveAsync(best.DownloadUrl, request.Token);
                    await AppServices.SubtitleDownloader.SaveSubtitleAsync(archiveBytes, ep.FilePath!, best.LanguageCode, request.Token);
                    downloaded++;

                    var updatedSubs = await Task.Run(
                        () => AppServices.Subtitles.DetectSubtitles(ep.FilePath!, ep.SeasonNumber, ep.EpisodeNumber),
                        request.Token);
                    if (request.IsCurrent && _show.Id == showId)
                    {
                        ep.Subtitles = updatedSubs;
                    }
                }
                catch (OperationCanceledException) when (request.Token.IsCancellationRequested)
                {
                    throw;
                }
                catch (TBDMovies.Application.Subtitles.SubtitleServiceException ex) when (
                    ex.Kind is TBDMovies.Application.Subtitles.SubtitleFailureKind.Authentication
                        or TBDMovies.Application.Subtitles.SubtitleFailureKind.NotConfigured
                        or TBDMovies.Application.Subtitles.SubtitleFailureKind.RateLimited)
                {
                    if (request.IsCurrent)
                    {
                        await ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(ex));
                    }
                    return;
                }
                catch
                {
                    // Continue with remaining episodes if a single episode search/download fails.
                }
            }

            if (request.IsCurrent && !request.Token.IsCancellationRequested && _show.Id == showId)
            {
                if (downloaded == 0)
                {
                    AppToastService.Show(LocalizationService.Text("SeasonSubtitlesNoneFound"), InfoBarSeverity.Warning);
                }
                else
                {
                    AppToastService.Show(LocalizationService.Format("SeasonSubtitlesSummary", downloaded, missing.Count), InfoBarSeverity.Success);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled by user or navigation away.
        }
        catch (Exception error)
        {
            if (request.IsCurrent)
            {
                await ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
            }
        }
        finally
        {
            if (request.IsCurrent)
            {
                _isBatchDownloadingSubtitles = false;
                DownloadSeasonSubtitlesText.Text = LocalizationService.Text("DownloadSeasonSubtitles");
            }
        }
    }

    private void SelectSeason(int seasonNumber, bool animate = true)
    {
        var target = _seasons.FirstOrDefault(s => s.Number == seasonNumber) ?? _seasons.FirstOrDefault();
        if (target is null) return;

        var previousSeasonNumber = _activeSeasonNumber;
        var seasonChanged = _activeSeasonNumber != target.Number;
        _activeSeasonNumber = target.Number;
        if (seasonChanged)
        {
            _activeSeasonFilter = TvSeasonEpisodeFilter.All;
            if (animate && previousSeasonNumber >= 0)
            {
                var rawDir = target.Number >= previousSeasonNumber ? 1 : -1;
                var dir = LocalizationService.FlowDirection == FlowDirection.RightToLeft ? -rawDir : rawDir;
                TBDMovies.UI.Helpers.MotionHelper.AnimateDirectionalSlideIn(EpisodesRepeater, dir);
            }
        }

        if (_show.Id > 0)
        {
            _selectedSeasonByShowId[_show.Id] = target.Number;
        }

        if (_seasonTabs.Count == _seasons.Count && _seasonTabs.All(t => _seasons.Any(s => s.Number == t.SeasonNumber)))
        {
            foreach (var tab in _seasonTabs)
            {
                tab.IsSelected = (tab.SeasonNumber == target.Number);
            }
        }
        else
        {
            var tabs = _seasons.Select(s => new SeasonTabItem(
                s.Number,
                s.Title,
                s.Meta,
                isSelected: s.Number == target.Number,
                season: s)).ToList();

            _seasonTabs = tabs;
            SeasonTabsRepeater.ItemsSource = _seasonTabs.ToArray();
        }

        UpdateSeasonsHeadingAndTabsVisibility();

        ApplySeasonFilter(target);
        CurrentSeasonMetaText.Text = target.Meta;
        UpdateMarkSeasonWatchedButton(target);
        UpdateMissingEpisodeGapsBanner(target);
        DownloadSeasonSubtitlesButton.Visibility = _isBatchDownloadingSubtitles ||
            target.Episodes.Any(e => e.HasLocalFile && !e.StorageUnavailable && !e.IsFileMissing && !string.IsNullOrWhiteSpace(e.FilePath))
            ? Visibility.Visible
            : Visibility.Collapsed;
        UpdatePosterVisualsCore(target.PosterReference);
        PreloadSeasonEpisodeStills(target);

        int targetIndex = -1;
        for (int i = 0; i < _seasons.Count; i++)
        {
            if (_seasons[i].Number == target.Number)
            {
                targetIndex = i;
                break;
            }
        }
        if (_seasonTabs.Count > 1 && targetIndex >= 0)
        {
            BringSeasonTabIntoView(targetIndex);
        }

        if (animate && seasonChanged)
        {
            PlaySeasonTransition();
        }
    }

    private void UpdateSeasonsHeadingAndTabsVisibility()
    {
        SeasonTabsScrollViewer.Visibility = _seasonTabs.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        SeasonsTitleText.Text = LocalizationService.Text(_seasonTabs.Count == 1 ? "EpisodesHeading" : "Seasons");
    }

    private void ApplySeasonFilter(SeasonDisplayRecord? season)
    {
        if (season is null || season.Episodes.Count == 0)
        {
            _activeSeasonFilter = TvSeasonEpisodeFilter.All;
            SeasonFilterPillBar.Visibility = Visibility.Collapsed;
            EpisodesRepeater.ItemsSource = Array.Empty<EpisodeDisplayRecord>();
            return;
        }

        var summary = TvSeasonFilterHelper.AnalyzeSeason(
            season.Episodes,
            static ep => ep.Watched,
            static ep => ep.IsMissing || !ep.HasLocalFile);

        if (!summary.HasMixedStates)
        {
            _activeSeasonFilter = TvSeasonEpisodeFilter.All;
            SeasonFilterPillBar.Visibility = Visibility.Collapsed;
        }
        else
        {
            if (_activeSeasonFilter == TvSeasonEpisodeFilter.Unwatched && summary.UnwatchedCount == 0)
            {
                _activeSeasonFilter = TvSeasonEpisodeFilter.All;
            }
            else if (_activeSeasonFilter == TvSeasonEpisodeFilter.Missing && summary.MissingCount == 0)
            {
                _activeSeasonFilter = TvSeasonEpisodeFilter.All;
            }

            var allLabel = LocalizationService.Text("SeasonFilterAll");
            var unwatchedLabel = LocalizationService.Text("SeasonFilterUnwatched");
            var missingLabel = LocalizationService.Text("SeasonFilterMissing");

            SeasonFilterAllButton.Content = allLabel;
            SeasonFilterUnwatchedButton.Content = unwatchedLabel;
            SeasonFilterMissingButton.Content = missingLabel;

            AutomationProperties.SetName(SeasonFilterAllButton, allLabel);
            AutomationProperties.SetName(SeasonFilterUnwatchedButton, unwatchedLabel);
            AutomationProperties.SetName(SeasonFilterMissingButton, missingLabel);

            SeasonFilterAllButton.IsEnabled = true;
            SeasonFilterUnwatchedButton.IsEnabled = summary.UnwatchedCount > 0;
            SeasonFilterMissingButton.IsEnabled = summary.MissingCount > 0;

            UpdateSeasonFilterPillStyles();
            SeasonFilterPillBar.Visibility = Visibility.Visible;
        }

        var filtered = TvSeasonFilterHelper.FilterEpisodes(
            season.Episodes,
            _activeSeasonFilter,
            static ep => ep.Watched,
            static ep => ep.IsMissing || !ep.HasLocalFile);

        EpisodesRepeater.ItemsSource = filtered.ToArray();
    }

    private void UpdateSeasonFilterPillStyles()
    {
        var selectedStyle = (Style)Resources["TvDetailsSelectedButtonStyle"];
        var normalStyle = (Style)Resources["TvDetailsButtonStyle"];

        SeasonFilterAllButton.Style = _activeSeasonFilter == TvSeasonEpisodeFilter.All ? selectedStyle : normalStyle;
        SeasonFilterUnwatchedButton.Style = _activeSeasonFilter == TvSeasonEpisodeFilter.Unwatched ? selectedStyle : normalStyle;
        SeasonFilterMissingButton.Style = _activeSeasonFilter == TvSeasonEpisodeFilter.Missing ? selectedStyle : normalStyle;
    }

    private void SeasonFilterAllButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeSeasonFilter == TvSeasonEpisodeFilter.All) return;
        _activeSeasonFilter = TvSeasonEpisodeFilter.All;
        ApplySeasonFilter(_seasons.FirstOrDefault(s => s.Number == _activeSeasonNumber));
    }

    private void SeasonFilterUnwatchedButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeSeasonFilter == TvSeasonEpisodeFilter.Unwatched) return;
        _activeSeasonFilter = TvSeasonEpisodeFilter.Unwatched;
        ApplySeasonFilter(_seasons.FirstOrDefault(s => s.Number == _activeSeasonNumber));
    }

    private void SeasonFilterMissingButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeSeasonFilter == TvSeasonEpisodeFilter.Missing) return;
        _activeSeasonFilter = TvSeasonEpisodeFilter.Missing;
        ApplySeasonFilter(_seasons.FirstOrDefault(s => s.Number == _activeSeasonNumber));
    }

    /// <summary>
    /// Smooth micro-transition (120ms fade-in and subtle slide) when switching seasons.
    /// Resets transforms cleanly on cancellation and respects Windows accessibility animations setting.
    /// </summary>
    private void PlaySeasonTransition()
    {
        // Cancel any in-flight transition and reset previous state cleanly
        if (_activeSeasonTransitionStoryboard is not null)
        {
            _activeSeasonTransitionStoryboard.Stop();
            _activeSeasonTransitionStoryboard = null;
            EpisodesRepeater.Opacity = 1.0;
            if (EpisodesRepeater.RenderTransform is TranslateTransform prevTt)
            {
                prevTt.Y = 0;
            }
        }

        // Set up TranslateTransform if not present
        TranslateTransform translateTransform;
        if (EpisodesRepeater.RenderTransform is TranslateTransform existing)
        {
            translateTransform = existing;
        }
        else
        {
            translateTransform = new TranslateTransform();
            EpisodesRepeater.RenderTransform = translateTransform;
        }

        // Fast-path: If user disabled animations in Windows settings, apply immediate snap
        if (!_uiSettings.AnimationsEnabled)
        {
            EpisodesRepeater.Opacity = 1.0;
            translateTransform.Y = 0;
            return;
        }

        EpisodesRepeater.Opacity = 0.0;
        translateTransform.Y = 15.0;

        var duration = TimeSpan.FromMilliseconds(150);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var opacityAnim = new DoubleAnimation
        {
            From = 0.0,
            To = 1.0,
            Duration = duration,
            EasingFunction = ease
        };
        Storyboard.SetTarget(opacityAnim, EpisodesRepeater);
        Storyboard.SetTargetProperty(opacityAnim, "Opacity");

        var slideAnim = new DoubleAnimation
        {
            From = 15.0,
            To = 0.0,
            Duration = duration,
            EasingFunction = ease
        };
        Storyboard.SetTarget(slideAnim, translateTransform);
        Storyboard.SetTargetProperty(slideAnim, "Y");

        var storyboard = new Storyboard();
        storyboard.Children.Add(opacityAnim);
        storyboard.Children.Add(slideAnim);

        storyboard.Completed += (_, _) =>
        {
            EpisodesRepeater.Opacity = 1.0;
            translateTransform.Y = 0;
            if (ReferenceEquals(_activeSeasonTransitionStoryboard, storyboard))
            {
                _activeSeasonTransitionStoryboard = null;
            }
        };

        _activeSeasonTransitionStoryboard = storyboard;
        storyboard.Begin();
    }

    private void SeasonTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SeasonTabItem tab })
        {
            SelectSeason(tab.SeasonNumber, animate: true);
        }
    }

    private void SeasonTabs_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled) return;

        if (e.Key != Windows.System.VirtualKey.Right && e.Key != Windows.System.VirtualKey.Left)
        {
            return;
        }

        if (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Menu).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down) ||
            Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down) ||
            Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
        {
            return;
        }

        if (HandleSeasonArrowNavigation(e.Key))
        {
            e.Handled = true;
        }
    }

    private void Page_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled) return;

        if (e.Key != Windows.System.VirtualKey.Right && e.Key != Windows.System.VirtualKey.Left)
        {
            return;
        }

        if (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Menu).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down) ||
            Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down) ||
            Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
        {
            return;
        }

        if (ShowTitleEditBox.Visibility == Visibility.Visible)
        {
            return;
        }

        var focused = FocusManager.GetFocusedElement(this.XamlRoot);
        if (focused is TextBox or RichEditBox or AutoSuggestBox or PasswordBox)
        {
            return;
        }

        if (focused is DependencyObject depObj && (IsDescendantOf(depObj, HeroGrid) || focused is MenuFlyoutItem or MenuFlyoutSubItem))
        {
            return;
        }

        if (HandleSeasonArrowNavigation(e.Key))
        {
            e.Handled = true;
        }
    }

    private bool HandleSeasonArrowNavigation(Windows.System.VirtualKey key)
    {
        if (_seasons.Count <= 1) return false;

        int currentIndex = -1;
        for (int i = 0; i < _seasons.Count; i++)
        {
            if (_seasons[i].Number == _activeSeasonNumber)
            {
                currentIndex = i;
                break;
            }
        }

        if (currentIndex < 0) currentIndex = 0;

        bool isRtl = LocalizationService.FlowDirection == FlowDirection.RightToLeft;
        int delta = key switch
        {
            Windows.System.VirtualKey.Right => isRtl ? -1 : 1,
            Windows.System.VirtualKey.Left => isRtl ? 1 : -1,
            _ => 0
        };
        int newIndex = Math.Clamp(currentIndex + delta, 0, _seasons.Count - 1);

        if (newIndex != currentIndex)
        {
            SelectSeason(_seasons[newIndex].Number, animate: true);
            BringSeasonTabIntoView(newIndex);
            FocusSeasonTab(newIndex);
        }

        return true;
    }

    private void BringSeasonTabIntoView(int index)
    {
        if (index < 0 || index >= _seasons.Count) return;
        try
        {
            var element = SeasonTabsRepeater.GetOrCreateElement(index);
            element?.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = true });
        }
        catch
        {
            try
            {
                SeasonTabsRepeater.GetOrCreateElement(index)?.StartBringIntoView();
            }
            catch { }
        }
    }

    private void FocusSeasonTab(int index)
    {
        if (index < 0 || index >= _seasons.Count) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                var element = SeasonTabsRepeater.GetOrCreateElement(index);
                if (element is Button singleButton)
                {
                    singleButton.Focus(FocusState.Programmatic);
                }
                else if (element is Panel panel)
                {
                    Button? fallback = null;
                    foreach (var child in panel.Children)
                    {
                        if (child is Button button)
                        {
                            fallback ??= button;
                            if (button.Visibility == Visibility.Visible)
                            {
                                button.Focus(FocusState.Programmatic);
                                return;
                            }
                        }
                    }

                    fallback?.Focus(FocusState.Programmatic);
                }
            }
            catch { }
        });
    }

    private static bool IsDescendantOf(DependencyObject? element, DependencyObject? parent)
    {
        if (element is null || parent is null) return false;
        var current = element;
        while (current != null)
        {
            if (ReferenceEquals(current, parent)) return true;
            try
            {
                current = VisualTreeHelper.GetParent(current);
            }
            catch
            {
                break;
            }
        }
        return false;
    }

    private async void EpisodeMarkWatched_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: EpisodeDisplayRecord row }) return;
        var episode = FindEpisode(row);
        if (episode is null || !row.CanMarkWatched || episode.Id <= 0) return;
        try
        {
            var season = _show.Seasons.FirstOrDefault(s => s.Episodes.Any(ep => ep.Id == episode.Id));
            int? showTmdbId = ResolveShowTmdbId();

            if (row.Watched)
            {
                AppServices.WatchHistory.RemoveEpisodeWatch(episode.Id);
                row.Watched = false;
                UpdateShowEpisodeWatched(episode.Id, isWatched: false);
                AppToastService.Show(LocalizationService.Format(
                    "MarkedUnwatchedToastFormat",
                    $"{_show.Title} S{row.SeasonNumber:D2}E{episode.Number:D2}"));

                if (showTmdbId is > 0 && season is not null && AppServices.Trakt is { } trakt && trakt.GetSyncState().AuthState.IsConnected)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await trakt.PushEpisodeWatchedAsync(showTmdbId.Value, season.Number, episode.Number, DateTimeOffset.UtcNow, isWatched: false).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            System.Diagnostics.Debug.WriteLine($"[TVShowDetailsPage] Trakt PushEpisodeWatchedAsync(false) failed: {ex.Message}");
                        }
                    });
                }
            }
            else
            {
                AppServices.WatchHistory.RecordEpisodeWatch(episode.Id);
                row.Watched = true;
                UpdateShowEpisodeWatched(episode.Id, isWatched: true);
                UpdateShowSummary();
                AppToastService.Show(LocalizationService.Format(
                    "MarkedWatchedToastFormat",
                    $"{_show.Title} S{row.SeasonNumber:D2}E{episode.Number:D2}"));

                if (showTmdbId is > 0 && season is not null && AppServices.Trakt is { } trakt && trakt.GetSyncState().AuthState.IsConnected)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await trakt.PushEpisodeWatchedAsync(showTmdbId.Value, season.Number, episode.Number, DateTimeOffset.UtcNow, isWatched: true).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            System.Diagnostics.Debug.WriteLine($"[TVShowDetailsPage] Trakt PushEpisodeWatchedAsync(true) failed: {ex.Message}");
                        }
                    });
                }
            }
        }
        catch (Exception error)
        {
            await ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
    }

    private void UpdateShowEpisodeWatched(int episodeId, bool isWatched)
    {
        var updatedSeasons = _show.Seasons.Select(season =>
        {
            var matched = season.Episodes.Any(ep => ep.Id == episodeId);
            if (!matched) return season;

            var updatedEpisodes = season.Episodes.Select(ep =>
                ep.Id == episodeId ? ep with { Watched = isWatched } : ep).ToList();

            return season with { Episodes = updatedEpisodes };
        }).ToList();

        var updatedCounts = _show.Counts is { } counts
            ? counts with { Watched = updatedSeasons.Sum(s => s.WatchedCount) }
            : null;
        _show = _show with { Seasons = updatedSeasons, Counts = updatedCounts };
        foreach (var seasonDisplay in _seasons)
        {
            var modelSeason = updatedSeasons.FirstOrDefault(s => s.Number == seasonDisplay.Number);
            if (modelSeason is not null)
            {
                seasonDisplay.UpdateWatchedCount(modelSeason.WatchedCount);
            }
        }
        foreach (var tab in _seasonTabs)
        {
            tab.NotifyProgressChanged();
        }
        UpdateNextEpisodeHighlights();
        UpdateShowSummary();
        UpdateMarkShowWatchedItem();
        var activeSeason = _seasons.FirstOrDefault(s => s.Number == _activeSeasonNumber);
        UpdateMarkSeasonWatchedButton(activeSeason);
        ApplySeasonFilter(activeSeason);
    }

    private void UpdateNextEpisodeHighlights()
    {
        var next = _show.NextPlayableEpisode;
        foreach (var season in _seasons)
        {
            foreach (var ep in season.Episodes)
            {
                ep.IsNextEpisode = next is not null
                    && ep.SeasonNumber == next.SeasonNumber
                    && ep.EpisodeNumber == next.EpisodeNumber;
            }
        }
    }

    private void HandleEpisodeFileMissing(EpisodeDisplayRecord row, EpisodeRecord episode)
    {
        try
        {
            var files = SafeEpisodeFiles(episode.Id);
            foreach (var file in files)
            {
                if (file.CurrentPath == episode.FilePath || string.Equals(file.CurrentPath, episode.FilePath, StringComparison.OrdinalIgnoreCase))
                {
                    AppServices.MarkMediaFileMissing(file.Id);
                }
            }
        }
        catch { }

        row.IsFileMissing = true;
        UpdateShowEpisodeMissing(episode.Id);
    }

    private void UpdateShowEpisodeMissing(int episodeId)
    {
        var updatedSeasons = _show.Seasons.Select(season =>
        {
            var matched = season.Episodes.Any(ep => ep.Id == episodeId);
            if (!matched) return season;

            var updatedEpisodes = season.Episodes.Select(ep =>
                ep.Id == episodeId ? ep with { IsFileMissing = true } : ep).ToList();

            return season with { Episodes = updatedEpisodes };
        }).ToList();

        var updatedCounts = _show.Counts is { } counts
            ? counts with { Watched = updatedSeasons.Sum(s => s.WatchedCount) }
            : null;
        _show = _show with { Seasons = updatedSeasons, Counts = updatedCounts };
        foreach (var seasonDisplay in _seasons)
        {
            var modelSeason = updatedSeasons.FirstOrDefault(s => s.Number == seasonDisplay.Number);
            if (modelSeason is not null)
            {
                seasonDisplay.UpdateWatchedCount(modelSeason.WatchedCount);
            }
        }
        foreach (var tab in _seasonTabs)
        {
            tab.NotifyProgressChanged();
        }
        UpdateNextEpisodeHighlights();
        UpdateShowSummary();
        UpdateMarkShowWatchedItem();
        var activeSeason = _seasons.FirstOrDefault(s => s.Number == _activeSeasonNumber);
        UpdateMarkSeasonWatchedButton(activeSeason);
        UpdateMissingEpisodeGapsBanner(activeSeason);
        ApplySeasonFilter(activeSeason);
    }

    private void UpdateMissingEpisodeGapsBanner(SeasonDisplayRecord? season)
    {
        if (season is null || season.Number <= 0)
        {
            MissingEpisodeGapsInfoBar.IsOpen = false;
            MissingEpisodeGapsInfoBar.Visibility = Visibility.Collapsed;
            return;
        }

        var missing = TvEpisodeGapDetector.FindMissingEpisodesInSeason(
            season.Number,
            season.Episodes
                .Where(e => e.HasLocalFile && !e.IsFileMissing)
                .Select(e => e.EpisodeNumber));

        if (missing.Count == 0)
        {
            MissingEpisodeGapsInfoBar.IsOpen = false;
            MissingEpisodeGapsInfoBar.Visibility = Visibility.Collapsed;
            return;
        }

        MissingEpisodeGapsInfoBar.Title = LocalizationService.Digits(
            LocalizationService.Format("SeasonMissingEpisodesTitleFormat", season.Number));
        MissingEpisodeGapsInfoBar.Message = LocalizationService.Format(
            "SeasonMissingEpisodesMessageFormat",
            TvEpisodeGapDetector.FormatMissingEpisodes(missing));
        MissingEpisodeGapsInfoBar.Visibility = Visibility.Visible;
        MissingEpisodeGapsInfoBar.IsOpen = true;
    }

    private void EpisodeDetails_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not EpisodeDisplayRecord row)
        {
            return;
        }

        var episode = FindEpisode(row);
        var flyout = new MenuFlyout();

        var files = episode != null ? SafeEpisodeFiles(episode.Id) : [];
        var paths = files.Select(f => f.CurrentPath).Where(p => !string.IsNullOrWhiteSpace(p)).Distinct().ToList();

        if (paths.Count == 0 && !string.IsNullOrWhiteSpace(row.FilePath ?? episode?.FilePath))
        {
            paths.Add((row.FilePath ?? episode?.FilePath)!);
        }

        if (paths.Count > 0)
        {
            var multiple = paths.Count > 1;
            foreach (var path in paths)
            {
                var fileName = Path.GetFileName(path);
                var openItem = new MenuFlyoutItem
                {
                    Text = multiple
                        ? $"{LocalizationService.Text("OpenFolder")} ({fileName})"
                        : LocalizationService.Text("OpenFolder"),
                    Icon = new FontIcon { Glyph = "\uE8B7" }
                };
                ToolTipService.SetToolTip(openItem, path);
                openItem.Click += async (_, _) =>
                {
                    try
                    {
                        var result = await AppServices.MediaFileActions.OpenContainingFolderAsync(path, CancellationToken.None);
                        await PresentActionResultAsync(result.Status);
                    }
                    catch (Exception error)
                    {
                        _ = ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
                    }
                };
                flyout.Items.Add(openItem);

                var copyItem = new MenuFlyoutItem
                {
                    Text = multiple
                        ? $"{LocalizationService.Text("CopyPath")} ({fileName})"
                        : LocalizationService.Text("CopyPath"),
                    Icon = new FontIcon { Glyph = "\uE8C8" }
                };
                ToolTipService.SetToolTip(copyItem, path);
                copyItem.Click += (_, _) => CopyPathToClipboard(path);
                flyout.Items.Add(copyItem);
            }
        }
        else
        {
            var noFileItem = new MenuFlyoutItem
            {
                Text = LocalizationService.Text("NoLocalFile"),
                IsEnabled = false,
                Icon = new FontIcon { Glyph = "\uE7BA" }
            };
            flyout.Items.Add(noFileItem);
        }

        var canDownloadSubtitles = row.CanOpenFile && !string.IsNullOrWhiteSpace(row.FilePath);
        var canRateEpisode = row.EpisodeId > 0 && AppServices.IsAvailable;
        var unwatchedUpToHere = _show.Id > 0 && AppServices.IsAvailable
            ? TvSeasonFilterHelper.GetUnwatchedEpisodesUpTo(
                _show.Seasons.SelectMany(s => s.Episodes.Select(ep => new CatchUpEpisodeCandidate(
                    ep.Id,
                    s.Number,
                    ep.Number,
                    ep.Watched))),
                row.SeasonNumber,
                row.EpisodeNumber)
            : Array.Empty<CatchUpEpisodeTarget>();
        var canMarkWatchedUpToHere = unwatchedUpToHere.Count > 0;

        if (canDownloadSubtitles || canRateEpisode || canMarkWatchedUpToHere)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
        }

        if (canMarkWatchedUpToHere)
        {
            var catchUpItem = new MenuFlyoutItem
            {
                Text = LocalizationService.Text("MarkWatchedUpToHere"),
                Icon = new FontIcon { Glyph = "\uE73E" }
            };
            catchUpItem.Click += async (_, _) =>
            {
                try
                {
                    await MarkWatchedUpToHereAsync(unwatchedUpToHere);
                }
                catch (Exception error)
                {
                    SecurityDiagnostics.Record("MarkWatchedUpToHere", error, AppServices.DataFolder);
                    _ = ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
                }
            };
            flyout.Items.Add(catchUpItem);
        }

        if (canDownloadSubtitles)
        {
            var subtitleItem = new MenuFlyoutItem
            {
                Text = LocalizationService.Text("DownloadSubtitles"),
                Icon = new FontIcon { Glyph = "\uE190" }
            };
            subtitleItem.Click += async (_, _) =>
            {
                try
                {
                    await DownloadEpisodeSubtitlesAsync(row);
                }
                catch (Exception error)
                {
                    SecurityDiagnostics.Record("DownloadEpisodeSubtitles", error, AppServices.DataFolder);
                    _ = ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
                }
            };
            flyout.Items.Add(subtitleItem);
        }

        if (canRateEpisode)
        {
            var rateText = row.UserRating is > 0
                ? $"{LocalizationService.Text("EpisodeRateAction")} ({row.UserRatingLabel})"
                : LocalizationService.Text("EpisodeRateAction");
            var rateItem = new MenuFlyoutItem
            {
                Text = rateText,
                Icon = new FontIcon { Glyph = row.UserRating is > 0 ? "\uE735" : "\uE734" }
            };
            rateItem.Click += (_, _) =>
                RatingFlyoutHelper.Show(button, row.UserRating, rating => ApplyEpisodeRating(row, rating));
            flyout.Items.Add(rateItem);
        }

        flyout.ShowAt(button);
    }

    private async Task MarkWatchedUpToHereAsync(IReadOnlyList<CatchUpEpisodeTarget> targets)
    {
        if (_show.Id <= 0 || !AppServices.IsAvailable || targets.Count == 0)
        {
            return;
        }

        var showId = _show.Id;
        var showTmdbId = ResolveShowTmdbId();
        var targetsArray = targets.ToArray();
        var watchedAt = DateTimeOffset.UtcNow;

        // Atomic batch: skips episodes already watched (stale snapshot /
        // double-click) and marks nothing if any id is unknown. Toast and
        // Trakt below use only the ids actually inserted.
        IReadOnlyList<int> insertedIds;
        try
        {
            insertedIds = await Task.Run(() =>
                AppServices.WatchHistory.RecordEpisodeWatchesIfUnwatched(
                    targetsArray.Select(target => target.EpisodeId).ToArray(),
                    watchedAt));
        }
        catch (Exception error)
        {
            SecurityDiagnostics.Record("MarkWatchedUpToHere", error, AppServices.DataFolder);
            await ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
            return;
        }

        var insertedIdSet = insertedIds.ToHashSet();
        var seenEpisodeIds = new HashSet<int>();
        var insertedTargets = targetsArray
            .Where(target => insertedIdSet.Contains(target.EpisodeId) && seenEpisodeIds.Add(target.EpisodeId))
            .ToArray();

        if (_show.Id == showId)
        {
            RefreshEpisodeProgress();
        }

        if (insertedTargets.Length == 0)
        {
            // Everything was already watched; nothing new to toast or push.
            return;
        }

        var toastMessage = insertedTargets.Length == 1
            ? LocalizationService.Text("MarkedEpisodesWatchedUpToHereSingleToast")
            : LocalizationService.Digits(LocalizationService.Format(
                "MarkedEpisodesWatchedUpToHereToastFormat",
                insertedTargets.Length));
        AppToastService.Show(toastMessage);

        if (showTmdbId is > 0 && AppServices.Trakt is { } trakt)
        {
            var auth = trakt.GetSyncState().AuthState;
            if (auth.IsConnected || auth.RequiresReconnect)
            {
                _ = Task.Run(async () =>
                {
                    foreach (var target in insertedTargets)
                    {
                        try
                        {
                            await trakt.PushEpisodeWatchedAsync(
                                showTmdbId.Value,
                                target.SeasonNumber,
                                target.EpisodeNumber,
                                watchedAt,
                                isWatched: true).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            System.Diagnostics.Debug.WriteLine(
                                $"[TVShowDetailsPage] Trakt catch-up watch sync failed for S{target.SeasonNumber:D2}E{target.EpisodeNumber:D2}: {ex.Message}");
                        }
                    }
                });
            }
        }
    }

    private void ShowStatusInfoBar(string message, InfoBarSeverity severity = InfoBarSeverity.Success)
    {
        AppToastService.Show(message, severity);
    }

    private void CopyPathToClipboard(string path)
    {
        try
        {
            var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
            package.SetText(path);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);

            ShowStatusInfoBar($"{LocalizationService.Text("PathCopied")}: {path}");
        }
        catch (Exception error)
        {
            SecurityDiagnostics.Record("Clipboard", error, AppServices.DataFolder);
            _ = ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
    }

    private async Task PlayEpisodeAsync(EpisodeRecord? episode, EpisodeDisplayRecord? row = null)
    {
        CancelUpNextCountdown(hideStrip: true);
        if (episode?.FilePath is not { Length: > 0 } path)
        {
            ReportMissingFile();
            return;
        }

        var files = SafeEpisodeFiles(episode.Id);
        // Only the file actually being played may carry resume/watched progress.
        var mediaFile = files.FirstOrDefault(f =>
            string.Equals(f.CurrentPath, path, StringComparison.OrdinalIgnoreCase));
        int mediaFileId = mediaFile?.Id ?? 0;
        int? showTmdbId = (int.TryParse(_show.ExternalId, out var parsedId) && parsedId > 0 ? (int?)parsedId : null) ?? AppServices.GetShowTmdbId(_show.Id);

        var seasonNumber = row?.SeasonNumber
            ?? _show.Seasons.FirstOrDefault(s => s.Episodes.Any(ep => ep.Id == episode.Id))?.Number
            ?? 1;

        double? totalDurationSeconds = row?.DurationSeconds is > 0
            ? row.DurationSeconds
            : (TryParseRuntimeMinutes(episode.Runtime, out var runtimeMinutes) ? runtimeMinutes * 60.0 : (double?)null);

        var target = new PlaybackMediaTarget(
            MediaFileId: mediaFileId,
            FilePath: path,
            TotalDurationSeconds: totalDurationSeconds,
            IsMovie: false,
            EpisodeId: episode.Id,
            ShowTmdbId: showTmdbId,
            ShowTitle: _show.Title,
            ShowYear: _show.Year > 0 ? _show.Year : null,
            SeasonNumber: seasonNumber,
            EpisodeNumber: episode.Number,
            EpisodeTitle: episode.Title);

        var request = _actionRequests.Begin();
        try
        {
            var started = await AppServices.PlaybackTracking.StartPlaybackAsync(target, CancellationToken.None);
            if (!request.IsCurrent) return;
            if (started)
            {
                AppToastService.Show(
                    LocalizationService.Format("StartedPlayingFormat", $"{_show.Title} S{seasonNumber:D2}E{episode.Number:D2}"),
                    InfoBarSeverity.Informational);
            }
            else
            {
                var result = await AppServices.PlayMediaFileAsync(path, request.Token);
                if (!request.IsCurrent) return;
                if (result.ErrorCode == "PlaybackActivityNotSaved")
                {
                    await ShowMessageAsync(LocalizationService.Text("Failed"), LocalizationService.Text("PlaybackActivityNotSaved"));
                    return;
                }
                if (result.Status == TBDMovies.Domain.Library.Availability.AvailabilityInspectionStatus.Missing && row is not null)
                {
                    HandleEpisodeFileMissing(row, episode);
                }
                if (result.Status == TBDMovies.Domain.Library.Availability.AvailabilityInspectionStatus.Present)
                {
                    AppToastService.Show(
                        LocalizationService.Format("StartedPlayingFormat", $"{_show.Title} S{seasonNumber:D2}E{episode.Number:D2}"),
                        InfoBarSeverity.Informational);
                }
                await PresentActionResultAsync(result.Status);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (request.IsCurrent)
                _ = ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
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

    /// <summary>Resolves a row back to the loaded episode by its catalog id.</summary>
    private EpisodeRecord? FindEpisode(EpisodeDisplayRecord row) => _show.Seasons
        .SelectMany(season => season.Episodes)
        .FirstOrDefault(episode => episode.Id == row.EpisodeId);

    private static IReadOnlyList<TBDMovies.Domain.Library.Movies.MediaFile> SafeEpisodeFiles(int episodeId)
    {
        try
        {
            return AppServices.Tv.ListEpisodeFiles(episodeId);
        }
        catch (Exception)
        {
            return [];
        }
    }

    private void ReportMissingFile() => AppToastService.Show(
        LocalizationService.Text("NoLocalFileHelp"),
        InfoBarSeverity.Warning);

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

    /// <summary>Builds seasons applying strict Specials rules and enriching episodes with thumbnails and metadata.</summary>
    private IReadOnlyList<SeasonDisplayRecord> BuildSeasons(TVShowRecord show, IReadOnlySet<string>? unavailablePaths = null)
    {
        var nextPlayable = show.NextPlayableEpisode;
        var episodeRatings = AppServices.IsAvailable ? AppServices.GetPersonalRatingsByKind("EPISODE") : new Dictionary<int, int>();
        var resumeByEpisode = show.Id > 0 && AppServices.IsAvailable
            ? AppServices.GetEpisodeResumeSecondsByShow(show.Id)
            : new Dictionary<int, double>();
        var labels = new EpisodeActionLabels(
            LocalizationService.Text("Watched"),
            LocalizationService.Text("MarkWatched"),
            LocalizationService.Text("Missing"),
            LocalizationService.Text("PlayEpisode"),
            LocalizationService.Text("OpenFolder"),
            LocalizationService.Text("MoreOptions"),
            LocalizationService.Text("StorageUnavailable"),
            LocalizationService.Text("UnmarkWatched"),
            LocalizationService.Text("Relink"));

        return show.Seasons
            .Where(season => season.Number != 0 || season.LocalCount > 0)
            .Select(season => new SeasonDisplayRecord(
                show.Id,
                season.Number,
                ShowFormatting.SeasonArtLabel(season.Number),
                ShowFormatting.SeasonLabel(season.Number),
                SeasonMeta(season),
                season.Episodes.Count == 0 ? 0 : 100.0 * season.LocalCount / season.Episodes.Count,
                isExpanded: false,
                season.Episodes.Select(episode =>
                {
                    double? resumeSeconds = null;
                    double? durationSeconds = null;
                    if (!episode.Watched && episode.HasLocalFile && !episode.IsFileMissing && episode.Id > 0
                        && resumeByEpisode.TryGetValue(episode.Id, out var res))
                    {
                        resumeSeconds = res;
                        if (TryParseRuntimeMinutes(episode.Runtime, out var runtimeMinutes))
                        {
                            durationSeconds = runtimeMinutes * 60.0;
                        }
                    }

                    var row = new EpisodeDisplayRecord(
                        show.Id,
                        season.Number,
                        episode.Number,
                        episode.Id,
                        ShowFormatting.EpisodeThumbnailLabel(episode.Number),
                        episode.Title,
                        EpisodeMeta(season.Number, episode),
                        episode.Watched,
                        episode.HasLocalFile,
                        episode.IsFileMissing,
                        labels,
                        StorageUnavailable: episode.HasLocalFile
                            && episode.FilePath is { Length: > 0 } path
                            && unavailablePaths?.Contains(path) == true,
                        stillReference: episode.StillReference,
                        overview: episode.Overview,
                        airDate: episode.AirDate,
                        fallbackArtReferences: null,
                        filePath: episode.FilePath,
                        resumeSeconds: resumeSeconds,
                        durationSeconds: durationSeconds,
                        isNextEpisode: nextPlayable is not null
                            && season.Number == nextPlayable.SeasonNumber
                            && episode.Number == nextPlayable.EpisodeNumber);
                    if (episodeRatings.TryGetValue(episode.Id, out var r)) row.UserRating = r;
                    return row;
                }).ToArray(),
                season.PosterReference,
                watchedCount: season.WatchedCount,
                totalCount: season.Episodes.Count)).ToArray();
    }

    private static bool TryParseRuntimeMinutes(string? runtimeText, out int minutes)
    {
        minutes = 0;
        if (string.IsNullOrWhiteSpace(runtimeText)) return false;
        var span = runtimeText.AsSpan().Trim();
        var len = 0;
        while (len < span.Length && char.IsDigit(span[len])) len++;
        return len > 0 && int.TryParse(span[..len], NumberStyles.Integer, CultureInfo.InvariantCulture, out minutes) && minutes > 0;
    }

    /// <summary>The season line names the missing files only when there are some.</summary>
    private static string SeasonMeta(SeasonRecord season) => season.MissingCount == 0
        ? LocalizationService.Format("SeasonMetaFormat", season.Episodes.Count, season.LocalCount)
        : LocalizationService.Format(
            "SeasonMetaMissingFormat",
            season.Episodes.Count,
            season.LocalCount,
            season.MissingCount);

    /// <summary>The episode code, plus the runtime when the catalog knows one.</summary>
    private static string EpisodeMeta(int seasonNumber, EpisodeRecord episode)
    {
        var code = ShowFormatting.EpisodeCode(seasonNumber, episode.Number);

        return LocalizationService.Digits(
            episode.Runtime.Length == 0 ? code : code + " · " + episode.Runtime);
    }

    private void UpdatePosterVisuals() => UpdatePosterVisualsCore(null);

    private void UpdatePosterVisualsCore(string? specificPosterRef)
    {
        var activeSeasonPoster = GetActiveSeasonPosterReference();
        var rawRef = !string.IsNullOrWhiteSpace(specificPosterRef)
            ? specificPosterRef
            : (!string.IsNullOrWhiteSpace(activeSeasonPoster) ? activeSeasonPoster : _show.PosterReference);
        var posterRef = rawRef?.Trim();

        if (string.IsNullOrWhiteSpace(posterRef) || !AppServices.IsAvailable)
        {
            _posterRequests.Cancel();
            _activePosterReference = null;
            _inFlightPosterReference = null;
            PosterImage.Source = null;
            PosterGlyph.Visibility = Visibility.Visible;
            return;
        }

        if (string.Equals(_activePosterReference, posterRef, StringComparison.Ordinal)
            && (PosterImage.Source is not null || string.Equals(_inFlightPosterReference, posterRef, StringComparison.Ordinal)))
        {
            return;
        }

        _activePosterReference = posterRef;

        var cachedPath = AppServices.Poster.GetCachedPosterPath("TMDB", posterRef);
        if (cachedPath != null)
        {
            _posterRequests.Cancel();
            _inFlightPosterReference = null;
            PosterImage.Source = new BitmapImage
            {
                DecodePixelType = DecodePixelType.Logical,
                DecodePixelWidth = 340,
                UriSource = new Uri(cachedPath),
            };
            PosterGlyph.Visibility = Visibility.Collapsed;
            return;
        }

        PosterImage.Source = null;
        PosterGlyph.Visibility = Visibility.Visible;
        _inFlightPosterReference = posterRef;

        var dispatcher = DispatcherQueue;
        var request = _posterRequests.Begin();
        _ = Task.Run(async () =>
        {
            string? downloadedPath = null;
            try
            {
                downloadedPath = await AppServices.Poster.EnsurePosterCachedAsync("TMDB", posterRef, request.Token);
            }
            catch (Exception)
            {
                // Poster artwork is optional. Keep the fallback glyph visible and do not open a
                // second ContentDialog while MatchMediaDialog may own this XamlRoot.
            }

            if (!request.IsCurrent || dispatcher is null) return;

            var posterExists = downloadedPath != null && File.Exists(downloadedPath);

            dispatcher.TryEnqueue(() =>
            {
                if (!request.IsCurrent) return;

                if (posterExists)
                {
                    if (string.Equals(_activePosterReference, posterRef, StringComparison.Ordinal))
                    {
                        PosterImage.Source = new BitmapImage
                        {
                            DecodePixelType = DecodePixelType.Logical,
                            DecodePixelWidth = 340,
                            UriSource = new Uri(downloadedPath!),
                        };
                        PosterGlyph.Visibility = Visibility.Collapsed;
                    }
                }

                if (string.Equals(_inFlightPosterReference, posterRef, StringComparison.Ordinal))
                {
                    _inFlightPosterReference = null;
                }
            });
        });
    }

    private string? GetActiveSeasonPosterReference()
    {
        if (_seasons.Count == 0) return null;
        var active = _seasons.FirstOrDefault(s => s.Number == _activeSeasonNumber) ?? _seasons[0];
        return active.PosterReference;
    }

    private void PreloadSeasonPosters(TVShowRecord show)
    {
        if (!AppServices.IsAvailable) return;

        var posterRefs = show.Seasons
            .Where(s => s.Number != 0 || s.LocalCount > 0)
            .Select(s => s.PosterReference?.Trim())
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        _seasonPosterPreloadRequests.Cancel();
        if (posterRefs.Count == 0) return;

        var request = _seasonPosterPreloadRequests.Begin();
        _ = Task.Run(async () =>
        {
            foreach (var posterRef in posterRefs)
            {
                if (!request.IsCurrent || request.Token.IsCancellationRequested || !AppServices.IsAvailable) return;
                try
                {
                    if (AppServices.Poster.GetCachedPosterPath("TMDB", posterRef!) is not null) continue;
                    await ArtworkLoader.DownloadSemaphore.WaitAsync(request.Token).ConfigureAwait(false);
                    try
                    {
                        if (!request.IsCurrent || request.Token.IsCancellationRequested || !AppServices.IsAvailable) return;
                        await AppServices.Poster.EnsurePosterCachedAsync("TMDB", posterRef!, request.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        ArtworkLoader.DownloadSemaphore.Release();
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch
                {
                    // Preloading is best-effort
                }
            }
        }, request.Token);
    }

    private void PreloadSeasonEpisodeStills(SeasonDisplayRecord season)
    {
        if (!AppServices.IsAvailable) return;

        var stills = season.Episodes
            .Select(e => e.StillReference?.Trim())
            .Where(s => !string.IsNullOrEmpty(s))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        _episodeStillPreloadRequests.Cancel();
        if (stills.Count == 0) return;

        var request = _episodeStillPreloadRequests.Begin();
        _ = Task.Run(async () =>
        {
            foreach (var stillRef in stills)
            {
                if (!request.IsCurrent || request.Token.IsCancellationRequested || !AppServices.IsAvailable) return;
                try
                {
                    if (AppServices.Poster.GetCachedPosterPath("TMDB", stillRef!) is not null) continue;
                    await ArtworkLoader.DownloadSemaphore.WaitAsync(request.Token).ConfigureAwait(false);
                    try
                    {
                        if (!request.IsCurrent || request.Token.IsCancellationRequested || !AppServices.IsAvailable) return;
                        await AppServices.Poster.EnsurePosterCachedAsync("TMDB", stillRef!, request.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        ArtworkLoader.DownloadSemaphore.Release();
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch
                {
                    // Preloading is best-effort
                }
            }
        }, request.Token);
    }

    private bool HasExternalId()
    {
        return !string.IsNullOrWhiteSpace(_show?.ExternalId);
    }

    private void UpdateMatchButtonVisuals()
    {
        var hasId = HasExternalId();
        var isLocal = _show.Id > 0;
        MatchButton.Visibility = isLocal && (!hasId || _isMatching) ? Visibility.Visible : Visibility.Collapsed;
        MatchText.Text = LocalizationService.Text(hasId ? "RefreshMetadata" : "MatchMetadata");
    }

    private void SetMatchingState(bool isMatching)
    {
        _isMatching = isMatching;
        MatchButton.IsEnabled = !isMatching;
        RefreshMetadataMenuItem.IsEnabled = !isMatching;
        ChangeMatchMenuItem.IsEnabled = !isMatching;
        MoreRefreshMetadataItem.IsEnabled = !isMatching;
        MoreChangeMatchItem.IsEnabled = !isMatching;
        MatchProgress.IsActive = isMatching;
        MatchProgress.Visibility = isMatching ? Visibility.Visible : Visibility.Collapsed;
        MatchGlyph.Visibility = isMatching ? Visibility.Collapsed : Visibility.Visible;
        if (isMatching)
        {
            MatchButton.Visibility = _show.Id > 0 ? Visibility.Visible : Visibility.Collapsed;
            MatchText.Text = LocalizationService.Text("MatchingProgress");
        }
        else
        {
            UpdateMatchButtonVisuals();
        }
    }

    private async void RefreshMetadataMenuItem_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!AppServices.Settings.IsTmdbConfigured())
            {
                await ShowMessageAsync(
                    LocalizationService.Text("MatchWithTmdb"),
                    LocalizationService.Text("TmdbNotConfiguredPrompt"));
                return;
            }

            if (HasExternalId())
            {
                await RefreshTvShowMetadataAsync();
            }
            else
            {
                await FixTvShowMatchAsync();
            }
        }
        catch (Exception error)
        {
            SecurityDiagnostics.Record("RefreshTvShowMetadata", error, AppServices.DataFolder);
            _ = ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
    }

    private async void ChangeMatchMenuItem_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!AppServices.Settings.IsTmdbConfigured())
            {
                await ShowMessageAsync(
                    LocalizationService.Text("MatchWithTmdb"),
                    LocalizationService.Text("TmdbNotConfiguredPrompt"));
                return;
            }

            await FixTvShowMatchAsync();
        }
        catch (Exception error)
        {
            SecurityDiagnostics.Record("ChangeTvShowMatch", error, AppServices.DataFolder);
            _ = ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
    }

    private async Task RefreshTvShowMetadataAsync()
    {
        var showId = _show.Id;
        var request = _metadataRequests.Begin();
        SetMatchingState(true);
        try
        {
            var refreshed = await Task.Run(() => AppServices.Matching.RefreshTvShowMetadataAsync(showId, true, request.Token));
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
                LoadShow(showId);
            }
        }
        catch (Exception error)
        {
            if (request.IsCurrent) _ = ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
        finally
        {
            if (request.IsCurrent) SetMatchingState(false);
        }
    }

    private async Task FixTvShowMatchAsync()
    {
        var showId = _show.Id;
        var request = _metadataRequests.Begin();
        var candidate = await MatchMediaDialog.ShowForTvShowAsync(this, _show.CanonicalTitle ?? _show.Title, _show.Year > 0 ? _show.Year : null);
        if (!request.IsCurrent) return;
        if (candidate != null)
        {
            SetMatchingState(true);
            try
            {
                var matched = await Task.Run(() => AppServices.Matching.MatchTvShowAsync(showId, candidate, true, request.Token));
                if (request.IsCurrent)
                {
                    if (matched != null && !string.IsNullOrWhiteSpace(matched.PosterReference))
                    {
                        try
                        {
                            await AppServices.Poster.EnsurePosterCachedAsync(matched.Provider ?? "TMDB", matched.PosterReference, request.Token);
                        }
                        catch { }
                    }
                    SetMatchingState(false);
                    LoadShow(showId);
                }
            }
            catch (Exception error)
            {
                if (request.IsCurrent) _ = ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
            }
            finally
            {
                if (request.IsCurrent) SetMatchingState(false);
            }
        }
    }

    private void ShowTitleText_PointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse &&
            !e.GetCurrentPoint((UIElement)sender).Properties.IsLeftButtonPressed)
            return;
        _titleController.HandleSingleClick();
    }

    private void ShowTitleText_DoubleTapped(object sender, Microsoft.UI.Xaml.Input.DoubleTappedRoutedEventArgs e)
    {
        _titleController.HandleDoubleClick();
    }

    public void TriggerRenameFromShortcut() => _titleController.HandleKeyF2();

    private void ShowTitleText_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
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

    private void ShowTitleEditBox_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            _titleController.HandleKeyEnter(ShowTitleEditBox.Text);
            e.Handled = true;
        }
        else if (e.Key == Windows.System.VirtualKey.Escape)
        {
            _titleController.HandleKeyEscape();
            e.Handled = true;
        }
    }

    private void ShowTitleEditBox_LostFocus(object sender, RoutedEventArgs e)
    {
        _titleController.HandleBlur(ShowTitleEditBox.Text);
    }

    private void UpdateDetailsLayout()
    {
        // Use a constant baseline horizontal padding (32 + 32 = 64) to prevent visual state oscillation (hysteresis) across breakpoints.
        const double BaseHorizontalPadding = 64.0;
        var available = Math.Max(0, Root.ActualWidth - BaseHorizontalPadding);
        var targetState = available >= 950 ? "ShowWideState"
                        : available >= 700 ? "ShowMediumState"
                        : available >= 540 ? "ShowNarrowState"
                        : "ShowCompactState";

        if (_currentVisualState != targetState)
        {
            _currentVisualState = targetState;
            VisualStateManager.GoToState(this, targetState, false);
        }
    }
}
