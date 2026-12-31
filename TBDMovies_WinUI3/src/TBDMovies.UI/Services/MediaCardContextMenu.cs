using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TBDMovies.Application;
using TBDMovies.Application.Playback;
using TBDMovies.Application.Trakt;
using TBDMovies.Domain.Library.Availability;
using TBDMovies.Domain.Library.Personal;
using TBDMovies.UI.Models;
using TBDMovies.UI.Views;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

namespace TBDMovies.UI.Services;

/// <summary>One context menu implementation shared by every media card surface.</summary>
public static class MediaCardContextMenu
{
    // Review 2026-12-31 MUST-FIX 4: favorite/watchlist/exclude clicks used
    // to race as independent Task.Run handlers, so a rapid add->remove
    // could register/push in reverse click order and leave Trakt opposite
    // to local (next pull resurrects the removed state); favorite-vs-
    // exclude preference read+write was likewise not atomic. Two static
    // chains, following the TV page's locked ContinueWith/Unwrap push
    // chain: _cardActionChain serializes each click's local write,
    // feedback, tmdb resolve and pending registration in click order,
    // while _cardTraktPushChain serializes the network pushes behind it
    // so a slow push never delays the next click's local feedback. A
    // registration made while an earlier push is still queued/in flight
    // supersedes it in TraktSyncService's latest-click-wins ordering.
    private static readonly object CardActionChainLock = new();
    private static Task _cardActionChain = Task.CompletedTask;
    private static readonly object CardTraktPushChainLock = new();
    private static Task _cardTraktPushChain = Task.CompletedTask;

    public static bool ShowForContext(FrameworkElement owner, ContextRequestedEventArgs e,
        bool horizontalMovies = false, Action? onChanged = null, Action? removeFromList = null,
        Action<MovieRecord>? onOpenMovie = null, Action<TVShowRecord>? onOpenShow = null,
        string? listName = null)
    {
        _ = horizontalMovies;
        var source = ResolveSource(owner, e);
        if (source is null) return false;
        var point = e.TryGetPosition(owner, out var position) ? position : new Windows.Foundation.Point();
        var menu = new MenuFlyout();
        try
        {
            switch (source)
            {
                case MovieRecord movie: BuildMovieMenu(menu, owner, movie, onChanged, removeFromList, onOpenMovie: onOpenMovie, listName: listName); break;
                case ShowCardItem show: BuildShowRecordMenu(menu, owner, show.Show, null, onChanged, removeFromList, onOpenShow, listName); break;
                case LibraryCardItem card when card.Movie is { } movie: BuildMovieMenu(menu, owner, movie, onChanged, removeFromList, onOpenMovie: onOpenMovie, listName: listName); break;
                case LibraryCardItem card when card.Show is { } show:
                    BuildShowRecordMenu(menu, owner, show, null, onChanged, removeFromList, onOpenShow, listName); break;
                case ListMediaItem list when list.Movie is { } movie: BuildMovieMenu(menu, owner, movie, onChanged, removeFromList, list.TmdbId, onOpenMovie, listName); break;
                case ListMediaItem list when list.Show is { } show:
                    BuildShowRecordMenu(menu, owner, show, list.TmdbId, onChanged, removeFromList, onOpenShow, listName); break;
                case HomeActivityCard activity: BuildActivityMenu(menu, owner, activity, onChanged, onOpenMovie, onOpenShow); break;
                case WatchHistoryCardRecord history: BuildHistoryMenu(menu, owner, history, onChanged, onOpenMovie, onOpenShow); break;
                case UpcomingEpisodeCardRecord upcoming: BuildUpcomingMenu(menu, owner, upcoming, onChanged, onOpenShow); break;
                default: return false;
            }
        }
        catch (Exception error) { _ = ShowErrorAsync(owner, error); return false; }
        if (menu.Items.Count == 0) return false;
        e.Handled = true;
        menu.ShowAt(owner, new FlyoutShowOptions { Position = point });
        return true;
    }

    private static object? ResolveSource(FrameworkElement owner, ContextRequestedEventArgs e)
    {
        DependencyObject? element = e.OriginalSource as DependencyObject;
        while (element is not null)
        {
            if (element is FrameworkElement current)
            {
                if (current.DataContext is MovieRecord or ShowCardItem or ListMediaItem or HomeActivityCard or WatchHistoryCardRecord or LibraryCardItem or UpcomingEpisodeCardRecord)
                    return current.DataContext;
                if (current.Tag is MovieRecord taggedMovie) return taggedMovie;
                if (current.Tag is ShowCardItem taggedShow) return taggedShow;
                if (current.Tag is LibraryCardItem taggedCard) return taggedCard;
                if (current.Tag is ListMediaItem taggedList) return taggedList;
                if (current.Tag is HomeActivityCard taggedActivity) return taggedActivity;
                if (current.Tag is WatchHistoryCardRecord taggedHistory) return taggedHistory;
                if (current.Tag is UpcomingEpisodeCardRecord taggedUpcoming) return taggedUpcoming;
            }
            element = VisualTreeHelper.GetParent(element);
        }
        if (!e.TryGetPosition(owner, out _) && FocusManager.GetFocusedElement(owner.XamlRoot) is FrameworkElement focused)
        {
            for (DependencyObject? current = focused; current is not null; current = VisualTreeHelper.GetParent(current))
                if (current is FrameworkElement item && item.DataContext is not null) return item.DataContext;
        }
        return null;
    }

    private static void BuildMovieMenu(MenuFlyout menu, FrameworkElement owner, MovieRecord movie,
        Action? changed, Action? remove, int? explicitTmdbId = null, Action<MovieRecord>? onOpenMovie = null, string? listName = null)
    {
        var tmdbId = ResolveTmdbId(movie.Id, movie.ExternalId, explicitTmdbId, isShow: false);

        // Group 1: Primary (Play -> Open details)
        if (movie.Id > 0 && movie.HasLocalFile)
        {
            AddMoviePlayItem(menu, owner, movie);
        }
        if (onOpenMovie is not null)
        {
            AddOpenDetailsItem(menu, () => onOpenMovie(movie));
        }

        if (movie.Id <= 0)
        {
            if (tmdbId is > 0)
            {
                AddSeparatorIfNeeded(menu);
                AddExternalLinks(menu, isShow: false, tmdbId);
            }
            if (remove is not null)
            {
                AddSeparatorIfNeeded(menu);
                AddRemove(menu, owner, remove, movie.Title, listName);
            }
            return;
        }

        // Group 2: Watch & Curation
        AddSeparatorIfNeeded(menu);
        var state = AppServices.Personal.GetPersonalSnapshot(movie.Id);
        AddMovieMarkWatchedItem(menu, owner, movie.Id, movie.Title, changed);
        AddMovieFavoriteItem(menu, owner, movie.Id, state.Preference == PersonalPreference.Liked, changed);
        AddMovieWatchlistItem(menu, owner, movie.Id, state.Watchlisted, changed);
        AddQuickRateSubmenu(menu, owner, "MOVIE", movie.Id, tmdbId, changed);
        AddCustomListsSubmenu(menu, owner, isShow: false, movie.Id, tmdbId, movie.Title, changed);

        // Group 3: File & External
        var hasLocalFile = movie.HasLocalFile || !string.IsNullOrWhiteSpace(movie.FilePath);
        if (hasLocalFile || tmdbId is > 0)
        {
            AddSeparatorIfNeeded(menu);
            if (hasLocalFile)
            {
                AddDownloadSubtitlesItem(menu, owner, movie.CanonicalTitle ?? movie.Title,
                    () => ResolveMovieFilePath(movie), movie.ExternalId, "movie", season: null, episode: null);
                if (onOpenMovie is not null)
                {
                    AddRenameOrMoveMovieItem(menu, movie, onOpenMovie);
                }
                AddFileActions(menu, owner,
                    () => ResolveMovieFilePath(movie),
                    copyFolderOnly: false);
            }
            AddExternalLinks(menu, isShow: false, tmdbId);
        }

        // Group 4: Destructive / Negative
        AddSeparatorIfNeeded(menu);
        AddMovieExcludeItem(menu, owner, movie.Id, state.Preference == PersonalPreference.Blacklisted, changed);
        AddRemove(menu, owner, remove, movie.Title, listName);
    }

