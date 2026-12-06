using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TBDMovies.Application.Playback;
using TBDMovies.Application.Trakt;
using TBDMovies.Domain.Library.Personal;
using TBDMovies.UI.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;

namespace TBDMovies.UI.Services;

/// <summary>One context menu implementation shared by every media card surface.</summary>
public static class MediaCardContextMenu
{
    public static bool ShowForContext(FrameworkElement owner, ContextRequestedEventArgs e,
        bool horizontalMovies = false, Action? onChanged = null, Action? removeFromList = null,
        Action<MovieRecord>? onOpenMovie = null, Action<TVShowRecord>? onOpenShow = null)
    {
        var source = ResolveSource(owner, e);
        if (source is null) return false;
        var point = e.TryGetPosition(owner, out var position) ? position : new Windows.Foundation.Point();
        var menu = new MenuFlyout();
        try
        {
            switch (source)
            {
                case MovieRecord movie: BuildMovieMenu(menu, owner, movie, horizontalMovies, onChanged, removeFromList, onOpenMovie: onOpenMovie); break;
                case ShowCardItem show: BuildShowMenu(menu, owner, show, horizontalMovies, onChanged, removeFromList, onOpenShow: onOpenShow); break;
                case LibraryCardItem card when card.Movie is { } movie: BuildMovieMenu(menu, owner, movie, horizontalMovies, onChanged, removeFromList, onOpenMovie: onOpenMovie); break;
                case LibraryCardItem card when card.Show is { } show:
                    BuildShowRecordMenu(menu, owner, show, card.PosterSource, card.Title, null, onChanged, removeFromList, onOpenShow); break;
                case ListMediaItem list when list.Movie is { } movie: BuildMovieMenu(menu, owner, movie, horizontalMovies, onChanged, removeFromList, list.TmdbId, onOpenMovie); break;
                case ListMediaItem list when list.Show is { } show:
                    BuildShowRecordMenu(menu, owner, show, list.PosterSource, list.Title, list.TmdbId, onChanged, removeFromList, onOpenShow); break;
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
        bool horizontal, Action? changed, Action? remove, int? explicitTmdbId = null, Action<MovieRecord>? onOpenMovie = null)
    {
        AddImageItem(menu, owner, horizontal ? movie.HorizontalArtworkSource ?? movie.PosterSource : movie.PosterSource, movie.Title);
        if (onOpenMovie is not null)
            AddOpenDetailsItem(menu, () => onOpenMovie(movie));
        AddExternalLinks(menu, isShow: false, ResolveTmdbId(movie.Id, movie.ExternalId, explicitTmdbId, isShow: false));
        if (movie.Id <= 0)
        {
            AddRemove(menu, remove);
            return;
        }
        BuildMovieActions(menu, owner, movie, changed);
        AddRemove(menu, remove);
    }

    private static void BuildShowMenu(MenuFlyout menu, FrameworkElement owner, ShowCardItem card,
        bool horizontal, Action? changed, Action? remove, Action<TVShowRecord>? onOpenShow = null)
    {
        var show = card.Show;
        var artwork = horizontal ? card.HorizontalArtworkSource ?? card.PosterSource : card.PosterSource;
        BuildShowRecordMenu(menu, owner, show, artwork, card.Title, null, changed, remove, onOpenShow);
    }

    private static void BuildShowRecordMenu(MenuFlyout menu, FrameworkElement owner, TVShowRecord show,
        ImageSource? artwork, string title, int? explicitTmdbId, Action? changed, Action? remove, Action<TVShowRecord>? onOpenShow)
    {
        AddImageItem(menu, owner, artwork, title);
        if (onOpenShow is not null)
            AddOpenDetailsItem(menu, () => onOpenShow(show));
        AddExternalLinks(menu, isShow: true, ResolveTmdbId(show.Id, show.ExternalId, explicitTmdbId, isShow: true));
        if (show.Id <= 0)
        {
            AddRemove(menu, remove);
            return;
        }
        BuildShowActions(menu, owner, show, changed);
        AddRemove(menu, remove);
    }

    private static void BuildUpcomingMenu(MenuFlyout menu, FrameworkElement owner, UpcomingEpisodeCardRecord upcoming,
        Action? changed, Action<TVShowRecord>? onOpenShow)
    {
        AddImageItem(menu, owner, upcoming.ArtworkSource, upcoming.ShowTitle);
        if (upcoming.ShowId > 0)
        {
            AddExternalLinks(menu, isShow: true, ResolveTmdbId(upcoming.ShowId, null, null, isShow: true));
            try
            {
                var show = TvProjection.ToDetails(AppServices.Tv.GetShowDetails(upcoming.ShowId));
                if (onOpenShow is not null)
                    AddOpenDetailsItem(menu, () => onOpenShow(show));
                BuildShowActions(menu, owner, show, changed);
                return;
            }
            catch { }
        }

        if (onOpenShow is not null)
        {
            var fallback = new TVShowRecord(upcoming.ShowId, upcoming.ShowTitle, upcoming.ShowYear ?? 0,
                Array.Empty<string>(), string.Empty, Array.Empty<SeasonRecord>());
            AddOpenDetailsItem(menu, () => onOpenShow(fallback));
        }
    }

    private static void BuildActivityMenu(MenuFlyout menu, FrameworkElement owner, HomeActivityCard card, Action? changed,
        Action<MovieRecord>? onOpenMovie, Action<TVShowRecord>? onOpenShow)
    {
        AddImageItem(menu, owner, card.ArtworkSource ?? card.PosterSource, card.Title);
        if (card.MovieId is int movieId)
        {
            AddExternalLinks(menu, isShow: false, ResolveTmdbId(movieId, null, null, isShow: false));
            try
            {
                var movie = LibraryProjection.ToCard(AppServices.Library.GetMovieItem(movieId));
                if (onOpenMovie is not null) AddOpenDetailsItem(menu, () => onOpenMovie(movie));
                BuildMovieActions(menu, owner, movie, changed);
            }
            catch { }
        }
        else if (card.ShowId is int showId)
        {
            AddExternalLinks(menu, isShow: true, ResolveTmdbId(showId, null, null, isShow: true));
            try
            {
                var show = TvProjection.ToDetails(AppServices.Tv.GetShowDetails(showId));
                if (onOpenShow is not null) AddOpenDetailsItem(menu, () => onOpenShow(show));
                BuildShowActions(menu, owner, show, changed);
            }
            catch { }
        }
    }

    private static void BuildHistoryMenu(MenuFlyout menu, FrameworkElement owner, WatchHistoryCardRecord card, Action? changed,
        Action<MovieRecord>? onOpenMovie, Action<TVShowRecord>? onOpenShow)
    {
        AddImageItem(menu, owner, card.ArtworkSource, card.Title);
        if (!card.IsAvailable) return;
        if (card.MediaKind == WatchEventMediaKind.Movie && card.MovieId is int movieId)
        {
            AddExternalLinks(menu, isShow: false, ResolveTmdbId(movieId, null, null, isShow: false));
            try
            {
                var movie = LibraryProjection.ToCard(AppServices.Library.GetMovieItem(movieId));
                if (onOpenMovie is not null) AddOpenDetailsItem(menu, () => onOpenMovie(movie));
                BuildMovieActions(menu, owner, movie, changed);
            }
            catch { }
        }
        else if (card.MediaKind == WatchEventMediaKind.Episode && card.ShowId is int showId)
        {
            AddExternalLinks(menu, isShow: true, ResolveTmdbId(showId, null, null, isShow: true));
            try
            {
                var show = TvProjection.ToDetails(AppServices.Tv.GetShowDetails(showId));
                if (onOpenShow is not null) AddOpenDetailsItem(menu, () => onOpenShow(show));
                BuildShowActions(menu, owner, show, changed);
            }
            catch { }
        }
    }

    private static void BuildMovieActions(MenuFlyout menu, FrameworkElement owner, MovieRecord movie, Action? changed)
    {
        AddMovieQuickActions(menu, owner, movie, changed);
        var state = AppServices.Personal.GetPersonalSnapshot(movie.Id);
        var fav = new ToggleMenuFlyoutItem
        {
            Text = LocalizationService.Text(state.Preference == PersonalPreference.Liked ? "InFavorites" : "AddToFavorites"),
            IsChecked = state.Preference == PersonalPreference.Liked,
            Icon = new FontIcon { Glyph = state.Preference == PersonalPreference.Liked ? "\uEB52" : "\uEB51" }
        };
        fav.Click += (_, _) => RunSafe(owner, async () =>
        {
            var willBeLiked = state.Preference != PersonalPreference.Liked;
            if (state.Preference == PersonalPreference.Liked) AppServices.Personal.ClearPersonalPreference(movie.Id);
            else AppServices.Personal.SetPersonalPreference(movie.Id, PersonalPreference.Liked);
            changed?.Invoke();

            var tmdbId = AppServices.GetMovieTmdbId(movie.Id);
            if (tmdbId is > 0 && AppServices.Trakt is { } trakt)
            {
                await trakt.PushMovieFavoriteAsync(tmdbId.Value, willBeLiked).ConfigureAwait(false);
            }
        });
        menu.Items.Add(fav);
        var watch = new MenuFlyoutItem
        {
            Text = LocalizationService.Text(state.Watchlisted ? "RemoveFromWatchlist" : "AddToWatchlist"),
            Icon = new FontIcon { Glyph = "\uE728" }
        };
        watch.Click += (_, _) => RunSafe(owner, async () =>
        {
            var willBeWatchlisted = !state.Watchlisted;
            if (state.Watchlisted) AppServices.Personal.RemoveFromWatchlist(movie.Id);
            else AppServices.Personal.AddToWatchlist(movie.Id);
            changed?.Invoke();

            var tmdbId = AppServices.GetMovieTmdbId(movie.Id);
            if (tmdbId is > 0 && AppServices.Trakt is { } trakt)
            {
                await trakt.PushMovieWatchlistAsync(tmdbId.Value, willBeWatchlisted).ConfigureAwait(false);
            }
        });
        menu.Items.Add(watch);
        var excluded = new ToggleMenuFlyoutItem
        {
            Text = LocalizationService.Text("Exclude"),
            IsChecked = state.Preference == PersonalPreference.Blacklisted,
            Icon = new FontIcon { Glyph = "\uE711" }
        };
        excluded.Click += (_, _) => RunSafe(owner, () =>
        {
            if (state.Preference == PersonalPreference.Blacklisted)
                AppServices.Personal.ClearPersonalPreference(movie.Id);
            else
                AppServices.Personal.SetPersonalPreference(movie.Id, PersonalPreference.Blacklisted);
            changed?.Invoke();
            return Task.CompletedTask;
        });
        menu.Items.Add(excluded);
        AddQuickRateSubmenu(menu, owner, "MOVIE", movie.Id, ResolveTmdbId(movie.Id, movie.ExternalId, null, isShow: false), changed);
        AddMovieLists(menu, owner, movie.Id, changed);
    }

    private static void BuildShowActions(MenuFlyout menu, FrameworkElement owner, TVShowRecord show, Action? changed)
    {
        AddShowQuickActions(menu, owner, show, changed);
        var state = AppServices.ShowPersonal.GetState(show.Id);
        var fav = new ToggleMenuFlyoutItem
        {
            Text = LocalizationService.Text(state.IsFavorite ? "InFavorites" : "AddToFavorites"),
            IsChecked = state.IsFavorite,
            Icon = new FontIcon { Glyph = state.IsFavorite ? "\uEB52" : "\uEB51" }
        };
        fav.Click += (_, _) => RunSafe(owner, async () =>
        {
            var willBeFavorite = !state.IsFavorite;
            AppServices.ShowPersonal.SetFavorite(show.Id, willBeFavorite);
            changed?.Invoke();

            var tmdbId = AppServices.GetShowTmdbId(show.Id);
            if (tmdbId is > 0 && AppServices.Trakt is { } trakt)
            {
                await trakt.PushShowFavoriteAsync(tmdbId.Value, willBeFavorite).ConfigureAwait(false);
            }
        });
        menu.Items.Add(fav);
        var watch = new MenuFlyoutItem
        {
            Text = LocalizationService.Text(state.WatchLater ? "RemoveFromWatchlist" : "AddToWatchlist"),
            Icon = new FontIcon { Glyph = "\uE728" }
        };
        watch.Click += (_, _) => RunSafe(owner, async () =>
        {
            var willBeWatchLater = !state.WatchLater;
            AppServices.ShowPersonal.SetWatchLater(show.Id, willBeWatchLater);
            changed?.Invoke();

            var tmdbId = AppServices.GetShowTmdbId(show.Id);
            if (tmdbId is > 0 && AppServices.Trakt is { } trakt)
            {
                await trakt.PushShowWatchlistAsync(tmdbId.Value, willBeWatchLater).ConfigureAwait(false);
            }
        });
        menu.Items.Add(watch);
        AddQuickRateSubmenu(menu, owner, "SHOW", show.Id, ResolveTmdbId(show.Id, show.ExternalId, null, isShow: true), changed);
        AddShowLists(menu, owner, show.Id, changed);
    }

    private static void AddMovieQuickActions(MenuFlyout menu, FrameworkElement owner, MovieRecord movie, Action? changed)
    {
        if (movie.HasLocalFile)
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
                if (!started)
                {
                    var result = await AppServices.PlayMediaFileAsync(fullMovie.FilePath, CancellationToken.None);
                    if (result.Status != TBDMovies.Domain.Library.Availability.AvailabilityInspectionStatus.Present || !string.IsNullOrWhiteSpace(result.ErrorCode))
                    {
                        await ShowErrorAsync(owner, new InvalidOperationException(
                            string.IsNullOrWhiteSpace(result.ErrorCode) ? LocalizationService.Text("PlaybackFailed") : LocalizationService.Text(result.ErrorCode)));
                    }
                }
            });
            menu.Items.Add(play);
        }

