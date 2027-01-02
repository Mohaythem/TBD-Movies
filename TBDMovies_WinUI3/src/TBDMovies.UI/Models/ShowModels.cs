using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Personal;
using TBDMovies.Domain.Playback;
using TBDMovies.Domain.Media;
using TBDMovies.UI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace TBDMovies.UI.Models;

/// <summary>Air-date classification shared by the details page and show models.</summary>
public static class EpisodeAirDate
{
    /// <summary>
    /// True only when the air date parses and falls after today (local). An
    /// unknown/unparseable date is treated as aired: locally registered
    /// episodes often have no provider date and must stay markable/playable.
    /// </summary>
    public static bool IsUnaired(string? airDate, DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(airDate))
        {
            return false;
        }

        if (!DateTimeOffset.TryParse(
                airDate.Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            return false;
        }

        var todayLocal = (now ?? DateTimeOffset.Now).Date;
        return parsed.UtcDateTime.Date > todayLocal;
    }
}

/// <summary>
/// One episode as the UI needs it. <see cref="Id" /> is the catalog's episode id - the identity every
/// action resolves through - and <see cref="FilePath" /> is the registered file behind it, if any.
/// <see cref="IsFileMissing" /> is the case that matters for the product contract: the episode has a
/// registered file that is not on disk, so it stays in the catalog and is reported, never removed.
/// </summary>
public sealed record EpisodeRecord(
    int Id,
    int Number,
    string Title,
    string Runtime,
    bool Watched,
    bool HasLocalFile,
    bool IsFileMissing = false,
    string? FilePath = null,
    string? StillReference = null,
    string? Overview = null,
    string? AirDate = null)
{
    public bool IsNextEpisode { get; init; }
}

public sealed record SeasonRecord(int Id, int Number, IReadOnlyList<EpisodeRecord> Episodes, string? PosterReference = null)
{
    public int WatchedCount => Episodes.Count(episode => episode.Watched);

    public int LocalCount => Episodes.Count(episode => episode.HasLocalFile && !episode.IsFileMissing);

    public int MissingCount => Episodes.Count(episode => episode.IsFileMissing);
}

/// <summary>
/// Lossless UI identity for an episode. Keeping the show, season and episode numbers together
/// prevents a future action handler from confusing equal episode numbers in different seasons.
/// </summary>
public sealed record EpisodeSelectionRecord(
    int ShowId,
    int SeasonNumber,
    int EpisodeNumber,
    EpisodeRecord Episode);

/// <summary>
/// The counts of a show whose hierarchy has not been loaded. A library card needs the totals but not the
/// episodes themselves, so the catalog answers with these instead of the grid having to read - or invent -
/// a season list to count.
/// </summary>
public sealed record ShowCounts(int Seasons, int Episodes, int Local, int Missing, int Watched = 0);

