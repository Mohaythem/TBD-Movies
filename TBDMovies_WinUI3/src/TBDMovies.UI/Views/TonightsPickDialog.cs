using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TBDMovies.Application.Playback;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Library.Availability;
using TBDMovies.UI.Models;
using TBDMovies.UI.Services;

namespace TBDMovies.UI.Views;

public enum TonightsPickAction
{
    Dismissed,
    PlayNow,
    OpenDetails,
}

public sealed record TonightsPickResult(
    TonightsPickAction Action,
    TonightsPickCandidate? Candidate);

public sealed class TonightsPickCandidate
{
    public MovieRecord? Movie { get; }
    public TVShowRecord? Show { get; }
    public ShowCardItem? ShowCard { get; }
    public ListMediaItem? ListItem { get; }
    public int? ExplicitTmdbId { get; }

    public bool IsShow => Show is not null;

    private TonightsPickCandidate(
        MovieRecord? movie,
        TVShowRecord? show,
        ShowCardItem? showCard,
        ListMediaItem? listItem,
        int? explicitTmdbId)
    {
        Movie = movie;
        Show = show;
        ShowCard = showCard;
        ListItem = listItem;
        ExplicitTmdbId = explicitTmdbId;
    }

    public static TonightsPickCandidate FromLibraryCard(LibraryCardItem card)
    {
        if (card is null)
        {
            throw new ArgumentNullException(nameof(card));
        }

        return card.Show is not null
            ? new TonightsPickCandidate(null, card.Show, card.ShowCard, null, null)
            : new TonightsPickCandidate(card.Movie, null, null, null, null);
    }

    public static TonightsPickCandidate FromListItem(ListMediaItem item)
    {
        if (item is null)
        {
            throw new ArgumentNullException(nameof(item));
        }

        return item.Show is not null
            ? new TonightsPickCandidate(null, item.Show, null, item, item.TmdbId)
            : new TonightsPickCandidate(item.Movie, null, null, item, item.TmdbId);
    }
}

public sealed class TonightsPickDialog : ContentDialog
{
    private sealed record ResolvedPick(
        TonightsPickCandidate Candidate,
        string Title,
        int Year,
        string RuntimeText,
        double Rating,
        IReadOnlyList<string> Genres,
        string Overview,
        bool IsShow,
        bool CanPlayNow,
        MovieRecord? ResolvedMovie,
        TVShowRecord? ResolvedShow,
        EpisodeSelectionRecord? PlayableEpisode,
        INotifyPropertyChanged? PosterNotifier,
        Func<ImageSource?> PosterGetter);

    private readonly RandomPickSession<TonightsPickCandidate> _session;
    private readonly Image _posterImage;
    private readonly FontIcon _posterPlaceholder;
    private readonly TextBlock _typeBadgeText;
    private readonly TextBlock _titleText;
    private readonly TextBlock _metaText;
    private readonly StackPanel _genresPanel;
    private readonly TextBlock _overviewText;
    private readonly TextBlock _availabilityNoteText;
    private readonly TextBlock _counterText;
    private readonly Button _rerollButton;

    private ResolvedPick? _currentPick;
    private INotifyPropertyChanged? _subscribedNotifier;