    private static void BuildShowRecordMenu(MenuFlyout menu, FrameworkElement owner, TVShowRecord show,
        int? explicitTmdbId, Action? changed, Action? remove, Action<TVShowRecord>? onOpenShow, string? listName = null)
    {
        var tmdbId = ResolveTmdbId(show.Id, show.ExternalId, explicitTmdbId, isShow: true);

        if (show.Id <= 0)
        {
            if (onOpenShow is not null)
            {
                AddOpenDetailsItem(menu, () => onOpenShow(show));
            }
            if (tmdbId is > 0)
            {
                AddSeparatorIfNeeded(menu);
                AddExternalLinks(menu, isShow: true, tmdbId);
            }
            if (remove is not null)
            {
                AddSeparatorIfNeeded(menu);
                AddRemove(menu, owner, remove, show.Title, listName);
            }
            return;
        }

        var details = show.Seasons.Count > 0 ? show : TvProjection.ToDetails(AppServices.Tv.GetShowDetails(show.Id));

        // Group 1: Primary (Play Next Episode -> Open details)
        if (details.NextPlayableEpisode is { } next && next.Episode.FilePath is { Length: > 0 } nextPath)
        {
            AddShowPlayNextItem(menu, owner, details, next, nextPath);
        }
        if (onOpenShow is not null)
        {
            AddOpenDetailsItem(menu, () => onOpenShow(show));
        }

        // Group 2: Watch & Curation
        AddSeparatorIfNeeded(menu);
        var state = AppServices.ShowPersonal.GetState(show.Id);
        if (details.EpisodeCount > 0)
        {
            AddShowMarkWatchedItem(menu, owner, details, changed);
        }
        AddShowFavoriteItem(menu, owner, show.Id, state.IsFavorite, changed);
        AddShowWatchlistItem(menu, owner, show.Id, state.WatchLater, changed);
        AddQuickRateSubmenu(menu, owner, "SHOW", show.Id, tmdbId, changed);
        AddCustomListsSubmenu(menu, owner, isShow: true, show.Id, tmdbId, show.Title, changed);

        // Group 3: File & External
        var localEpisode = details.NextPlayableEpisode is { } nextPlayable && !string.IsNullOrWhiteSpace(nextPlayable.Episode.FilePath)
            ? (SeasonNumber: nextPlayable.SeasonNumber, EpisodeNumber: nextPlayable.Episode.Number, Path: nextPlayable.Episode.FilePath)
            : details.Seasons
                .SelectMany(s => s.Episodes.Select(ep => (SeasonNumber: s.Number, EpisodeNumber: ep.Number, Path: ep.FilePath)))
                .FirstOrDefault(ep => !string.IsNullOrWhiteSpace(ep.Path));
        var localEpisodePath = localEpisode.Path;
        if (!string.IsNullOrWhiteSpace(localEpisodePath) || tmdbId is > 0)
        {
            AddSeparatorIfNeeded(menu);
            if (!string.IsNullOrWhiteSpace(localEpisodePath))
            {
                AddDownloadSubtitlesItem(menu, owner, details.CanonicalTitle ?? details.Title,
                    // B4-H1: the subtitle dialog/SubDL/TMDB contract is "tv"/"movie";
                    // "episode" was treated as movie and searched a movie sharing
                    // the show's TMDB id.
                    () => localEpisodePath, details.ExternalId, "tv",
                    season: localEpisode.SeasonNumber, episode: localEpisode.EpisodeNumber);
                AddFileActions(menu, owner, () => localEpisodePath, copyFolderOnly: true);
            }
            AddExternalLinks(menu, isShow: true, tmdbId);
        }

        // Group 4: Destructive / Negative
        if (remove is not null)
        {
            AddSeparatorIfNeeded(menu);
            AddRemove(menu, owner, remove, show.Title, listName);
        }
    }