public sealed record TVShowRecord(
    int Id,
    string Title,
    int Year,
    IReadOnlyList<string> Genres,
    string Overview,
    IReadOnlyList<SeasonRecord> Seasons,
    ShowCounts? Counts = null,
    string? PosterReference = null,
    string? ExternalId = null,
    MetadataStatus MetadataStatus = MetadataStatus.Pending,
    DateTimeOffset DateAdded = default,
    DateTimeOffset? LastOpenedAt = null,
    string? BackdropReference = null,
    string? CustomDisplayTitle = null,
    string? CanonicalTitle = null,
    double? Rating = null,
    string? OriginalTitle = null,
    string? Tagline = null)
{
    public DateTimeOffset? LastOpenedAt { get; private set; } = LastOpenedAt;

    internal void RecordOpened(DateTimeOffset openedAt) => LastOpenedAt = openedAt;

    public int SeasonCount => Counts?.Seasons ?? Seasons.Count;

    public int EpisodeCount => Counts?.Episodes ?? Seasons.Sum(season => season.Episodes.Count);

    public int WatchedEpisodeCount => Counts is not null ? Counts.Watched : Seasons.Sum(season => season.WatchedCount);

    public bool Watched => WatchedEpisodeCount > 0;

    public int LocalEpisodeCount => Counts?.Local ?? Seasons.Sum(season => season.LocalCount);

    public int MissingEpisodeCount => Counts?.Missing ?? Seasons.Sum(season => season.MissingCount);

    public string GenreLine => string.Join(" · ", Genres.Select(TBDMovies.UI.Services.LocalizationService.Genre));

    /// <summary>Year and genres, with the parts the catalog does not know yet left out.</summary>
    public string MetaLine
    {
        get
        {
            var parts = new List<string>(2);

            if (Year > 0)
            {
                parts.Add(Year.ToString(CultureInfo.InvariantCulture));
            }

            if (Genres.Count > 0)
            {
                parts.Add(GenreLine);
            }

            return LocalizationService.Digits(string.Join(" · ", parts));
        }
    }

    /// <summary>
    /// How much of the show is on disk. There is no episode watch state in this build, so reporting a
    /// watched count would be reporting a zero that means nothing.
    /// </summary>
    public string ProgressLine => LocalizationService.Digits($"{LocalEpisodeCount} / {EpisodeCount}");

    // Unaired episodes cannot be watched yet, so they must not hold a caught-up
    // ongoing show below 100% (audit 2026-12-28 M4). Only computable when the
    // hierarchy is loaded; card counts keep the catalog totals.
    public int AiredEpisodeCount => Seasons.Count == 0
        ? EpisodeCount
        : Seasons.Sum(season => season.Episodes.Count(episode => !EpisodeAirDate.IsUnaired(episode.AirDate)));

    public int AiredWatchedEpisodeCount => Seasons.Count == 0
        ? WatchedEpisodeCount
        : Seasons.Sum(season => season.Episodes.Count(
            episode => episode.Watched && !EpisodeAirDate.IsUnaired(episode.AirDate)));

    public double WatchedPercent => AiredEpisodeCount > 0
        ? Math.Clamp(100.0 * AiredWatchedEpisodeCount / AiredEpisodeCount, 0, 100)
        : 0;

    public string WatchedProgressLine => LocalizationService.Digits(LocalizationService.Format(
        "ShowWatchedProgressFormat",
        AiredWatchedEpisodeCount,
        AiredEpisodeCount,
        (int)Math.Round(WatchedPercent)));

    // Specials (season 0) sort after regular seasons: Play Next must not start
    // an unwatched special before S01E01 (audit 2026-12-28 M9).
    public EpisodeSelectionRecord? NextPlayableEpisode => Seasons
        .OrderBy(season => season.Number == 0 ? int.MaxValue : season.Number)
        .SelectMany(season => season.Episodes
            .OrderBy(episode => episode.Number)
            .Select(episode => new EpisodeSelectionRecord(
                Id,
                season.Number,
                episode.Number,
                episode)))
        .FirstOrDefault(selection => selection.Episode.HasLocalFile && !selection.Episode.IsFileMissing && !selection.Episode.Watched);
}