    public TonightsPickDialog(IReadOnlyList<TonightsPickCandidate> candidates)
    {
        if (candidates is null || candidates.Count == 0)
        {
            throw new ArgumentException("At least one candidate is required.", nameof(candidates));
        }

        _session = new RandomPickSession<TonightsPickCandidate>(candidates);

        Title = LocalizationService.Text("TonightsPickTitle");
        PrimaryButtonText = LocalizationService.Text("TonightsPickPlayNow");
        SecondaryButtonText = LocalizationService.Text("TonightsPickOpenDetails");
        CloseButtonText = LocalizationService.Text("Close");
        DefaultButton = ContentDialogButton.Primary;
        RequestedTheme = ThemeService.ElementTheme;
        FlowDirection = LocalizationService.FlowDirection;
        Resources["ContentDialogMaxWidth"] = 580d;

        var root = new StackPanel
        {
            Spacing = 14,
            MinWidth = 440,
        };

        var mainGrid = new Grid { ColumnSpacing = 16 };
        mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        mainGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _posterPlaceholder = new FontIcon
        {
            Glyph = "\uE714",
            FontSize = 32,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeService.ResolveThemeBrush("TextFillColorTertiaryBrush"),
        };

        _posterImage = new Image
        {
            Stretch = Stretch.UniformToFill,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var posterContainer = new Grid();
        posterContainer.Children.Add(_posterPlaceholder);
        posterContainer.Children.Add(_posterImage);

        var posterFrame = new Border
        {
            Width = 136,
            Height = 204,
            CornerRadius = new CornerRadius(8),
            Background = ThemeService.ResolveThemeBrush("LayerFillColorAltBrush"),
            BorderBrush = ThemeService.ResolveThemeBrush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Top,
            Child = posterContainer,
        };
        Grid.SetColumn(posterFrame, 0);
        mainGrid.Children.Add(posterFrame);

        var detailsPanel = new StackPanel
        {
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Top,
        };

        _typeBadgeText = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = ThemeService.ResolveThemeBrush("AccentTextFillColorPrimaryBrush"),
        };

        var typeBadge = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(8, 2, 8, 2),
            CornerRadius = new CornerRadius(4),
            Background = ThemeService.ResolveThemeBrush("BadgeAccentBackgroundBrush"),
            BorderBrush = ThemeService.ResolveThemeBrush("BadgeAccentBorderBrush"),
            BorderThickness = new Thickness(1),
            Child = _typeBadgeText,
        };
        detailsPanel.Children.Add(typeBadge);

        _titleText = new TextBlock
        {
            FontSize = 20,
            FontWeight = FontWeights.SemiBold,
            MaxLines = 2,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        detailsPanel.Children.Add(_titleText);

        _metaText = new TextBlock
        {
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeService.ResolveThemeBrush("TextFillColorSecondaryBrush"),
        };
        detailsPanel.Children.Add(_metaText);

        _genresPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
        };
        detailsPanel.Children.Add(_genresPanel);

        _overviewText = new TextBlock
        {
            FontSize = 13,
            MaxLines = 2,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = ThemeService.ResolveThemeBrush("TextFillColorSecondaryBrush"),
            Margin = new Thickness(0, 2, 0, 0),
        };
        if (Microsoft.UI.Xaml.Application.Current.Resources.TryGetValue("SecondaryBodyTextStyle", out var bodyStyle)
            && bodyStyle is Style bs)
        {
            _overviewText.Style = bs;
            _overviewText.MaxLines = 2;
            _overviewText.TextTrimming = TextTrimming.CharacterEllipsis;
        }
        detailsPanel.Children.Add(_overviewText);