    private static void BuildUpcomingMenu(MenuFlyout menu, FrameworkElement owner, UpcomingEpisodeCardRecord upcoming,
        Action? changed, Action<TVShowRecord>? onOpenShow)
    {
        if (upcoming.ShowId > 0)
        {
            try
            {
                var show = TvProjection.ToDetails(AppServices.Tv.GetShowDetails(upcoming.ShowId));
                BuildShowRecordMenu(menu, owner, show, null, changed, remove: null, onOpenShow);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Trace.WriteLine($"[MediaCardContextMenu.BuildUpcomingMenu] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            }
        }

        if (onOpenShow is not null)
        {
            var fallback = new TVShowRecord(upcoming.ShowId, upcoming.ShowTitle, upcoming.ShowYear ?? 0,
                Array.Empty<string>(), string.Empty, Array.Empty<SeasonRecord>());
            AddOpenDetailsItem(menu, () => onOpenShow(fallback));
        }

        if (upcoming.ShowId > 0)
        {
            var tmdbId = ResolveTmdbId(upcoming.ShowId, null, null, isShow: true);
            if (tmdbId is > 0)
            {
                AddSeparatorIfNeeded(menu);
                AddExternalLinks(menu, isShow: true, tmdbId);
            }
        }
    }

    private static void BuildActivityMenu(MenuFlyout menu, FrameworkElement owner, HomeActivityCard card, Action? changed,
        Action<MovieRecord>? onOpenMovie, Action<TVShowRecord>? onOpenShow)
    {
        if (card.MovieId is int movieId)
        {
            try
            {
                var movie = LibraryProjection.ToCard(AppServices.Library.GetMovieItem(movieId));
                BuildMovieMenu(menu, owner, movie, changed, remove: null, explicitTmdbId: null, onOpenMovie);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Trace.WriteLine($"[MediaCardContextMenu.BuildActivityMenu] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            }

            AddExternalLinks(menu, isShow: false, ResolveTmdbId(movieId, null, null, isShow: false));
        }
        else if (card.ShowId is int showId)
        {
            try
            {
                var show = TvProjection.ToDetails(AppServices.Tv.GetShowDetails(showId));
                BuildShowRecordMenu(menu, owner, show, null, changed, remove: null, onOpenShow);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Trace.WriteLine($"[MediaCardContextMenu.BuildActivityMenu] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            }

            AddExternalLinks(menu, isShow: true, ResolveTmdbId(showId, null, null, isShow: true));
        }
    }

    private static void BuildHistoryMenu(MenuFlyout menu, FrameworkElement owner, WatchHistoryCardRecord card, Action? changed,
        Action<MovieRecord>? onOpenMovie, Action<TVShowRecord>? onOpenShow)
    {
        if (!card.IsAvailable) return;
        if (card.MediaKind == WatchEventMediaKind.Movie && card.MovieId is int movieId)
        {
            try
            {
                var movie = LibraryProjection.ToCard(AppServices.Library.GetMovieItem(movieId));
                BuildMovieMenu(menu, owner, movie, changed, remove: null, explicitTmdbId: null, onOpenMovie);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Trace.WriteLine($"[MediaCardContextMenu.BuildHistoryMenu] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            }

            AddExternalLinks(menu, isShow: false, ResolveTmdbId(movieId, null, null, isShow: false));
        }
        else if (card.MediaKind == WatchEventMediaKind.Episode && card.ShowId is int showId)
        {
            try
            {
                var show = TvProjection.ToDetails(AppServices.Tv.GetShowDetails(showId));
                BuildShowRecordMenu(menu, owner, show, null, changed, remove: null, onOpenShow);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Trace.WriteLine($"[MediaCardContextMenu.BuildHistoryMenu] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            }

            AddExternalLinks(menu, isShow: true, ResolveTmdbId(showId, null, null, isShow: true));
        }
    }

    private static void AddMoviePlayItem(MenuFlyout menu, FrameworkElement owner, MovieRecord movie)
    {
        var play = new MenuFlyoutItem
        {
            Text = LocalizationService.Text("PlayMovie"),
            Icon = new FontIcon { Glyph = "\uE768" }
        };
        play.Click += (_, _) => RunSafe(owner, async () =>
        {
            var fullMovie = string.IsNullOrWhiteSpace(movie.FilePath)
                ? LibraryProjection.ToDetails(
                    AppServices.Library.GetMovieDetails(movie.Id),
                    AppServices.Personal.GetPersonalSnapshot(movie.Id),
                    AppServices.Personal.ListWatchEvents(movie.Id))
                : movie;
            if (string.IsNullOrWhiteSpace(fullMovie.FilePath)) return;

            var tmdbId = ResolveTmdbId(fullMovie.Id, fullMovie.ExternalId, null, isShow: false);
            double? durationSeconds = null;
            if (!string.IsNullOrWhiteSpace(fullMovie.Runtime))
            {
                var digits = new string(fullMovie.Runtime.TakeWhile(char.IsDigit).ToArray());
                if (int.TryParse(digits, out var minutes) && minutes > 0)
                {
                    durationSeconds = minutes * 60.0;
                }
            }
            var target = new PlaybackMediaTarget(
                MediaFileId: fullMovie.MediaFileId ?? fullMovie.Files.FirstOrDefault()?.MediaFileId ?? 0,
                FilePath: fullMovie.FilePath,
                TotalDurationSeconds: durationSeconds,
                IsMovie: true,
                MovieId: fullMovie.Id,
                MovieTmdbId: tmdbId,
                MovieTitle: fullMovie.Title,
                MovieYear: fullMovie.Year > 0 ? fullMovie.Year : null);
            var started = await AppServices.PlaybackTracking.StartPlaybackAsync(target, CancellationToken.None);
            if (started)
            {
                AppToastService.Show(LocalizationService.Format("StartedPlayingFormat", fullMovie.Title), InfoBarSeverity.Informational);
            }
            else
            {
                var result = await AppServices.PlayMediaFileAsync(fullMovie.FilePath, CancellationToken.None);
                if (result.Status != AvailabilityInspectionStatus.Present || !string.IsNullOrWhiteSpace(result.ErrorCode))
                {
                    await ShowErrorMessageAsync(owner,
                        LocalizationService.TextOrDefault(result.ErrorCode, "PlaybackFailed"));
                }
                else
                {
                    AppToastService.Show(LocalizationService.Format("StartedPlayingFormat", fullMovie.Title), InfoBarSeverity.Informational);
                }
            }
        });
        menu.Items.Add(play);
    }

    private static void AddMovieMarkWatchedItem(MenuFlyout menu, FrameworkElement owner, int movieId, string title, Action? changed)
    {
        var watchEvents = AppServices.Personal.ListWatchEvents(movieId);
        var isWatched = watchEvents.Count > 0;
        var markWatched = new MenuFlyoutItem
        {
            Text = LocalizationService.Text(isWatched ? "MarkUnwatched" : "MarkWatched"),
            Icon = new FontIcon { Glyph = isWatched ? "\uE711" : "\uE73E" }
        };
        markWatched.Click += (_, _) => RunSafe(owner, async () =>
        {
            var willBeWatched = !isWatched;
            if (isWatched)
            {
                // Re-read at click time: the menu-build snapshot may be stale (sync, another
                // surface), and unwatched deletes every watch date, so it confirms first.
                var freshEvents = await Task.Run(() => AppServices.Personal.ListWatchEvents(movieId));
                if (freshEvents.Count == 0)
                {
                    changed?.Invoke();
                    return;
                }
                if (!await MarkUnwatchedConfirm.ForMovieAsync(owner.XamlRoot, title, freshEvents.Count))
                {
                    return;
                }
                await Task.Run(() =>
                {
                    foreach (var ev in AppServices.Personal.ListWatchEvents(movieId))
                    {
                        AppServices.Personal.RemoveWatchEvent(ev.Id);
                    }
                });
            }
            else
            {
                await Task.Run(() =>
                {
                    if (AppServices.Personal.ListWatchEvents(movieId).Count == 0)
                    {
                        AppServices.Personal.RecordWatch(movieId);
                    }
                });
            }
            changed?.Invoke();
            AppToastService.Show(
                LocalizationService.Format(willBeWatched ? "MarkedWatchedToastFormat" : "MarkedUnwatchedToastFormat", title),
                willBeWatched ? InfoBarSeverity.Success : InfoBarSeverity.Informational);

            var tmdbId = await Task.Run(() => AppServices.GetMovieTmdbId(movieId));
            if (tmdbId is > 0 && AppServices.Trakt is { } trakt)
            {
                var watchedAt = DateTimeOffset.UtcNow;
                var id = tmdbId.Value;
                RegisterPendingQuietly(trakt, service =>
                    service.RegisterPendingMovieWatched(id, watchedAt, willBeWatched));
                await trakt.PushMovieWatchedAsync(id, watchedAt, willBeWatched).ConfigureAwait(false);
            }
        });
        menu.Items.Add(markWatched);
    }

    private static void AddMovieFavoriteItem(MenuFlyout menu, FrameworkElement owner, int movieId, bool isLiked, Action? changed)
    {
        var fav = new MenuFlyoutItem
        {
            Text = LocalizationService.Text(isLiked ? "RemoveFromFavorites" : "AddToFavorites"),
            Icon = new FontIcon { Glyph = isLiked ? "\uEB52" : "\uEB51" }
        };
        fav.Click += (_, _) =>
        {
            var dispatcher = owner.DispatcherQueue;
            var boundAccountId = CaptureTraktAccountId();
            QueueCardAction(owner, dispatcher, async () =>
            {
                // Target-state semantics (review 2026-12-29 C2): the clicked
                // label is the intent, so the target comes from the menu-build
                // snapshot; fresh state only decides whether it is already
                // reached. "Remove" clears only a still-Liked preference — a
                // newer blacklist is never wiped or inverted into a favorite.
                var willBeLiked = !isLiked;
                // A-H1 (2026-12-31): gated repository work off the UI thread,
                // like the watched path — a background import batch holding
                // DatabaseWriteGate must not freeze the window on this click.
                var applied = await Task.Run(() =>
                {
                    var currentlyLiked =
                        AppServices.Personal.GetPersonalSnapshot(movieId).Preference == PersonalPreference.Liked;
                    if (willBeLiked)
                    {
                        if (currentlyLiked) return false;
                        AppServices.Personal.SetPersonalPreference(movieId, PersonalPreference.Liked);
                    }
                    else
                    {
                        if (!currentlyLiked) return false;
                        AppServices.Personal.ClearPersonalPreference(movieId);
                    }

                    return true;
                }).ConfigureAwait(false);
                PostCardFeedback(owner, dispatcher, () =>
                {
                    changed?.Invoke();
                    if (applied)
                    {
                        AppToastService.Show(
                            LocalizationService.Text(willBeLiked ? "AddedToFavoritesToast" : "RemovedFromFavoritesToast"),
                            willBeLiked ? InfoBarSeverity.Success : InfoBarSeverity.Informational);
                    }
                });
                if (!applied) return;

                var tmdbId = await Task.Run(() => AppServices.GetMovieTmdbId(movieId)).ConfigureAwait(false);
                if (tmdbId is > 0 && AppServices.Trakt is { } trakt && TraktAccountStillBound(boundAccountId))
                {
                    var id = tmdbId.Value;
                    await Task.Run(() => RegisterPendingQuietly(trakt, service =>
                        service.RegisterPendingMovieFavorite(id, willBeLiked))).ConfigureAwait(false);
                    QueueCardTraktPush(owner, dispatcher, boundAccountId,
                        () => trakt.PushMovieFavoriteAsync(id, willBeLiked));
                }
            });
        };
        menu.Items.Add(fav);
    }

    private static void AddMovieWatchlistItem(MenuFlyout menu, FrameworkElement owner, int movieId, bool isWatchlisted, Action? changed)
    {
        var watch = new MenuFlyoutItem
        {
            Text = LocalizationService.Text(isWatchlisted ? "RemoveFromWatchlist" : "AddToWatchlist"),
            Icon = new FontIcon { Glyph = "\uE823" }
        };
        watch.Click += (_, _) =>
        {
            var dispatcher = owner.DispatcherQueue;
            var boundAccountId = CaptureTraktAccountId();
            QueueCardAction(owner, dispatcher, async () =>
            {
                var willBeWatchlisted = !isWatchlisted;
                // A-H1: gated repository work off the UI thread (see favorite).
                var applied = await Task.Run(() =>
                {
                    var currentlyWatchlisted = AppServices.Personal.GetPersonalSnapshot(movieId).Watchlisted;
                    if (currentlyWatchlisted == willBeWatchlisted) return false;
                    if (willBeWatchlisted) AppServices.Personal.AddToWatchlist(movieId);
                    else AppServices.Personal.RemoveFromWatchlist(movieId);
                    return true;
                }).ConfigureAwait(false);
                PostCardFeedback(owner, dispatcher, () =>
                {
                    changed?.Invoke();
                    if (applied)
                    {
                        AppToastService.Show(
                            LocalizationService.Text(willBeWatchlisted ? "AddedToWatchlistToast" : "RemovedFromWatchlistToast"),
                            willBeWatchlisted ? InfoBarSeverity.Success : InfoBarSeverity.Informational);
                    }
                });
                if (!applied) return;

                var tmdbId = await Task.Run(() => AppServices.GetMovieTmdbId(movieId)).ConfigureAwait(false);
                if (tmdbId is > 0 && AppServices.Trakt is { } trakt && TraktAccountStillBound(boundAccountId))
                {
                    var id = tmdbId.Value;
                    await Task.Run(() => RegisterPendingQuietly(trakt, service =>
                        service.RegisterPendingMovieWatchlist(id, willBeWatchlisted))).ConfigureAwait(false);
                    QueueCardTraktPush(owner, dispatcher, boundAccountId,
                        () => trakt.PushMovieWatchlistAsync(id, willBeWatchlisted));
                }
            });
        };
        menu.Items.Add(watch);
    }

    private static void AddMovieExcludeItem(MenuFlyout menu, FrameworkElement owner, int movieId, bool isExcluded, Action? changed)
    {
        var excluded = new ToggleMenuFlyoutItem
        {
            Text = LocalizationService.Text("Exclude"),
            IsChecked = isExcluded,
            Icon = new FontIcon { Glyph = "\uED1A" }
        };
        excluded.Click += (_, _) =>
        {
            var dispatcher = owner.DispatcherQueue;
            QueueCardAction(owner, dispatcher, async () =>
            {
                // Target-state: un-excluding clears only a still-Blacklisted
                // preference; excluding sets Blacklisted unless already there.
                // A-H1: gated repository work off the UI thread (see favorite).
                // Chained with favorite/watchlist so the shared preference
                // read+write cannot interleave with a favorite click.
                var willBeExcluded = !isExcluded;
                await Task.Run(() =>
                {
                    var currentlyExcluded =
                        AppServices.Personal.GetPersonalSnapshot(movieId).Preference == PersonalPreference.Blacklisted;
                    if (willBeExcluded)
                    {
                        if (!currentlyExcluded)
                        {
                            AppServices.Personal.SetPersonalPreference(movieId, PersonalPreference.Blacklisted);
                        }
                    }
                    else if (currentlyExcluded)
                    {
                        AppServices.Personal.ClearPersonalPreference(movieId);
                    }
                }).ConfigureAwait(false);
                PostCardFeedback(owner, dispatcher, () => changed?.Invoke());
            });
        };
        menu.Items.Add(excluded);
    }

    private static void AddShowPlayNextItem(MenuFlyout menu, FrameworkElement owner, TVShowRecord details,
        EpisodeSelectionRecord next, string path)
    {
        var playNext = new MenuFlyoutItem
        {
            Text = LocalizationService.Text("PlayNextEpisode"),
            Icon = new FontIcon { Glyph = "\uE768" }
        };
        playNext.Click += (_, _) => RunSafe(owner, async () =>
        {
            var files = AppServices.Tv.ListEpisodeFiles(next.Episode.Id);
            var mediaFile = files.FirstOrDefault(f => f.CurrentPath == path) ?? files.FirstOrDefault();
            var showTmdbId = ResolveTmdbId(details.Id, details.ExternalId, null, isShow: true);
            var target = new PlaybackMediaTarget(
                MediaFileId: mediaFile?.Id ?? 0,
                FilePath: path,
                TotalDurationSeconds: null,
                IsMovie: false,
                EpisodeId: next.Episode.Id,
                ShowTmdbId: showTmdbId,
                ShowTitle: details.Title,
                ShowYear: details.Year > 0 ? details.Year : null,
                SeasonNumber: next.SeasonNumber,
                EpisodeNumber: next.Episode.Number,
                EpisodeTitle: next.Episode.Title);
            var started = await AppServices.PlaybackTracking.StartPlaybackAsync(target, CancellationToken.None);
            var playingTitle = $"{details.Title} S{next.SeasonNumber:D2}E{next.Episode.Number:D2}";
            if (started)
            {
                AppToastService.Show(LocalizationService.Format("StartedPlayingFormat", playingTitle), InfoBarSeverity.Informational);
            }
            else
            {
                var result = await AppServices.PlayMediaFileAsync(path, CancellationToken.None);
                if (result.Status != AvailabilityInspectionStatus.Present || !string.IsNullOrWhiteSpace(result.ErrorCode))
                {
                    await ShowErrorMessageAsync(owner,
                        LocalizationService.TextOrDefault(result.ErrorCode, "PlaybackFailed"));
                }
                else
                {
                    AppToastService.Show(LocalizationService.Format("StartedPlayingFormat", playingTitle), InfoBarSeverity.Informational);
                }
            }
        });
        menu.Items.Add(playNext);
    }

    private static void AddShowMarkWatchedItem(MenuFlyout menu, FrameworkElement owner, TVShowRecord details, Action? changed)
    {
        var allWatched = details.WatchedEpisodeCount >= details.EpisodeCount;
        var markWatched = new MenuFlyoutItem
        {
            Text = LocalizationService.Text(allWatched ? "MarkUnwatched" : "MarkWatched"),
            Icon = new FontIcon { Glyph = allWatched ? "\uE711" : "\uE73E" }
        };
        markWatched.Click += (_, _) => RunSafe(owner, async () =>
        {
            var willBeWatched = !allWatched;
            if (willBeWatched)
            {
                await Task.Run(() => AppServices.WatchHistory.RecordShowWatch(details.Id));
            }
            else
            {
                // Unwatched deletes every season's watch history: confirm first, then re-read
                // the season list inside the background loop so a stale menu snapshot cannot
                // delete (or miss) the wrong seasons.
                if (!await MarkUnwatchedConfirm.ForShowAsync(owner.XamlRoot, details.Title))
                {
                    return;
                }
                await Task.Run(() =>
                {
                    var fresh = AppServices.Tv.GetShowDetails(details.Id);
                    foreach (var season in fresh.Seasons)
                    {
                        AppServices.WatchHistory.RemoveSeasonWatch(details.Id, season.Number);
                    }
                });
            }
            changed?.Invoke();
            AppToastService.Show(
                LocalizationService.Format(willBeWatched ? "MarkedWatchedToastFormat" : "MarkedUnwatchedToastFormat", details.Title),
                willBeWatched ? InfoBarSeverity.Success : InfoBarSeverity.Informational);

            var tmdbId = await Task.Run(() => AppServices.GetShowTmdbId(details.Id));
            if (tmdbId is > 0 && AppServices.Trakt is { } trakt)
            {
                var watchedAt = DateTimeOffset.UtcNow;
                var id = tmdbId.Value;
                RegisterPendingQuietly(trakt, service =>
                    service.RegisterPendingShowWatched(id, watchedAt, willBeWatched));
                await trakt.PushShowWatchedAsync(id, watchedAt, willBeWatched).ConfigureAwait(false);
            }
        });
        menu.Items.Add(markWatched);
    }

    private static void AddShowFavoriteItem(MenuFlyout menu, FrameworkElement owner, int showId, bool isFavorite, Action? changed)
    {
        var fav = new MenuFlyoutItem
        {
            Text = LocalizationService.Text(isFavorite ? "RemoveFromFavorites" : "AddToFavorites"),
            Icon = new FontIcon { Glyph = isFavorite ? "\uEB52" : "\uEB51" }
        };
        fav.Click += (_, _) =>
        {
            var dispatcher = owner.DispatcherQueue;
            var boundAccountId = CaptureTraktAccountId();
            QueueCardAction(owner, dispatcher, async () =>
            {
                var willBeFavorite = !isFavorite;
                // A-H1: gated repository work off the UI thread (see movie favorite).
                var applied = await Task.Run(() =>
                {
                    if (AppServices.ShowPersonal.GetState(showId).IsFavorite == willBeFavorite)
                    {
                        return false;
                    }

                    AppServices.ShowPersonal.SetFavorite(showId, willBeFavorite);
                    return true;
                }).ConfigureAwait(false);
                PostCardFeedback(owner, dispatcher, () =>
                {
                    changed?.Invoke();
                    if (applied)
                    {
                        AppToastService.Show(
                            LocalizationService.Text(willBeFavorite ? "AddedToFavoritesToast" : "RemovedFromFavoritesToast"),
                            willBeFavorite ? InfoBarSeverity.Success : InfoBarSeverity.Informational);
                    }
                });
                if (!applied) return;

                var tmdbId = await Task.Run(() => AppServices.GetShowTmdbId(showId)).ConfigureAwait(false);
                if (tmdbId is > 0 && AppServices.Trakt is { } trakt && TraktAccountStillBound(boundAccountId))
                {
                    var id = tmdbId.Value;
                    await Task.Run(() => RegisterPendingQuietly(trakt, service =>
                        service.RegisterPendingShowFavorite(id, willBeFavorite))).ConfigureAwait(false);
                    QueueCardTraktPush(owner, dispatcher, boundAccountId,
                        () => trakt.PushShowFavoriteAsync(id, willBeFavorite));
                }
            });
        };
        menu.Items.Add(fav);
    }

    private static void AddShowWatchlistItem(MenuFlyout menu, FrameworkElement owner, int showId, bool isWatchLater, Action? changed)
    {
        var watch = new MenuFlyoutItem
        {
            Text = LocalizationService.Text(isWatchLater ? "RemoveFromWatchlist" : "AddToWatchlist"),
            Icon = new FontIcon { Glyph = "\uE823" }
        };
        watch.Click += (_, _) =>
        {
            var dispatcher = owner.DispatcherQueue;
            var boundAccountId = CaptureTraktAccountId();
            QueueCardAction(owner, dispatcher, async () =>
            {
                var willBeWatchLater = !isWatchLater;
                // A-H1: gated repository work off the UI thread (see movie favorite).
                var applied = await Task.Run(() =>
                {
                    if (AppServices.ShowPersonal.GetState(showId).WatchLater == willBeWatchLater)
                    {
                        return false;
                    }

                    AppServices.ShowPersonal.SetWatchLater(showId, willBeWatchLater);
                    return true;
                }).ConfigureAwait(false);
                PostCardFeedback(owner, dispatcher, () =>
                {
                    changed?.Invoke();
                    if (applied)
                    {
                        AppToastService.Show(
                            LocalizationService.Text(willBeWatchLater ? "AddedToWatchlistToast" : "RemovedFromWatchlistToast"),
                            willBeWatchLater ? InfoBarSeverity.Success : InfoBarSeverity.Informational);
                    }
                });
                if (!applied) return;

                var tmdbId = await Task.Run(() => AppServices.GetShowTmdbId(showId)).ConfigureAwait(false);
                if (tmdbId is > 0 && AppServices.Trakt is { } trakt && TraktAccountStillBound(boundAccountId))
                {
                    var id = tmdbId.Value;
                    await Task.Run(() => RegisterPendingQuietly(trakt, service =>
                        service.RegisterPendingShowWatchlist(id, willBeWatchLater))).ConfigureAwait(false);
                    QueueCardTraktPush(owner, dispatcher, boundAccountId,
                        () => trakt.PushShowWatchlistAsync(id, willBeWatchLater));
                }
            });
        };
        menu.Items.Add(watch);
    }

    private static void AddDownloadSubtitlesItem(MenuFlyout menu, FrameworkElement owner, string title,
        Func<string?> resolvePath, string? externalId, string mediaType, int? season, int? episode)
    {
        var item = new MenuFlyoutItem
        {
            Text = LocalizationService.Text("DownloadSubtitlesMenuItem"),
            Icon = new FontIcon { Glyph = "\uED1E" }
        };
        item.Click += (_, _) => RunSafe(owner, async () =>
        {
            var path = resolvePath();
            if (string.IsNullOrWhiteSpace(path)) return;
            await SubtitleDialog.ShowAsync(
                parent: owner,
                title: title,
                targetMediaFilePath: path,
                externalId: externalId,
                mediaType: mediaType,
                season: season,
                episode: episode);
        });
        menu.Items.Add(item);
    }

    private static void AddRenameOrMoveMovieItem(MenuFlyout menu, MovieRecord movie, Action<MovieRecord> onOpenMovie)
    {
        var item = new MenuFlyoutItem
        {
            Text = LocalizationService.Text("RenameOrMoveFileMenuItem"),
            Icon = new FontIcon { Glyph = "\uE8AC" }
        };
        item.Click += (_, _) =>
        {
            onOpenMovie(movie);
            AppToastService.Navigate("movie-rename");
        };
        menu.Items.Add(item);
    }

    private static void AddFileActions(MenuFlyout menu, FrameworkElement owner, Func<string?> resolvePath, bool copyFolderOnly)
    {
        var openFolder = new MenuFlyoutItem
        {
            Text = LocalizationService.Text("OpenFolder"),
            Icon = new FontIcon { Glyph = "\uE8B7" }
        };
        openFolder.Click += (_, _) => RunSafe(owner, async () =>
        {
            var path = resolvePath();
            if (string.IsNullOrWhiteSpace(path)) return;
            var result = await AppServices.MediaFileActions.OpenContainingFolderAsync(path, CancellationToken.None);
            if (result.Status is AvailabilityInspectionStatus.Missing or AvailabilityInspectionStatus.StorageUnavailable or AvailabilityInspectionStatus.Error)
            {
                var key = result.Status switch
                {
                    AvailabilityInspectionStatus.Missing => "NoLocalFileHelp",
                    AvailabilityInspectionStatus.StorageUnavailable => "StorageUnavailable",
                    _ => "Failed",
                };
                await ShowErrorMessageAsync(owner, LocalizationService.Text(key));
            }
        });
        menu.Items.Add(openFolder);

        var copyPath = new MenuFlyoutItem
        {
            Text = LocalizationService.Text("CopyPath"),
            Icon = new FontIcon { Glyph = "\uE8C8" }
        };
        copyPath.Click += (_, _) => RunSafe(owner, () =>
        {
            var path = resolvePath();
            if (string.IsNullOrWhiteSpace(path)) return;
            var textToCopy = copyFolderOnly ? (Path.GetDirectoryName(path) ?? path) : path;
            var package = new DataPackage();
            package.SetText(textToCopy);
            Clipboard.SetContent(package);
            AppToastService.Show($"{LocalizationService.Text("PathCopied")}: {textToCopy}", InfoBarSeverity.Success);
        });
        menu.Items.Add(copyPath);
    }

    private static string? ResolveMovieFilePath(MovieRecord movie)
    {
        if (!string.IsNullOrWhiteSpace(movie.FilePath)) return movie.FilePath;
        if (movie.Id <= 0 || !AppServices.IsAvailable) return null;
        var full = LibraryProjection.ToDetails(
            AppServices.Library.GetMovieDetails(movie.Id),
            AppServices.Personal.GetPersonalSnapshot(movie.Id),
            AppServices.Personal.ListWatchEvents(movie.Id));
        return full.FilePath;
    }

    private static void AddRemove(MenuFlyout menu, FrameworkElement owner, Action? remove, string title, string? listName)
    {
        if (remove is null) return;
        var criticalBrush = ResolveCriticalBrush(owner);
        var item = new MenuFlyoutItem
        {
            Text = LocalizationService.Text("RemoveFromList"),
            Foreground = criticalBrush,
            Icon = new FontIcon { Glyph = "\uE74D", Foreground = criticalBrush }
        };
        item.Click += (_, _) => RunSafe(owner, () =>
        {
            remove();
            var resolvedListName = string.IsNullOrWhiteSpace(listName) ? LocalizationService.Text("MyLists") : listName;
            AppToastService.Show(LocalizationService.Format("RemovedFromListToastFormat", title, resolvedListName), InfoBarSeverity.Informational);
        });
        menu.Items.Add(item);
    }

    private static Brush ResolveCriticalBrush(FrameworkElement owner)
    {
        if (owner.Resources.TryGetValue("SystemFillColorCriticalBrush", out var local) && local is Brush localBrush)
            return localBrush;
        if (Microsoft.UI.Xaml.Application.Current.Resources.TryGetValue("SystemFillColorCriticalBrush", out var app) && app is Brush appBrush)
            return appBrush;
        return new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0x99, 0xA4));
    }

    private static void AddCustomListsSubmenu(MenuFlyout menu, FrameworkElement owner, bool isShow, int id, int? tmdbId, string title, Action? changed)
    {
        var sub = new MenuFlyoutSubItem
        {
            Text = LocalizationService.Text("AddToList"),
            Icon = new FontIcon { Glyph = "\uE8FD" }
        };
        try
        {
            var customLists = AppServices.Personal.ListCustomLists();
            var memberIds = isShow
                ? AppServices.Personal.GetCustomListIdsForShow(id)
                : AppServices.Personal.GetCustomListIdsForMovie(id);
            if (customLists.Count == 0)
            {
                sub.Items.Add(new MenuFlyoutItem { Text = LocalizationService.Text("NoCustomLists"), IsEnabled = false });
            }
            else
            {
                foreach (var list in customLists)
                {
                    var wasMember = memberIds.Contains(list.Id);
                    var entry = new ToggleMenuFlyoutItem { Text = list.Name, IsChecked = wasMember };
                    entry.Click += (_, _) => RunSafe(owner, async () =>
                    {
                        // Target-state: the checked state the user saw decides
                        // add vs remove; if fresh membership already matches
                        // the target, no-op instead of inverting it.
                        var added = !wasMember;
                        var currentMembers = isShow
                            ? AppServices.Personal.GetCustomListIdsForShow(id)
                            : AppServices.Personal.GetCustomListIdsForMovie(id);
                        if (currentMembers.Contains(list.Id) == added)
                        {
                            changed?.Invoke();
                            return;
                        }
                        if (isShow)
                        {
                            if (added) AppServices.Personal.AddShowToCustomList(list.Id, id);
                            else AppServices.Personal.RemoveShowFromCustomList(list.Id, id);
                        }
                        else
                        {
                            if (added) AppServices.Personal.AddMovieToCustomList(list.Id, id);
                            else AppServices.Personal.RemoveMovieFromCustomList(list.Id, id);
                        }
                        changed?.Invoke();
                        AppToastService.Show(
                            LocalizationService.Format(added ? "AddedToListToastFormat" : "RemovedFromListToastFormat", title, list.Name),
                            added ? InfoBarSeverity.Success : InfoBarSeverity.Informational);

                        var resolvedTmdbId = tmdbId ?? (isShow ? AppServices.GetShowTmdbId(id) : AppServices.GetMovieTmdbId(id));
                        if (resolvedTmdbId is > 0 && AppServices.Trakt is { } trakt)
                        {
                            var kind = isShow ? TraktMediaKind.Show : TraktMediaKind.Movie;
                            await trakt.PushCustomListItemAsync(list.Id, kind, resolvedTmdbId.Value, added).ConfigureAwait(false);
                        }
                    });
                    sub.Items.Add(entry);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[MediaCardContextMenu.AddCustomListsSubmenu] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            sub.Items.Add(new MenuFlyoutItem { Text = LocalizationService.Text("NoCustomLists"), IsEnabled = false });
        }

        sub.Items.Add(new MenuFlyoutSeparator());
        var createNewItem = new MenuFlyoutItem
        {
            Text = LocalizationService.Text("NewList"),
            Icon = new FontIcon { Glyph = "\uE710" }
        };
        createNewItem.Click += (_, _) => RunSafe(owner, async () =>
        {
            var name = await PromptNewListNameAsync(owner);
            if (string.IsNullOrWhiteSpace(name)) return;

            TBDMovies.Application.Dto.CustomList created;
            try
            {
                created = AppServices.Personal.CreateCustomList(name);
            }
            catch (DuplicateCustomListNameException)
            {
                await ShowErrorMessageAsync(owner, LocalizationService.Text("DuplicateListName"));
                return;
            }

            if (isShow) AppServices.Personal.AddShowToCustomList(created.Id, id);
            else AppServices.Personal.AddMovieToCustomList(created.Id, id);
            changed?.Invoke();
            AppToastService.Show(
                LocalizationService.Format("AddedToListToastFormat", title, created.Name),
                InfoBarSeverity.Success);

            var resolvedTmdbId = tmdbId ?? (isShow ? AppServices.GetShowTmdbId(id) : AppServices.GetMovieTmdbId(id));
            if (resolvedTmdbId is > 0 && AppServices.Trakt is { } trakt)
            {
                var kind = isShow ? TraktMediaKind.Show : TraktMediaKind.Movie;
                await trakt.PushCustomListItemAsync(created.Id, kind, resolvedTmdbId.Value, true).ConfigureAwait(false);
            }
        });
        sub.Items.Add(createNewItem);

        menu.Items.Add(sub);
    }

    private static async Task<string?> PromptNewListNameAsync(FrameworkElement owner)
    {
        if (owner.XamlRoot is null) return null;
        var input = new TextBox
        {
            PlaceholderText = LocalizationService.Text("ListNamePlaceholder")
        };
        if (Microsoft.UI.Xaml.Application.Current.Resources.TryGetValue("FormInputTextBoxStyle", out var styleObj) && styleObj is Style style)
        {
            input.Style = style;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = owner.XamlRoot,
            FlowDirection = LocalizationService.FlowDirection,
            RequestedTheme = owner.ActualTheme,
            Title = LocalizationService.Text("NewList"),
            Content = input,
            PrimaryButtonText = LocalizationService.Text("Save"),
            CloseButtonText = LocalizationService.Text("Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
        };
        input.TextChanged += (_, _) =>
            dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(input.Text);

        if (await ContentDialogCoordinator.ShowAsync(dialog) != ContentDialogResult.Primary)
        {
            return null;
        }

        var trimmed = input.Text?.Trim();
        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }

    private static void AddSeparatorIfNeeded(MenuFlyout menu)
    {
        if (menu.Items.Count > 0 && menu.Items[^1] is not MenuFlyoutSeparator)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
        }
    }

    /// <summary>
    /// Queues one favorite/watchlist/exclude click behind every earlier
    /// card click (review 2026-12-31 MUST-FIX 4), preserving click order
    /// for the local write, feedback, tmdb resolve and pending
    /// registration. Called on the UI thread in click order; the action
    /// itself runs on the thread pool, so UI feedback goes through
    /// <see cref="PostCardFeedback"/>. An error in one click is contained
    /// here (error dialog, as RunSafe did) and never faults the chain or
    /// blocks the next click.
    /// </summary>
    private static void QueueCardAction(FrameworkElement owner, DispatcherQueue? dispatcher, Func<Task> action)
    {
        lock (CardActionChainLock)
        {
            _cardActionChain = _cardActionChain
                .ContinueWith(
                    async _ =>
                    {
                        try { await action().ConfigureAwait(false); }
                        catch (Exception error) { PostCardError(owner, dispatcher, error); }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.None,
                    TaskScheduler.Default)
                .Unwrap();
        }
    }

    /// <summary>
    /// Queues a registered click's Trakt push behind every earlier card
    /// push, in click order. Separate from the action chain so network
    /// latency never delays the next click's local write/feedback; the
    /// pending registration already landed in click order, so a push
    /// overtaken by a newer click is superseded inside TraktSyncService
    /// instead of landing after it. The push stays bound to the Trakt
    /// account current at click time (TV page pattern): disconnecting
    /// and reconnecting a different account while it waits must not
    /// receive this click's push. Push errors are contained per click.
    /// </summary>
    private static void QueueCardTraktPush(
        FrameworkElement owner, DispatcherQueue? dispatcher, string? boundAccountId, Func<Task> push)
    {
        lock (CardTraktPushChainLock)
        {
            _cardTraktPushChain = _cardTraktPushChain
                .ContinueWith(
                    async _ =>
                    {
                        if (!TraktAccountStillBound(boundAccountId))
                        {
                            Trace.WriteLine(
                                "[MediaCardContextMenu] Dropping queued Trakt push: account changed since the click.");
                            return;
                        }

                        try { await push().ConfigureAwait(false); }
                        catch (Exception error) { PostCardError(owner, dispatcher, error); }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.None,
                    TaskScheduler.Default)
                .Unwrap();
        }
    }

    /// <summary>
    /// Marshals a click's changed-callback + toast back to the UI thread
    /// (the action chain runs on the thread pool). Dispatcher FIFO keeps
    /// feedback in click order; a throwing callback surfaces as the same
    /// error dialog RunSafe showed instead of escaping the dispatcher.
    /// </summary>
    private static void PostCardFeedback(FrameworkElement owner, DispatcherQueue? dispatcher, Action feedback)
    {
        void Run()
        {
            try { feedback(); }
            catch (Exception error) { _ = ShowErrorAsync(owner, error); }
        }

        if (dispatcher is null)
        {
            Trace.WriteLine("[MediaCardContextMenu] Card feedback dropped: owner has no dispatcher.");
            return;
        }

        if (dispatcher.HasThreadAccess)
        {
            Run();
        }
        else if (!dispatcher.TryEnqueue(Run))
        {
            Trace.WriteLine("[MediaCardContextMenu] Card feedback dropped: dispatcher is shutting down.");
        }
    }

    private static void PostCardError(FrameworkElement owner, DispatcherQueue? dispatcher, Exception error)
    {
        Trace.WriteLine(
            $"[MediaCardContextMenu] Card action failed: {error.GetType().Name}: {error.Message.Replace('\r', ' ').Replace('\n', ' ')}");
        if (dispatcher is null)
        {
            return;
        }

        if (dispatcher.HasThreadAccess)
        {
            _ = ShowErrorAsync(owner, error);
        }
        else
        {
            dispatcher.TryEnqueue(() => _ = ShowErrorAsync(owner, error));
        }
    }

    /// <summary>Trakt account identity at click time, for push binding.</summary>
    private static string? CaptureTraktAccountId()
    {
        try
        {
            var state = AppServices.Trakt?.GetSyncState();
            return state?.CurrentAccountId
                ?? state?.AuthState.AccountId
                ?? state?.LastAccountId;
        }
        catch (Exception ex)
        {
            Trace.WriteLine(
                $"[MediaCardContextMenu] Trakt account capture failed: {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            return null;
        }
    }

    /// <summary>
    /// True when a click bound to <paramref name="boundAccountId"/> may
    /// still register/push. Mirrors the TV page: unknown identity at
    /// click time keeps the service's own binding; a connected-but-
    /// unverified account (fresh reconnect, identity not yet known) is
    /// ambiguous and drops the push; RequiresReconnect/disconnected with
    /// the bound account as LastAccountId may proceed because the push
    /// then only queues a pending action, never sends.
    /// </summary>
    private static bool TraktAccountStillBound(string? boundAccountId)
    {
        if (string.IsNullOrWhiteSpace(boundAccountId))
        {
            return true;
        }

        var state = AppServices.Trakt?.GetSyncState();
        if (state is null)
        {
            return false;
        }

        var currentAccountId = state.CurrentAccountId ?? state.AuthState.AccountId;
        if (!string.IsNullOrWhiteSpace(currentAccountId))
        {
            return string.Equals(currentAccountId, boundAccountId, StringComparison.Ordinal);
        }

        if (state.AuthState.IsConnected)
        {
            return false;
        }

        return string.Equals(state.LastAccountId, boundAccountId, StringComparison.Ordinal);
    }

    /// <summary>
    /// Click-time pending registration (review 2026-12-28 R1): context-menu
    /// pushes used to run unregistered, so a Library batch registration for
    /// the same item suppressed their offline pending row and the click was
    /// lost. Registering first gives this click its sequence in the
    /// latest-click-wins ordering and a durable pending row if the app
    /// exits before the push lands. Failure is logged, not fatal: the push
    /// itself queues offline when unregistered.
    /// </summary>
    private static void RegisterPendingQuietly(ITraktUiActions trakt, Action<TraktSyncService> register)
    {
        if (trakt is not TraktSyncService service)
        {
            return;
        }

        try
        {
            register(service);
        }
        catch (Exception ex)
        {
            TBDMovies.Application.Diagnostics.AppDiagnosticsLog.Record(
                "MediaCardContextMenu", $"Trakt pending registration failed: {ex.Message}");
        }
    }

    private static void RunSafe(FrameworkElement owner, Action action)
    {
        try { action(); }
        catch (Exception error) { _ = ShowErrorAsync(owner, error); }
    }

    private static async void RunSafe(FrameworkElement owner, Func<Task> asyncAction)
    {
        try
        {
            await asyncAction().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            var dq = owner.DispatcherQueue;
            if (dq is null)
            {
                return;
            }

            if (dq.HasThreadAccess)
            {
                _ = ShowErrorAsync(owner, error);
            }
            else
            {
                dq.TryEnqueue(() => _ = ShowErrorAsync(owner, error));
            }
        }
    }

    private static async Task ShowErrorAsync(FrameworkElement owner, Exception error) =>
        await ShowErrorMessageAsync(owner, MetadataErrorText.For(error));

    // Audit 2026-12-30 (C-S1): known, already-localized messages must reach
    // the dialog as-is. Wrapping them in InvalidOperationException made
    // MetadataErrorText render the generic "unexpected error" instead, so
    // actionable guidance (e.g. PlaybackActivityNotSaved) never displayed.
    private static async Task ShowErrorMessageAsync(FrameworkElement owner, string message)
    {
        if (owner.XamlRoot is null) return;
        var dialog = new ContentDialog
        {
            XamlRoot = owner.XamlRoot,
            Title = LocalizationService.Text("Failed"),
            Content = message,
            CloseButtonText = LocalizationService.Text("Close"),
            FlowDirection = LocalizationService.FlowDirection,
        };
        try { await ContentDialogCoordinator.ShowAsync(dialog); } catch { }
    }

    private static void AddOpenDetailsItem(MenuFlyout menu, Action onOpen)
    {
        var item = new MenuFlyoutItem
        {
            Text = LocalizationService.Text("OpenDetails"),
            Icon = new FontIcon { Glyph = "\uE946" }
        };
        item.Click += (_, _) => onOpen();
        menu.Items.Add(item);
    }

    private static void AddQuickRateSubmenu(MenuFlyout menu, FrameworkElement owner, string mediaKind,
        int mediaId, int? tmdbId, Action? changed)
    {
        if (mediaId <= 0 || !AppServices.IsAvailable) return;

        int? currentRating = AppServices.GetPersonalRatingsByKind(mediaKind).TryGetValue(mediaId, out var existing)
            ? existing
            : null;
        var sub = new MenuFlyoutSubItem
        {
            Text = LocalizationService.Text("QuickRate"),
            Icon = new FontIcon { Glyph = "\uE734" }
        };

        for (int score = 1; score <= 10; score++)
        {
            int captured = score;
            var item = new ToggleMenuFlyoutItem
            {
                Text = LocalizationService.Digits(LocalizationService.Format("PersonalRatingFormat", RatingFlyoutHelper.FormatFiveScaleValue(captured))),
                IsChecked = currentRating == captured
            };
            item.Click += (_, _) => PersistQuickRating(owner, mediaKind, mediaId, tmdbId, captured, changed);
            sub.Items.Add(item);
        }

        if (currentRating.HasValue)
        {
            sub.Items.Add(new MenuFlyoutSeparator());
            var clear = new MenuFlyoutItem { Text = LocalizationService.Text("ClearRating") };
            clear.Click += (_, _) => PersistQuickRating(owner, mediaKind, mediaId, tmdbId, null, changed);
            sub.Items.Add(clear);
        }

        menu.Items.Add(sub);
    }

    private static void PersistQuickRating(FrameworkElement owner, string mediaKind, int mediaId,
        int? tmdbId, int? rating, Action? changed)
    {
        RunSafe(owner, async () =>
        {
            AppServices.SetPersonalRating(mediaKind, mediaId, rating);
            changed?.Invoke();

            if (tmdbId is > 0 && AppServices.Trakt is { } trakt)
            {
                var auth = trakt.GetSyncState().AuthState;
                if (auth.IsConnected || auth.RequiresReconnect)
                {
                    var ratedAt = DateTimeOffset.UtcNow;
                    var id = tmdbId.Value;
                    if (string.Equals(mediaKind, "MOVIE", StringComparison.Ordinal))
                    {
                        RegisterPendingQuietly(trakt, service =>
                            service.RegisterPendingMovieRating(id, rating, ratedAt));
                        await trakt.PushMovieRatingAsync(id, rating, ratedAt).ConfigureAwait(false);
                    }
                    else if (string.Equals(mediaKind, "SHOW", StringComparison.Ordinal))
                    {
                        RegisterPendingQuietly(trakt, service =>
                            service.RegisterPendingShowRating(id, rating, ratedAt));
                        await trakt.PushShowRatingAsync(id, rating, ratedAt).ConfigureAwait(false);
                    }
                }
            }
        });
    }

    private static int? ResolveTmdbId(int id, string? externalId, int? explicitTmdbId, bool isShow)
    {
        if (explicitTmdbId is > 0) return explicitTmdbId;
        if (!string.IsNullOrWhiteSpace(externalId) && int.TryParse(externalId, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
            return parsed;
        if (id > 0 && AppServices.IsAvailable)
            return isShow ? AppServices.GetShowTmdbId(id) : AppServices.GetMovieTmdbId(id);
        return null;
    }

    private static void AddExternalLinks(MenuFlyout menu, bool isShow, int? tmdbId)
    {
        if (tmdbId is not > 0) return;

        var tmdbItem = new MenuFlyoutItem
        {
            Text = LocalizationService.Text("OpenOnTmdb"),
            Icon = new FontIcon { Glyph = "\uE8A7" }
        };
        var tmdbUrl = isShow
            ? $"https://www.themoviedb.org/tv/{tmdbId.Value}"
            : $"https://www.themoviedb.org/movie/{tmdbId.Value}";
        tmdbItem.Click += (_, _) => _ = Windows.System.Launcher.LaunchUriAsync(new Uri(tmdbUrl));
        menu.Items.Add(tmdbItem);

        if (!isShow)
        {
            var lbItem = new MenuFlyoutItem
            {
                Text = LocalizationService.Text("OpenOnLetterboxd"),
                Icon = new FontIcon { Glyph = "\uE8A7" }
            };
            var lbUrl = $"https://letterboxd.com/tmdb/{tmdbId.Value}";
            lbItem.Click += (_, _) => _ = Windows.System.Launcher.LaunchUriAsync(new Uri(lbUrl));
            menu.Items.Add(lbItem);
        }
    }
}