/// <summary>A TV show as it appears inside a media grid: poster, title and one progress line.</summary>
public sealed record ShowCardItem(TVShowRecord Show, string SecondaryLine) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private ImageSource? _posterSource;
    private bool _posterRequested;
    private string? _overridePosterReference;
    private ArtworkLoader? _horizontalArtwork;

    /// <summary>Earliest retry after a failed poster download; see MovieRecord.</summary>
    private DateTime _posterRetryAfterUtc;

    /// <summary>Cached file that failed to decode; treated as missing for a while.</summary>
    private string? _posterFailedPath;
    private DateTime _posterFailedAtUtc;

    private BitmapImage CreatePosterImage(string path)
    {
        var image = new BitmapImage(new Uri(path))
        {
            DecodePixelWidth = 360,
            DecodePixelType = DecodePixelType.Logical,
        };
        image.ImageFailed += (_, _) =>
        {
            if (!ReferenceEquals(_posterSource, image))
            {
                return;
            }
            _posterSource = null;
            _posterRequested = false;
            _posterFailedPath = path;
            _posterFailedAtUtc = DateTime.UtcNow;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PosterSource)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPosterMissing)));
        };
        return image;
    }

    private bool IsRecentlyFailedPoster(string path) =>
        string.Equals(_posterFailedPath, path, StringComparison.OrdinalIgnoreCase)
        && DateTime.UtcNow - _posterFailedAtUtc < TimeSpan.FromMinutes(5);

    private string? EffectivePosterReference => _overridePosterReference ?? Show.PosterReference;

    internal void UpdatePosterReference(string posterReference)
    {
        if (string.IsNullOrWhiteSpace(posterReference)
            || string.Equals(EffectivePosterReference, posterReference, StringComparison.Ordinal))
        {
            return;
        }

        _overridePosterReference = posterReference;
        _posterSource = null;
        _posterRequested = false;
        _posterRetryAfterUtc = default;
        _posterFailedPath = null;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PosterSource)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPosterMissing)));
    }

    public string Title => Show.Title;

    public string YearText => Show.Year > 0 ? LocalizationService.Number(Show.Year) : string.Empty;

    public Visibility YearVisibility => Show.Year > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string SeasonLine => Show.SeasonCount == 1
        ? LocalizationService.Format("SeasonCountFormat", Show.SeasonCount)
        : LocalizationService.Format("SeasonsCountFormat", Show.SeasonCount);

    public string LocalEpisodesLine => LocalizationService.Digits(
        $"{Show.LocalEpisodeCount}/{Show.EpisodeCount}");

    /// <summary>Show artwork, null until a backend supplies it. See MovieRecord.PosterSource.</summary>
    public ImageSource? PosterSource
    {
        get
        {
            if (_posterSource != null)
            {
                return _posterSource;
            }

            var posterRef = EffectivePosterReference;
            if (string.IsNullOrWhiteSpace(posterRef) || !AppServices.IsAvailable)
            {
                return null;
            }

            var cachedPath = AppServices.TryGetCachedPosterPathInMemory("TMDB", posterRef);
            if (cachedPath != null)
            {
                if (IsRecentlyFailedPoster(cachedPath))
                {
                    return null;
                }
                _posterSource = CreatePosterImage(cachedPath);
                return _posterSource;
            }

            if (!_posterRequested && DateTime.UtcNow >= _posterRetryAfterUtc)
            {
                _posterRequested = true;
                _ = Task.Run(async () =>
                {
                    // Bounded wait: an unbounded queue would retain every scrolled-past card
                    // and download artwork nobody is looking at anymore.
                    if (!await ArtworkLoader.DownloadSemaphore.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false))
                    {
                        _posterRequested = false;
                        return;
                    }
                    var succeeded = false;
                    try
                    {
                        var downloaded = await AppServices.Poster.EnsurePosterCachedAsync("TMDB", posterRef).ConfigureAwait(false);
                        if (downloaded != null && File.Exists(downloaded) && !IsRecentlyFailedPoster(downloaded))
                        {
                            succeeded = AppServices.UiDispatcherQueue?.TryEnqueue(() =>
                            {
                                if (EffectivePosterReference == posterRef)
                                {
                                    _posterSource = CreatePosterImage(downloaded);
                                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PosterSource)));
                                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPosterMissing)));
                                }
                            }) == true;
                        }
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex)
                    {
                        Trace.WriteLine($"[ShowCardModel] EnsurePosterCachedAsync failed for {posterRef}: {ex.Message}");
                    }
                    finally
                    {
                        ArtworkLoader.DownloadSemaphore.Release();
                        if (!succeeded)
                        {
                            _posterRequested = false;
                            _posterRetryAfterUtc = DateTime.UtcNow + TimeSpan.FromSeconds(30);
                        }
                    }
                });
            }

            return null;
        }
    }

    public bool IsPosterMissing => _posterSource is null && (string.IsNullOrWhiteSpace(EffectivePosterReference) || !AppServices.IsAvailable || AppServices.TryGetCachedPosterPathInMemory("TMDB", EffectivePosterReference) is not { } cached || IsRecentlyFailedPoster(cached));

    /// <summary>Landscape artwork for horizontal Library cards, with the existing poster as view fallback.</summary>
    public ImageSource? HorizontalArtworkSource => HorizontalArtwork.Source;

    public Visibility HorizontalPosterVisibility => HorizontalArtworkSource is null
        ? Visibility.Visible
        : Visibility.Collapsed;

    private ArtworkLoader HorizontalArtwork => _horizontalArtwork ??= new ArtworkLoader(
        new[] { Show.BackdropReference },
        () =>
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HorizontalArtworkSource)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HorizontalPosterVisibility)));
        });

    public override string ToString() => Title;
}

/// <summary>One season card plus the episode thread it expands.</summary>
public sealed class SeasonDisplayRecord : INotifyPropertyChanged
{
    private bool _isExpanded;