        _availabilityNoteText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeService.ResolveThemeBrush("TextFillColorTertiaryBrush"),
            Text = LocalizationService.Text("TonightsPickNoLocalFile"),
            Visibility = Visibility.Collapsed,
        };
        detailsPanel.Children.Add(_availabilityNoteText);

        Grid.SetColumn(detailsPanel, 1);
        mainGrid.Children.Add(detailsPanel);
        root.Children.Add(mainGrid);

        var footerGrid = new Grid { ColumnSpacing = 12 };
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _counterText = new TextBlock
        {
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeService.ResolveThemeBrush("TextFillColorTertiaryBrush"),
        };
        Grid.SetColumn(_counterText, 0);
        footerGrid.Children.Add(_counterText);

        var rerollContent = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        rerollContent.Children.Add(new FontIcon
        {
            Glyph = "\uE8B1",
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center,
        });
        rerollContent.Children.Add(new TextBlock
        {
            Text = LocalizationService.Text("TonightsPickReroll"),
            VerticalAlignment = VerticalAlignment.Center,
        });

        _rerollButton = new Button
        {
            Content = rerollContent,
            IsEnabled = _session.CanReroll,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (Microsoft.UI.Xaml.Application.Current.Resources.TryGetValue("SubtleControlButtonStyle", out var subtleBtnStyle)
            && subtleBtnStyle is Style sbs)
        {
            _rerollButton.Style = sbs;
        }
        _rerollButton.Click += (_, _) => RollNext();
        Grid.SetColumn(_rerollButton, 1);
        footerGrid.Children.Add(_rerollButton);

        root.Children.Add(new Border
        {
            BorderBrush = ThemeService.ResolveThemeBrush("DividerStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(0, 10, 0, 0),
            Child = footerGrid,
        });

        Content = root;
        Closed += (_, _) => UnsubscribePosterNotifier();

        RollNext();
    }

    public TonightsPickCandidate? SelectedCandidate => _currentPick?.Candidate;

    public static async Task<TonightsPickResult> ShowAsync(
        XamlRoot xamlRoot,
        IReadOnlyList<TonightsPickCandidate> candidates)
    {
        if (xamlRoot is null || candidates is null || candidates.Count == 0)
        {
            return new TonightsPickResult(TonightsPickAction.Dismissed, null);
        }

        var dialog = new TonightsPickDialog(candidates) { XamlRoot = xamlRoot };
        var result = await ContentDialogCoordinator.ShowAsync(dialog);
        var chosen = dialog.SelectedCandidate;

        return result switch
        {
            ContentDialogResult.Primary => new TonightsPickResult(TonightsPickAction.PlayNow, chosen),
            ContentDialogResult.Secondary => new TonightsPickResult(TonightsPickAction.OpenDetails, chosen),
            _ => new TonightsPickResult(TonightsPickAction.Dismissed, null),
        };
    }

    public static async Task PlayCandidateAsync(TonightsPickCandidate candidate, XamlRoot? xamlRoot)
    {
        if (candidate is null || !AppServices.IsAvailable)
        {
            return;
        }

        try
        {
            var resolved = ResolveCandidate(candidate);
            if (!resolved.CanPlayNow)
            {
                return;
            }

            if (!resolved.IsShow && resolved.ResolvedMovie is { } movie && !string.IsNullOrWhiteSpace(movie.FilePath))
            {
                var tmdbId = ResolveTmdbId(movie.Id, movie.ExternalId, candidate.ExplicitTmdbId, isShow: false);
                double? durationSeconds = ParseRuntimeSeconds(movie.Runtime);
                var target = new PlaybackMediaTarget(
                    MediaFileId: movie.MediaFileId ?? movie.Files.FirstOrDefault()?.MediaFileId ?? 0,
                    FilePath: movie.FilePath,
                    TotalDurationSeconds: durationSeconds,
                    IsMovie: true,
                    MovieId: movie.Id,
                    MovieTmdbId: tmdbId,
                    MovieTitle: movie.Title,
                    MovieYear: movie.Year > 0 ? movie.Year : null);

                var started = await AppServices.PlaybackTracking.StartPlaybackAsync(target, CancellationToken.None);
                if (started)
                {
                    AppToastService.Show(LocalizationService.Format("StartedPlayingFormat", movie.Title), InfoBarSeverity.Informational);
                    return;
                }

                var result = await AppServices.PlayMediaFileAsync(movie.FilePath, CancellationToken.None);
                if (result.Status != AvailabilityInspectionStatus.Present || !string.IsNullOrWhiteSpace(result.ErrorCode))
                {
                    await ShowPlaybackErrorAsync(xamlRoot, result.ErrorCode);
                }
                else
                {
                    AppToastService.Show(LocalizationService.Format("StartedPlayingFormat", movie.Title), InfoBarSeverity.Informational);
                }
            }
            else if (resolved.IsShow
                && resolved.ResolvedShow is { } show
                && resolved.PlayableEpisode is { } episode
                && !string.IsNullOrWhiteSpace(episode.Episode.FilePath))
            {
                var path = episode.Episode.FilePath;
                var files = AppServices.Tv.ListEpisodeFiles(episode.Episode.Id);
                var mediaFile = files.FirstOrDefault(f => f.CurrentPath == path) ?? files.FirstOrDefault();
                var showTmdbId = ResolveTmdbId(show.Id, show.ExternalId, candidate.ExplicitTmdbId, isShow: true);
                var target = new PlaybackMediaTarget(
                    MediaFileId: mediaFile?.Id ?? 0,
                    FilePath: path,
                    TotalDurationSeconds: ParseRuntimeSeconds(episode.Episode.Runtime),
                    IsMovie: false,
                    EpisodeId: episode.Episode.Id,
                    ShowTmdbId: showTmdbId,
                    ShowTitle: show.Title,
                    ShowYear: show.Year > 0 ? show.Year : null,
                    SeasonNumber: episode.SeasonNumber,
                    EpisodeNumber: episode.Episode.Number,
                    EpisodeTitle: episode.Episode.Title);

                var playingTitle = $"{show.Title} S{episode.SeasonNumber:D2}E{episode.Episode.Number:D2}";
                var started = await AppServices.PlaybackTracking.StartPlaybackAsync(target, CancellationToken.None);
                if (started)
                {
                    AppToastService.Show(LocalizationService.Format("StartedPlayingFormat", playingTitle), InfoBarSeverity.Informational);
                    return;
                }

                var result = await AppServices.PlayMediaFileAsync(path, CancellationToken.None);
                if (result.Status != AvailabilityInspectionStatus.Present || !string.IsNullOrWhiteSpace(result.ErrorCode))
                {
                    await ShowPlaybackErrorAsync(xamlRoot, result.ErrorCode);
                }
                else
                {
                    AppToastService.Show(LocalizationService.Format("StartedPlayingFormat", playingTitle), InfoBarSeverity.Informational);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.WriteLine($"[TonightsPickDialog.PlayCandidateAsync] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            AppToastService.Show(LocalizationService.Text("PlaybackFailed"), InfoBarSeverity.Error);
        }
    }

    private void RollNext()
    {
        var next = _session.Next();
        if (next is null)
        {
            return;
        }

        _currentPick = ResolveCandidate(next);
        ApplyResolvedPick(_currentPick);
    }

    private void ApplyResolvedPick(ResolvedPick pick)
    {
        UnsubscribePosterNotifier();
        if (pick.PosterNotifier is not null)
        {
            _subscribedNotifier = pick.PosterNotifier;
            _subscribedNotifier.PropertyChanged += OnPosterSourcePropertyChanged;
        }

        UpdatePosterImage(pick.PosterGetter());

        _typeBadgeText.Text = LocalizationService.Text(pick.IsShow ? "TvShow" : "Movie");
        _titleText.Text = pick.Title;

        var metaParts = new List<string>(3);
        if (pick.Year > 0)
        {
            metaParts.Add(pick.Year.ToString(CultureInfo.InvariantCulture));
        }

        if (!string.IsNullOrWhiteSpace(pick.RuntimeText))
        {
            metaParts.Add(pick.RuntimeText);
        }

        if (pick.Rating > 0)
        {
            metaParts.Add(string.Create(CultureInfo.InvariantCulture, $"★ {pick.Rating:0.0} / 10"));
        }

        _metaText.Text = LocalizationService.Digits(string.Join(" · ", metaParts));
        _metaText.Visibility = metaParts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        _genresPanel.Children.Clear();
        var visibleGenres = pick.Genres
            .Where(g => !string.IsNullOrWhiteSpace(g))
            .Take(4)
            .ToArray();
        foreach (var genre in visibleGenres)
        {
            _genresPanel.Children.Add(new Border
            {
                Padding = new Thickness(8, 2, 8, 2),
                CornerRadius = new CornerRadius(4),
                Background = ThemeService.ResolveThemeBrush("ControlFillColorSecondaryBrush"),
                BorderBrush = ThemeService.ResolveThemeBrush("ControlStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = LocalizationService.Genre(genre),
                    FontSize = 11,
                    Foreground = ThemeService.ResolveThemeBrush("TextFillColorSecondaryBrush"),
                },
            });
        }
        _genresPanel.Visibility = visibleGenres.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (!string.IsNullOrWhiteSpace(pick.Overview))
        {
            _overviewText.Text = pick.Overview;
            _overviewText.Opacity = 1.0;
        }
        else
        {
            _overviewText.Text = LocalizationService.Text("TonightsPickNoOverview");
            _overviewText.Opacity = 0.7;
        }

        _availabilityNoteText.Visibility = pick.CanPlayNow ? Visibility.Collapsed : Visibility.Visible;
        IsPrimaryButtonEnabled = pick.CanPlayNow;
        DefaultButton = pick.CanPlayNow ? ContentDialogButton.Primary : ContentDialogButton.Secondary;

        _counterText.Text = LocalizationService.Digits(
            LocalizationService.Format("TonightsPickCounterFormat", _session.ShownCount, _session.TotalCount));
        _rerollButton.IsEnabled = _session.CanReroll;
    }

    private void UpdatePosterImage(ImageSource? source)
    {
        _posterImage.Source = source;
        _posterImage.Visibility = source is not null ? Visibility.Visible : Visibility.Collapsed;
        _posterPlaceholder.Visibility = source is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnPosterSourcePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_currentPick is null)
        {
            return;
        }

        if (e.PropertyName is nameof(MovieRecord.PosterSource) or nameof(MovieRecord.IsPosterMissing))
        {
            UpdatePosterImage(_currentPick.PosterGetter());
        }
    }

    private void UnsubscribePosterNotifier()
    {
        if (_subscribedNotifier is not null)
        {
            _subscribedNotifier.PropertyChanged -= OnPosterSourcePropertyChanged;
            _subscribedNotifier = null;
        }
    }

    private static ResolvedPick ResolveCandidate(TonightsPickCandidate candidate)
    {
        if (candidate.Show is { } show)
        {
            var resolvedShow = show;
            var localShowId = show.Id > 0
                ? show.Id
                : (candidate.ExplicitTmdbId is > 0 && AppServices.IsAvailable
                    ? AppServices.FindShowIdByTmdb(candidate.ExplicitTmdbId.Value) ?? 0
                    : 0);

            if (localShowId > 0 && AppServices.IsAvailable)
            {
                try
                {
                    var details = AppServices.Tv.GetShowDetails(localShowId);
                    resolvedShow = AppServices.LocalizeShow(TvProjection.ToDetails(details));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Trace.WriteLine($"[TonightsPickDialog.ResolveCandidate] Show load failed: {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
                }
            }

            var playableEpisode = ResolvePlayableEpisode(resolvedShow);
            var runtimeText = resolvedShow.SeasonCount > 0
                ? LocalizationService.Format(
                    resolvedShow.SeasonCount == 1 ? "SeasonCountFormat" : "SeasonsCountFormat",
                    resolvedShow.SeasonCount)
                : string.Empty;

            INotifyPropertyChanged? notifier = candidate.ShowCard is not null
                ? candidate.ShowCard
                : candidate.ListItem;
            Func<ImageSource?> posterGetter = candidate.ShowCard is not null
                ? () => candidate.ShowCard.PosterSource
                : candidate.ListItem is not null
                    ? () => candidate.ListItem.PosterSource
                    : () => new ShowCardItem(resolvedShow, string.Empty).PosterSource;

            return new ResolvedPick(
                Candidate: candidate,
                Title: resolvedShow.Title,
                Year: resolvedShow.Year,
                RuntimeText: runtimeText,
                Rating: resolvedShow.Rating ?? 0.0,
                Genres: resolvedShow.Genres ?? Array.Empty<string>(),
                Overview: resolvedShow.Overview ?? string.Empty,
                IsShow: true,
                CanPlayNow: playableEpisode is not null,
                ResolvedMovie: null,
                ResolvedShow: resolvedShow,
                PlayableEpisode: playableEpisode,
                PosterNotifier: notifier,
                PosterGetter: posterGetter);
        }

        var movie = candidate.Movie!;
        var resolvedMovie = movie;
        var localMovieId = movie.Id > 0
            ? movie.Id
            : (candidate.ExplicitTmdbId is > 0 && AppServices.IsAvailable
                ? AppServices.FindMovieIdByTmdb(candidate.ExplicitTmdbId.Value) ?? 0
                : 0);

        if (localMovieId > 0 && AppServices.IsAvailable)
        {
            try
            {
                var details = AppServices.Library.GetMovieDetails(localMovieId);
                var personal = AppServices.Personal.GetPersonalSnapshot(localMovieId);
                var watchEvents = AppServices.Personal.ListWatchEvents(localMovieId);
                resolvedMovie = AppServices.LocalizeMovie(LibraryProjection.ToDetails(details, personal, watchEvents));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Trace.WriteLine($"[TonightsPickDialog.ResolveCandidate] Movie load failed: {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            }
        }

        var posterSourceMovie = movie;
        INotifyPropertyChanged? movieNotifier = candidate.ListItem is not null ? candidate.ListItem : posterSourceMovie;
        Func<ImageSource?> moviePosterGetter = candidate.ListItem is not null
            ? () => candidate.ListItem.PosterSource
            : () => posterSourceMovie.PosterSource;

        var canPlayMovie = resolvedMovie.HasLocalFile && !string.IsNullOrWhiteSpace(resolvedMovie.FilePath);

        return new ResolvedPick(
            Candidate: candidate,
            Title: resolvedMovie.Title,
            Year: resolvedMovie.Year,
            RuntimeText: resolvedMovie.Runtime ?? string.Empty,
            Rating: resolvedMovie.Rating,
            Genres: resolvedMovie.Genres ?? Array.Empty<string>(),
            Overview: resolvedMovie.Overview ?? string.Empty,
            IsShow: false,
            CanPlayNow: canPlayMovie,
            ResolvedMovie: resolvedMovie,
            ResolvedShow: null,
            PlayableEpisode: null,
            PosterNotifier: movieNotifier,
            PosterGetter: moviePosterGetter);
    }

    private static EpisodeSelectionRecord? ResolvePlayableEpisode(TVShowRecord show)
    {
        if (show.NextPlayableEpisode is { } next && !string.IsNullOrWhiteSpace(next.Episode.FilePath))
        {
            return next;
        }

        return show.Seasons
            .SelectMany(season => season.Episodes.Select(ep => new EpisodeSelectionRecord(
                show.Id,
                season.Number,
                ep.Number,
                ep)))
            .FirstOrDefault(sel => sel.Episode.HasLocalFile
                && !sel.Episode.IsFileMissing
                && !string.IsNullOrWhiteSpace(sel.Episode.FilePath));
    }

    private static double? ParseRuntimeSeconds(string? runtime)
    {
        if (string.IsNullOrWhiteSpace(runtime))
        {
            return null;
        }

        var digits = new string(runtime.TakeWhile(char.IsDigit).ToArray());
        return int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes) && minutes > 0
            ? minutes * 60.0
            : null;
    }

    private static int? ResolveTmdbId(int id, string? externalId, int? explicitTmdbId, bool isShow)
    {
        if (explicitTmdbId is > 0)
        {
            return explicitTmdbId;
        }

        if (!string.IsNullOrWhiteSpace(externalId)
            && int.TryParse(externalId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed > 0)
        {
            return parsed;
        }

        if (id > 0 && AppServices.IsAvailable)
        {
            return isShow ? AppServices.GetShowTmdbId(id) : AppServices.GetMovieTmdbId(id);
        }

        return null;
    }

    private static async Task ShowPlaybackErrorAsync(XamlRoot? xamlRoot, string? errorCode)
    {
        var message = string.IsNullOrWhiteSpace(errorCode)
            ? LocalizationService.Text("PlaybackFailed")
            : LocalizationService.Text(errorCode);

        if (xamlRoot is null)
        {
            AppToastService.Show(message, InfoBarSeverity.Error);
            return;
        }

        var errorDialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = LocalizationService.Text("PlaybackFailed"),
            Content = message,
            CloseButtonText = LocalizationService.Text("Close"),
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = ThemeService.ElementTheme,
            FlowDirection = LocalizationService.FlowDirection,
        };
        await ContentDialogCoordinator.ShowAsync(errorDialog);
    }
}
