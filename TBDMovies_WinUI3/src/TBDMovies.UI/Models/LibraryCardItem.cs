using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using TBDMovies.UI.Services;

namespace TBDMovies.UI.Models;

/// <summary>
/// A unified media item rendered inside the Library grid. Wraps either a MovieRecord
/// or a TVShowRecord (with its ShowCardItem) so that movies and TV shows render together
/// in a single collection.
/// </summary>
public sealed record LibraryCardItem : INotifyPropertyChanged, IDisposable
{
    public MovieRecord? Movie { get; }
    public TVShowRecord? Show { get; }
    public ShowCardItem? ShowCard { get; }

    public event PropertyChangedEventHandler? PropertyChanged;

    public LibraryCardItem(MovieRecord movie, int? userRating = null)
    {
        Movie = movie;
        UserRating = userRating;
        movie.PropertyChanged += OnSourceChanged;
    }

    public LibraryCardItem(TVShowRecord show, ShowCardItem showCard, int? userRating = null)
    {
        Show = show;
        ShowCard = showCard;
        UserRating = userRating;
        showCard.PropertyChanged += OnSourceChanged;
    }

    public void Dispose()
    {
        if (Movie is not null)
        {
            Movie.PropertyChanged -= OnSourceChanged;
        }
        if (ShowCard is not null)
        {
            ShowCard.PropertyChanged -= OnSourceChanged;
        }
    }