    public SeasonDisplayRecord(
        int showId,
        int number,
        string artLabel,
        string title,
        string meta,
        double progressValue,
        bool isExpanded,
        IReadOnlyList<EpisodeDisplayRecord> episodes,
        string? posterReference = null,
        int watchedCount = 0,
        int totalCount = 0)
    {
        ShowId = showId;
        Number = number;
        ArtLabel = artLabel;
        Title = title;
        Meta = meta;
        ProgressValue = progressValue;
        _isExpanded = isExpanded;
        Episodes = episodes;
        PosterReference = posterReference;
        WatchedCount = watchedCount;
        TotalCount = totalCount > 0 ? totalCount : episodes.Count;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public int ShowId { get; }
    public int Number { get; }
    public string ArtLabel { get; }
    public string Title { get; }
    public string Meta { get; }
    public double ProgressValue { get; }
    public string? PosterReference { get; }
    public int WatchedCount { get; private set; }
    public int TotalCount { get; }
    public double WatchedPercent => TotalCount > 0 ? Math.Clamp(100.0 * WatchedCount / TotalCount, 0, 100) : 0;
    public string WatchedPercentText => LocalizationService.Digits(LocalizationService.Format(
        "WatchedPercentFormat",
        (int)Math.Round(WatchedPercent)));
    public Visibility WatchedProgressVisibility => TotalCount > 0 ? Visibility.Visible : Visibility.Collapsed;

    internal void UpdateWatchedCount(int watchedCount)
    {
        if (WatchedCount == watchedCount) return;
        WatchedCount = watchedCount;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(WatchedCount)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(WatchedPercent)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(WatchedPercentText)));
    }

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded != value)
            {
                _isExpanded = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExpanded)));
            }
        }
    }

    public IReadOnlyList<EpisodeDisplayRecord> Episodes { get; }
}

public sealed class SeasonTabItem : INotifyPropertyChanged
{
    private bool _isSelected;

    public SeasonTabItem(int seasonNumber, string title, string meta, bool isSelected, SeasonDisplayRecord season)
    {
        SeasonNumber = seasonNumber;
        Title = title;
        Meta = meta;
        _isSelected = isSelected;
        Season = season;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public int SeasonNumber { get; }
    public string Title { get; }
    public string Meta { get; }
    public SeasonDisplayRecord Season { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsUnselected)));
            }
        }
    }

    public bool IsUnselected => !_isSelected;

    public double WatchedPercent => Season.WatchedPercent;
    public string WatchedBadgeText => Season.TotalCount > 0
        ? LocalizationService.Digits($"{Season.WatchedCount}/{Season.TotalCount} · {(int)Math.Round(Season.WatchedPercent)}%")
        : string.Empty;
    public Visibility WatchedBarVisibility => Season.WatchedProgressVisibility;

    internal void NotifyProgressChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(WatchedPercent)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(WatchedBadgeText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(WatchedBarVisibility)));
    }
}

public sealed class EpisodeDisplayRecord : INotifyPropertyChanged
{
    private readonly ArtworkLoader? _artwork;
    private bool _watched;
    private bool _hasLocalFile;
    private bool _isFileMissing;
    private bool _storageUnavailable;
    private bool _isNextEpisode;
    private int? _userRating;