        var watchEvents = AppServices.Personal.ListWatchEvents(movie.Id);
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
                foreach (var ev in watchEvents)
                {
                    AppServices.Personal.RemoveWatchEvent(ev.Id);
                }
            }
            else
            {
                AppServices.Personal.RecordWatch(movie.Id);
            }
            changed?.Invoke();

            var tmdbId = AppServices.GetMovieTmdbId(movie.Id);
            if (tmdbId is > 0 && AppServices.Trakt is { } trakt)
            {
                await trakt.PushMovieWatchedAsync(tmdbId.Value, DateTimeOffset.UtcNow, willBeWatched).ConfigureAwait(false);
            }
        });
        menu.Items.Add(markWatched);
    }

    private static void AddShowQuickActions(MenuFlyout menu, FrameworkElement owner, TVShowRecord show, Action? changed)
    {
        var details = show.Seasons.Count > 0 ? show : TvProjection.ToDetails(AppServices.Tv.GetShowDetails(show.Id));
        if (details.NextPlayableEpisode is { } next && next.Episode.FilePath is { Length: > 0 } path)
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
                if (!started)
                {
                    var result = await AppServices.PlayMediaFileAsync(path, CancellationToken.None);
                    if (result.Status != TBDMovies.Domain.Library.Availability.AvailabilityInspectionStatus.Present || !string.IsNullOrWhiteSpace(result.ErrorCode))
                    {
                        await ShowErrorAsync(owner, new InvalidOperationException(
                            string.IsNullOrWhiteSpace(result.ErrorCode) ? LocalizationService.Text("PlaybackFailed") : LocalizationService.Text(result.ErrorCode)));
                    }
                }
            });
            menu.Items.Add(playNext);
        }

        if (details.EpisodeCount > 0)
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
                    AppServices.WatchHistory.RecordShowWatch(show.Id);
                }
                else
                {
                    foreach (var season in details.Seasons)
                    {
                        AppServices.WatchHistory.RemoveSeasonWatch(show.Id, season.Number);
                    }
                }
                changed?.Invoke();

                var tmdbId = AppServices.GetShowTmdbId(show.Id);
                if (tmdbId is > 0 && AppServices.Trakt is { } trakt)
                {
                    await trakt.PushShowWatchedAsync(tmdbId.Value, DateTimeOffset.UtcNow, willBeWatched).ConfigureAwait(false);
                }
            });
            menu.Items.Add(markWatched);
        }
    }

    private static void AddImageItem(MenuFlyout menu, FrameworkElement owner, ImageSource? source, string title)
    {
        var item = new MenuFlyoutItem
        {
            Text = LocalizationService.Text("ViewImage"),
            IsEnabled = source is not null,
            Icon = new FontIcon { Glyph = "\uE91B" }
        };
        item.Click += async (_, _) => { try { if (source is not null) await ArtworkViewer.ShowAsync(owner, source, title); } catch (Exception error) { await ShowErrorAsync(owner, error); } };
        menu.Items.Add(item);
    }

    private static void AddRemove(MenuFlyout menu, Action? remove)
    {
        if (remove is null) return;
        var item = new MenuFlyoutItem
        {
            Text = LocalizationService.Text("RemoveFromList"),
            Icon = new FontIcon { Glyph = "\uE74D" }
        };
        item.Click += (_, _) => remove();
        menu.Items.Add(item);
    }

    private static void AddMovieLists(MenuFlyout menu, FrameworkElement owner, int id, Action? changed)
    {
        var sub = new MenuFlyoutSubItem
        {
            Text = LocalizationService.Text("AddToList"),
            Icon = new FontIcon { Glyph = "\uE8FD" }
        };
        try
        {
            var customLists = AppServices.Personal.ListCustomLists();
            var memberIds = AppServices.Personal.GetCustomListIdsForMovie(id);
            if (customLists.Count == 0)
            {
                sub.Items.Add(new MenuFlyoutItem { Text = LocalizationService.Text("NoCustomLists"), IsEnabled = false });
            }
            else
            {
                foreach (var list in customLists)
                {
                    var entry = new ToggleMenuFlyoutItem { Text = list.Name, IsChecked = memberIds.Contains(list.Id) };
                    entry.Click += (_, _) => RunSafe(owner, async () =>
                    {
                        var isMember = AppServices.Personal.GetCustomListIdsForMovie(id).Contains(list.Id);
                        if (isMember)
                            AppServices.Personal.RemoveMovieFromCustomList(list.Id, id);
                        else
                            AppServices.Personal.AddMovieToCustomList(list.Id, id);
                        changed?.Invoke();

                        var tmdbId = AppServices.GetMovieTmdbId(id);
                        if (tmdbId is > 0 && AppServices.Trakt is { } trakt)
                        {
                            await trakt.PushCustomListItemAsync(list.Id, TraktMediaKind.Movie, tmdbId.Value, !isMember).ConfigureAwait(false);
                        }
                    });
                    sub.Items.Add(entry);
                }
            }
        }
        catch (Exception)
        {
            sub.Items.Add(new MenuFlyoutItem { Text = LocalizationService.Text("NoCustomLists"), IsEnabled = false });
        }

        menu.Items.Add(sub);
    }

    private static void AddShowLists(MenuFlyout menu, FrameworkElement owner, int id, Action? changed)
    {
        var sub = new MenuFlyoutSubItem
        {
            Text = LocalizationService.Text("AddToList"),
            Icon = new FontIcon { Glyph = "\uE8FD" }
        };
        try
        {
            var customLists = AppServices.Personal.ListCustomLists();
            var memberIds = AppServices.Personal.GetCustomListIdsForShow(id);
            if (customLists.Count == 0)
            {
                sub.Items.Add(new MenuFlyoutItem { Text = LocalizationService.Text("NoCustomLists"), IsEnabled = false });
            }
            else
            {
                foreach (var list in customLists)
                {
                    var entry = new ToggleMenuFlyoutItem { Text = list.Name, IsChecked = memberIds.Contains(list.Id) };
                    entry.Click += (_, _) => RunSafe(owner, async () =>
                    {
                        var isMember = AppServices.Personal.GetCustomListIdsForShow(id).Contains(list.Id);
                        if (isMember)
                            AppServices.Personal.RemoveShowFromCustomList(list.Id, id);
                        else
                            AppServices.Personal.AddShowToCustomList(list.Id, id);
                        changed?.Invoke();

                        var tmdbId = AppServices.GetShowTmdbId(id);
                        if (tmdbId is > 0 && AppServices.Trakt is { } trakt)
                        {
                            await trakt.PushCustomListItemAsync(list.Id, TraktMediaKind.Show, tmdbId.Value, !isMember).ConfigureAwait(false);
                        }
                    });
                    sub.Items.Add(entry);
                }
            }
        }
        catch (Exception)
        {
            sub.Items.Add(new MenuFlyoutItem { Text = LocalizationService.Text("NoCustomLists"), IsEnabled = false });
        }

        menu.Items.Add(sub);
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

    private static async Task ShowErrorAsync(FrameworkElement owner, Exception error)
    {
        if (owner.XamlRoot is null) return;
        var dialog = new ContentDialog
        {
            XamlRoot = owner.XamlRoot,
            Title = LocalizationService.Text("Failed"),
            Content = MetadataErrorText.For(error),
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
            Icon = new FontIcon { Glyph = "\uE8A7" }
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
                Text = LocalizationService.Digits(captured.ToString(System.Globalization.CultureInfo.InvariantCulture)),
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
                    if (string.Equals(mediaKind, "MOVIE", StringComparison.Ordinal))
                        await trakt.PushMovieRatingAsync(tmdbId.Value, rating, ratedAt).ConfigureAwait(false);
                    else if (string.Equals(mediaKind, "SHOW", StringComparison.Ordinal))
                        await trakt.PushShowRatingAsync(tmdbId.Value, rating, ratedAt).ConfigureAwait(false);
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

internal static class ArtworkViewer
{
    public static async Task ShowAsync(FrameworkElement owner, ImageSource source, string title)
    {
        if (owner.XamlRoot is not { } root) return;
        // Decode the actual asset independently of the card's rendering/decode hints.
        var original = source is BitmapImage { UriSource: { } uri } ? new BitmapImage(uri) : source;
        var image = new Image { Source = original, Stretch = Stretch.Uniform, FlowDirection = FlowDirection.LeftToRight };
        var content = new Border { Child = image, RequestedTheme = owner.ActualTheme, Style = FindStyle<Border>(owner, "ArtworkViewerCanvasStyle") };
        var presenter = new Style(typeof(FlyoutPresenter)) { BasedOn = FindStyle<FlyoutPresenter>(owner, "ArtworkViewerPresenterStyle") };
        presenter.Setters.Add(new Setter(FrameworkElement.RequestedThemeProperty, owner.ActualTheme));
        presenter.Setters.Add(new Setter(FrameworkElement.FlowDirectionProperty, LocalizationService.FlowDirection));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(image, title);
        var viewer = new Flyout { Content = content, Placement = FlyoutPlacementMode.Full, FlyoutPresenterStyle = presenter, LightDismissOverlayMode = LightDismissOverlayMode.On };
        FlyoutPresenter? surface = null;
        var frame = 2 / root.RasterizationScale; // Two physical pixels on every monitor.
        presenter.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(frame)));
        void Resize()
        {
            frame = 2 / root.RasterizationScale;
            var bitmap = original as BitmapSource;
            if (bitmap is null || bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0)
                bitmap = source as BitmapSource;
            var size = ArtworkViewerLayout.Fit(root.Size.Width, root.Size.Height,
                bitmap?.PixelWidth ?? 0, bitmap?.PixelHeight ?? 0);
            image.Width = content.Width = size.Width;
            image.Height = content.Height = size.Height;
            // Full placement centers the flyout but also stretches its presenter. Bound the
            // presenter itself, not only its child, so its frame hugs the original image.
            if (surface is not null)
            {
                surface.Width = surface.MaxWidth = size.Width + frame * 2;
                surface.Height = surface.MaxHeight = size.Height + frame * 2;
                surface.BorderThickness = new Thickness(frame);
            }
        }
        void OnOpened(object? sender, object args)
        {
            for (DependencyObject? parent = content; parent is not null; parent = VisualTreeHelper.GetParent(parent))
                if (parent is FlyoutPresenter found) { surface = found; break; }
            Resize();
        }
        // Also constrain the initial Full-placement pass, before the presenter is in the tree.
        var initial = ArtworkViewerLayout.Fit(root.Size.Width, root.Size.Height,
            (source as BitmapSource)?.PixelWidth ?? 0, (source as BitmapSource)?.PixelHeight ?? 0);
        presenter.Setters.Add(new Setter(FrameworkElement.MaxWidthProperty, initial.Width + frame * 2));
        presenter.Setters.Add(new Setter(FrameworkElement.MaxHeightProperty, initial.Height + frame * 2));
        var closed = new TaskCompletionSource<bool>();
        viewer.Closed += (_, _) => closed.TrySetResult(true);
        TypedEventHandler<XamlRoot, XamlRootChangedEventArgs> rootChanged = (_, _) => Resize();
        RoutedEventHandler imageOpened = (_, _) => Resize();
        root.Changed += rootChanged; image.ImageOpened += imageOpened; viewer.Opened += OnOpened;
        try { Resize(); viewer.ShowAt(owner); await closed.Task; }
        finally { root.Changed -= rootChanged; image.ImageOpened -= imageOpened; viewer.Opened -= OnOpened; }
    }

    private static Style? FindStyle<T>(FrameworkElement owner, string key) where T : FrameworkElement
        => owner.Resources.TryGetValue(key, out var local) && local is Style style ? style : Microsoft.UI.Xaml.Application.Current.Resources[key] as Style;
}