    private void OnSourceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PosterSource) or nameof(IsPosterMissing)
            or nameof(HorizontalArtworkSource) or nameof(HorizontalPosterVisibility))
        {
            PropertyChanged?.Invoke(this, e);
        }
    }

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
                NotifySelectionVisuals();
            }
        }
    }

    private bool _isSelectionModeActive;
    public bool IsSelectionModeActive
    {
        get => _isSelectionModeActive;
        set
        {
            if (_isSelectionModeActive != value)
            {
                _isSelectionModeActive = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelectionModeActive)));
                NotifySelectionVisuals();
            }
        }
    }

    private bool _isHovered;
    public bool IsHovered
    {
        get => _isHovered;
        set
        {
            if (_isHovered != value)
            {
                _isHovered = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsHovered)));
                NotifySelectionVisuals();
            }
        }
    }

    private void NotifySelectionVisuals()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectionIndicatorVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectionCircleBackground)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectionCircleBorderBrush)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectionCheckmarkVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectionCircleOpacity)));
    }

    private static readonly Brush SelectedBg = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0, 120, 212));
    private static readonly Brush SelectedBorder = new SolidColorBrush(Microsoft.UI.Colors.White);
    private static readonly Brush UnselectedActiveBg = new SolidColorBrush(Windows.UI.Color.FromArgb(140, 0, 0, 0));
    private static readonly Brush UnselectedActiveBorder = new SolidColorBrush(Windows.UI.Color.FromArgb(200, 255, 255, 255));
    private static readonly Brush HoverBg = new SolidColorBrush(Windows.UI.Color.FromArgb(100, 0, 0, 0));
    private static readonly Brush HoverBorder = new SolidColorBrush(Windows.UI.Color.FromArgb(160, 255, 255, 255));
    private static readonly Brush TransparentBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

    public Visibility SelectionIndicatorVisibility =>
        (IsSelected || IsSelectionModeActive || IsHovered) ? Visibility.Visible : Visibility.Collapsed;

    public Visibility SelectionCheckmarkVisibility =>
        IsSelected ? Visibility.Visible : Visibility.Collapsed;

    public Brush SelectionCircleBackground =>
        IsSelected ? SelectedBg : (IsSelectionModeActive ? UnselectedActiveBg : (IsHovered ? HoverBg : TransparentBrush));

    public Brush SelectionCircleBorderBrush =>
        IsSelected ? SelectedBorder : (IsSelectionModeActive ? UnselectedActiveBorder : (IsHovered ? HoverBorder : TransparentBrush));

    public double SelectionCircleOpacity =>
        IsSelected ? 1.0 : (IsSelectionModeActive ? 0.75 : (IsHovered ? 0.85 : 0.0));

    public bool IsShow => Show is not null;

    public int Id => Movie?.Id ?? Show?.Id ?? 0;

    public string Title => Movie?.Title ?? Show?.Title ?? string.Empty;

    public string? CanonicalTitle => Movie?.CanonicalTitle ?? Show?.CanonicalTitle;

    public string? OriginalTitle => Movie?.OriginalTitle;

    public int Year => Movie?.Year ?? Show?.Year ?? 0;

    public string YearText => Year > 0 ? LocalizationService.Number(Year) : string.Empty;

    public Visibility YearVisibility => Year > 0 ? Visibility.Visible : Visibility.Collapsed;

    public DateTimeOffset DateAdded => Movie?.DateAdded ?? Show?.DateAdded ?? default;

    public DateTimeOffset? LastOpenedAt => Movie?.LastOpenedAt ?? Show?.LastOpenedAt;

    public IReadOnlyList<string> Genres => Movie?.Genres ?? Show?.Genres ?? [];

    public bool HasLocalFile => Movie?.HasLocalFile ?? ((Show?.LocalEpisodeCount ?? 0) > 0);

    public bool Watched => Movie?.Watched ?? (Show?.Watched ?? false);

    public int MetadataGroupRank => Movie is not null
        ? Movie.MetadataGroupRank
        : (Show?.MetadataStatus == TBDMovies.Domain.Library.Movies.MetadataStatus.Ready ? 0 : 1);

    public Visibility MultiFileBadgeVisibility => Movie?.MultiFileBadgeVisibility ?? Visibility.Collapsed;

    public string MultiFileBadgeText => Movie?.MultiFileBadgeText ?? string.Empty;

    public Visibility ReviewMatchBadgeVisibility => Movie?.ReviewMatchBadgeVisibility ?? Visibility.Collapsed;

    public string ReviewMatchLabel => Movie?.ReviewMatchLabel ?? string.Empty;

    public ImageSource? PosterSource => Movie is not null ? Movie.PosterSource : ShowCard?.PosterSource;

    public bool IsPosterMissing => Movie is not null ? Movie.IsPosterMissing : (ShowCard?.IsPosterMissing ?? true);

    public ImageSource? HorizontalArtworkSource => Movie is not null ? Movie.HorizontalArtworkSource : ShowCard?.HorizontalArtworkSource;

    public Visibility HorizontalPosterVisibility => Movie is not null ? Movie.HorizontalPosterVisibility : (ShowCard?.HorizontalPosterVisibility ?? Visibility.Visible);

    public string SecondaryLine => IsShow ? (ShowCard?.SecondaryLine ?? string.Empty) : (Movie?.MetaLine ?? string.Empty);

    public string HorizontalSummaryLine => IsShow
        ? (ShowCard?.SeasonLine ?? string.Empty)
        : (Movie?.HorizontalSummaryLine ?? string.Empty);

    public double Rating => Movie?.Rating ?? Show?.Rating ?? 0.0;

    public int? UserRating { get; }

    public int UserRatingSortValue => UserRating ?? 0;

    public Visibility UserRatingBadgeVisibility => UserRating is >= 1 and <= 10 ? Visibility.Visible : Visibility.Collapsed;

    public string UserRatingBadgeText => UserRating is >= 1 and <= 10
        ? LocalizationService.Digits($"★ {UserRating.Value}")
        : string.Empty;

    public string MediaTypeBadge => IsShow
        ? LocalizationService.Text("TvShow")
        : LocalizationService.Text("Movie");

    // Identity equality: this is a mutable UI row (selection/hover state), so
    // the record's synthesized value equality would change its hash code
    // whenever IsSelected flips — corrupting any Dictionary/HashSet keyed by
    // the card (e.g. the Library marquee pre-drag selection snapshot).
    public bool Equals(LibraryCardItem? other) => ReferenceEquals(this, other);

    public override int GetHashCode() =>
        System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);

    public override string ToString() => Title;
}