    public EpisodeDisplayRecord(
        int showId,
        int seasonNumber,
        int episodeNumber,
        int episodeId,
        string thumbnailLabel,
        string title,
        string meta,
        bool watched,
        bool hasLocalFile,
        bool isFileMissing,
        EpisodeActionLabels labels,
        bool StorageUnavailable = false,
        string? stillReference = null,
        string? overview = null,
        string? airDate = null,
        IEnumerable<string?>? fallbackArtReferences = null,
        string? filePath = null,
        IReadOnlyList<DetectedSubtitle>? subtitles = null,
        double? resumeSeconds = null,
        double? durationSeconds = null,
        bool isNextEpisode = false)
    {
        ShowId = showId;
        SeasonNumber = seasonNumber;
        EpisodeNumber = episodeNumber;
        EpisodeId = episodeId;
        ThumbnailLabel = thumbnailLabel;
        Title = title;
        Meta = meta;
        _watched = watched;
        _hasLocalFile = hasLocalFile;
        _isFileMissing = isFileMissing;
        Labels = labels;
        _storageUnavailable = StorageUnavailable;
        _isNextEpisode = isNextEpisode;
        StillReference = stillReference;
        Overview = overview ?? string.Empty;
        AirDate = airDate ?? string.Empty;
        FilePath = filePath;
        ResumeSeconds = resumeSeconds;
        DurationSeconds = durationSeconds;
        if (subtitles != null)
        {
            _subtitles = subtitles;
            _subtitleBadges = subtitles.Select(SubtitleBadgeModel.FromDetectedSubtitle).ToList();
        }

        var artCandidates = new List<string?>();
        if (!string.IsNullOrWhiteSpace(stillReference))
        {
            artCandidates.Add(stillReference);
        }
        if (fallbackArtReferences != null)
        {
            artCandidates.AddRange(fallbackArtReferences);
        }

        if (artCandidates.Count > 0)
        {
            _artwork = new ArtworkLoader(artCandidates, () =>
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ArtworkSource)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ArtworkVisibility)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FallbackArtVisibility)));
            });
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public int ShowId { get; }
    public int SeasonNumber { get; }
    public int EpisodeNumber { get; }
    public int EpisodeId { get; }
    public string ThumbnailLabel { get; }
    public string Title { get; }
    public string Meta { get; }
    public string? StillReference { get; }
    public string Overview { get; }
    public Visibility OverviewVisibility => !string.IsNullOrWhiteSpace(Overview) ? Visibility.Visible : Visibility.Collapsed;
    public string AirDate { get; }
    public string? FilePath { get; }
    private IReadOnlyList<DetectedSubtitle>? _subtitles;
    public IReadOnlyList<DetectedSubtitle> Subtitles
    {
        get => _subtitles ?? [];
        set
        {
            if (!ReferenceEquals(_subtitles, value))
            {
                _subtitles = value;
                SubtitleBadges = value.Select(SubtitleBadgeModel.FromDetectedSubtitle).ToList();
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Subtitles)));
            }
        }
    }

    private IReadOnlyList<SubtitleBadgeModel>? _subtitleBadges;
    public IReadOnlyList<SubtitleBadgeModel> SubtitleBadges
    {
        get => _subtitleBadges ?? [];
        set
        {
            if (!ReferenceEquals(_subtitleBadges, value))
            {
                _subtitleBadges = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SubtitleBadges)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasSubtitleBadges)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SubtitleBadgesVisibility)));
            }
        }
    }

    public bool HasSubtitleBadges => (_subtitleBadges?.Count ?? 0) > 0;
    public Visibility SubtitleBadgesVisibility => HasSubtitleBadges ? Visibility.Visible : Visibility.Collapsed;

    public ImageSource? ArtworkSource => _artwork?.Source;
    public Visibility ArtworkVisibility => ArtworkSource is not null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FallbackArtVisibility => ArtworkSource is null ? Visibility.Visible : Visibility.Collapsed;

    public string FormattedTitle
    {
        get
        {
            var epLabel = LocalizationService.Digits(LocalizationService.Format("EpisodeNumberFormat", EpisodeNumber));
            return ShowFormatting.FormatEpisodeDisplayTitle(epLabel, SeasonNumber, EpisodeNumber, Title);
        }
    }

    public string SubtitleMeta
    {
        get
        {
            var list = new List<string>();
            if (!string.IsNullOrWhiteSpace(Meta))
            {
                list.Add(Meta);
            }
            if (!string.IsNullOrWhiteSpace(AirDate))
            {
                list.Add(AirDate);
            }
            return LocalizationService.Digits(string.Join(" · ", list));
        }
    }

    public bool Watched
    {
        get => _watched;
        set
        {
            if (_watched != value)
            {
                _watched = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Watched)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(WatchedVisibility)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(MarkWatchedLabel)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasResumeProgress)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ResumeProgressVisibility)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ResumeBarVisibility)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ResumeBadgeText)));
            }
        }
    }

    public Visibility WatchedVisibility => _watched ? Visibility.Visible : Visibility.Collapsed;

    public double? ResumeSeconds { get; }
    public double? DurationSeconds { get; }
    public bool HasResumeProgress => !_watched && ResumeSeconds is >= 10.0;
    public Visibility ResumeProgressVisibility => HasResumeProgress ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ResumeBarVisibility => (HasResumeProgress && DurationSeconds is > 0) ? Visibility.Visible : Visibility.Collapsed;
    public double ResumeProgressPercent => (HasResumeProgress && DurationSeconds is > 0)
        ? Math.Clamp(100.0 * ResumeSeconds!.Value / DurationSeconds.Value, 0, 100)
        : 0;
    public string ResumeBadgeText => HasResumeProgress
        ? LocalizationService.Digits(LocalizationService.Format("ResumeFromFormat", AppServices.FormatResumeTimestamp(ResumeSeconds!.Value)))
        : string.Empty;

    public int? UserRating
    {
        get => _userRating;
        set
        {
            if (_userRating != value)
            {
                _userRating = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UserRating)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UserRatingLabel)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UserRatingGlyph)));
            }
        }
    }

    public string UserRatingLabel => _userRating is > 0
        ? RatingFlyoutHelper.FormatFiveScaleCompact(_userRating.Value)
        : string.Empty;

    public string UserRatingGlyph => _userRating is > 0 ? "\uE735" : "\uE734";

    public bool HasLocalFile
    {
        get => _hasLocalFile;
        set
        {
            if (_hasLocalFile != value)
            {
                _hasLocalFile = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasLocalFile)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanOpenFile)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanMarkWatched)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasActions)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanPlayOrRelink)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanDownloadSubtitlesVisibility)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RowOpacity)));
            }
        }
    }

    public bool IsFileMissing
    {
        get => _isFileMissing;
        set
        {
            if (_isFileMissing != value)
            {
                _isFileMissing = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsFileMissing)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsMissing)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasActions)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanOpenFile)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanPlayOrRelink)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PlayOrRelinkGlyph)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PlayOrRelinkLabel)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanMarkWatched)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanDownloadSubtitlesVisibility)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RowOpacity)));
            }
        }
    }

    public bool StorageUnavailable
    {
        get => _storageUnavailable;
        set
        {
            if (_storageUnavailable != value)
            {
                _storageUnavailable = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StorageUnavailable)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanOpenFile)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanPlayOrRelink)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanDownloadSubtitlesVisibility)));
            }
        }
    }

    public EpisodeActionLabels Labels { get; }

    public string MarkWatchedLabel => _watched
        ? (!string.IsNullOrWhiteSpace(Labels.UnmarkWatched) ? Labels.UnmarkWatched : Labels.MarkWatched)
        : Labels.MarkWatched;

    public bool IsMissing => _isFileMissing;
    public bool IsNextEpisode
    {
        get => _isNextEpisode;
        set
        {
            if (_isNextEpisode != value)
            {
                _isNextEpisode = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsNextEpisode)));
            }
        }
    }
    public bool CanMarkWatched => _hasLocalFile || _isFileMissing || EpisodeId > 0;
    public bool CanOpenFile => _hasLocalFile && !_storageUnavailable && !_isFileMissing;
    public Visibility CanDownloadSubtitlesVisibility => CanOpenFile ? Visibility.Visible : Visibility.Collapsed;
    // Review 2026-12-28 must-fix: relinking a MISSING file does not need the
    // old storage, so StorageUnavailable must not block it (CanOpenFile
    // already excludes unavailable storage for the play case).
    public bool CanPlayOrRelink => CanOpenFile || _isFileMissing;
    public string PlayOrRelinkGlyph => _isFileMissing ? "\uE71B" : "\uE768";
    public string PlayOrRelinkLabel => _isFileMissing
        ? (!string.IsNullOrWhiteSpace(Labels.Relink) ? Labels.Relink : "Relink")
        : Labels.Play;
    public bool HasActions => _hasLocalFile || _isFileMissing || EpisodeId > 0;
    public double RowOpacity => (_hasLocalFile || _isFileMissing) ? 1.0 : 0.8;
}

/// <summary>Localized labels shared by every episode row, so templates never call the service.</summary>
public sealed record EpisodeActionLabels(
    string Watched,
    string MarkWatched,
    string Missing,
    string Play,
    string OpenFolder,
    string More,
    string StorageUnavailable = "",
    string UnmarkWatched = "",
    string Relink = "");

/// <summary>A durable history snapshot rendered on Home, including unavailable catalog entries.</summary>
public sealed class WatchHistoryCardRecord : INotifyPropertyChanged
{
    private readonly ArtworkLoader _artwork;

    public WatchHistoryCardRecord(
        int eventId,
        WatchEventMediaKind mediaKind,
        int? movieId,
        int? showId,
        string title,
        string context,
        string watchedAt,
        bool isAvailable,
        string availabilityText,
        IEnumerable<string?> artworkReferences,
        int? year = null)
    {
        EventId = eventId;
        MediaKind = mediaKind;
        MovieId = movieId;
        ShowId = showId;
        Title = title;
        Context = context;
        WatchedAt = watchedAt;
        IsAvailable = isAvailable;
        AvailabilityText = availabilityText;
        Year = year;
        _artwork = new ArtworkLoader(artworkReferences, () =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ArtworkSource))));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public int EventId { get; }
    public WatchEventMediaKind MediaKind { get; }
    public int? MovieId { get; }
    public int? ShowId { get; }
    public string Title { get; }
    public string Context { get; }
    public string WatchedAt { get; }
    public bool IsAvailable { get; }
    public string AvailabilityText { get; }
    public int? Year { get; }
    public string AccessibleName => string.Join(", ", new[] { Title, Context, WatchedAt, AvailabilityText }
        .Where(value => !string.IsNullOrWhiteSpace(value)));
    public ImageSource? ArtworkSource => _artwork.Source;
}

/// <summary>An upcoming TV episode card rendered on Home with countdown badge and show navigation.</summary>
public sealed class UpcomingEpisodeCardRecord : INotifyPropertyChanged
{
    private readonly ArtworkLoader _artwork;

    public UpcomingEpisodeCardRecord(
        int episodeId,
        int showId,
        string showTitle,
        int? showYear,
        string episodeLine,
        string airDateBadge,
        string airDateFull,
        IEnumerable<string?> artworkReferences)
    {
        EpisodeId = episodeId;
        ShowId = showId;
        ShowTitle = showTitle;
        ShowYear = showYear;
        EpisodeLine = episodeLine;
        AirDateBadge = airDateBadge;
        AirDateFull = airDateFull;
        _artwork = new ArtworkLoader(artworkReferences, () =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ArtworkSource))));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public int EpisodeId { get; }
    public int ShowId { get; }
    public string ShowTitle { get; }
    public int? ShowYear { get; }
    public string EpisodeLine { get; }
    public string AirDateBadge { get; }
    public string AirDateFull { get; }
    public string AutomationId => $"HomeUpcomingCard_{EpisodeId}";
    public string AccessibleName => string.Join(", ", new[] { ShowTitle, EpisodeLine, AirDateBadge, AirDateFull }
        .Where(value => !string.IsNullOrWhiteSpace(value)));
    public ImageSource? ArtworkSource => _artwork.Source;
}

/// <summary>
/// Lazy artwork source shared by the Home landscape cards. It is intentionally UI-only: references
/// remain application DTO data and the cache/download implementation stays behind AppServices.
/// </summary>
internal sealed class ArtworkLoader
{
    internal static readonly SemaphoreSlim DownloadSemaphore = new(4, 4);

    private readonly string[] _references;
    private readonly Action _changed;
    private ImageSource? _source;
    private bool _requested;
    private DateTime _retryAfterUtc;
    private string? _failedPath;
    private DateTime _failedAtUtc;

    private BitmapImage CreateImage(string path)
    {
        var image = new BitmapImage(new Uri(path))
        {
            DecodePixelWidth = 360,
            DecodePixelType = DecodePixelType.Logical,
        };
        image.ImageFailed += (_, _) =>
        {
            if (!ReferenceEquals(_source, image))
            {
                return;
            }
            _source = null;
            _requested = false;
            _failedPath = path;
            _failedAtUtc = DateTime.UtcNow;
            _changed();
        };
        return image;
    }

    private bool IsRecentlyFailed(string path) =>
        string.Equals(_failedPath, path, StringComparison.OrdinalIgnoreCase)
        && DateTime.UtcNow - _failedAtUtc < TimeSpan.FromMinutes(5);

    public ArtworkLoader(IEnumerable<string?> references, Action changed)
    {
        _references = references
            .Where(reference => !string.IsNullOrWhiteSpace(reference))
            .Select(reference => reference!.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        _changed = changed;
    }

    public ImageSource? Source
    {
        get
        {
            if (_source is not null || _references.Length == 0 || !AppServices.IsAvailable)
            {
                return _source;
            }

            // Prefer any already-cached alternative over starting a download for the first choice.
            var candidates = _references;
            foreach (var reference in candidates)
            {
                var cached = AppServices.TryGetCachedPosterPathInMemory("TMDB", reference);
                if (cached is not null && !IsRecentlyFailed(cached))
                {
                    return _source = CreateImage(cached);
                }
            }

            if (!_requested && DateTime.UtcNow >= _retryAfterUtc)
            {
                _requested = true;
                _ = Task.Run(LoadAsync);
            }

            return null;
        }
    }

    private async Task LoadAsync()
    {
        foreach (var reference in _references)
        {
            if (!await DownloadSemaphore.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false))
            {
                _requested = false;
                return;
            }
            try
            {
                var downloaded = await AppServices.Poster.EnsurePosterCachedAsync("TMDB", reference).ConfigureAwait(false);
                if (downloaded is null || !File.Exists(downloaded) || IsRecentlyFailed(downloaded))
                {
                    continue;
                }

                var enqueued = AppServices.UiDispatcherQueue?.TryEnqueue(() =>
                {
                    if (_source is null)
                    {
                        _source = CreateImage(downloaded);
                        _changed();
                    }
                }) == true;
                if (enqueued)
                {
                    return;
                }
            }
            catch (Exception)
            {
                // Artwork is optional. Try the next snapshot/reference and leave the local fallback.
            }
            finally
            {
                DownloadSemaphore.Release();
            }
        }

        // Every reference failed this round: reset the requested flag (with a cooldown) so a
        // transient failure retries on a later bind instead of never.
        _requested = false;
        _retryAfterUtc = DateTime.UtcNow + TimeSpan.FromSeconds(30);
    }
}

public static class ShowFormatting
{
    /// <summary>Season 0 is the TMDB Specials slot; its tile reads "SP" rather than "S00".</summary>
    public static string SeasonArtLabel(int number) =>
        number == 0 ? "SP" : "S" + number.ToString("00", CultureInfo.InvariantCulture);

    /// <summary>The season header: a real season 0 reads as the localized "Specials", not "Season 0".</summary>
    public static string SeasonLabel(int number) =>
        number == 0
            ? LocalizationService.Text("Specials")
            : LocalizationService.Format("SeasonFormat", number);

    public static string EpisodeThumbnailLabel(int number) =>
        "E" + number.ToString("00", CultureInfo.InvariantCulture);

    public static string EpisodeCode(int season, int episode) =>
        "S" + season.ToString("00", CultureInfo.InvariantCulture) +
        "E" + episode.ToString("00", CultureInfo.InvariantCulture);

    public static string FormatEpisodeDisplayTitle(string epLabel, int seasonNumber, int episodeNumber, string? title)
    {
        if (IsGenericEpisodeTitle(title, epLabel, seasonNumber, episodeNumber))
        {
            return epLabel;
        }

        return $"{epLabel} · {title!.Trim()}";
    }

    public static bool IsGenericEpisodeTitle(string? title, string epLabel, int seasonNumber, int episodeNumber)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return true;
        }

        var trimmed = title.Trim();
        if (string.Equals(trimmed, epLabel, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, EpisodeCode(seasonNumber, episodeNumber), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var n = episodeNumber.ToString(CultureInfo.InvariantCulture);
        var nPadded = episodeNumber.ToString("00", CultureInfo.InvariantCulture);

        return MatchesGenericEpisodeNumber(trimmed, n)
            || (!string.Equals(n, nPadded, StringComparison.Ordinal) && MatchesGenericEpisodeNumber(trimmed, nPadded));
    }

    private static bool MatchesGenericEpisodeNumber(string trimmedTitle, string numberText) =>
        string.Equals(trimmedTitle, $"Episode {numberText}", StringComparison.OrdinalIgnoreCase)
        || string.Equals(trimmedTitle, $"الحلقة {numberText}", StringComparison.OrdinalIgnoreCase)
        || string.Equals(trimmedTitle, $"Ep {numberText}", StringComparison.OrdinalIgnoreCase)
        || string.Equals(trimmedTitle, $"Ep. {numberText}", StringComparison.OrdinalIgnoreCase)
        || string.Equals(trimmedTitle, $"E{numberText}", StringComparison.OrdinalIgnoreCase);
}
