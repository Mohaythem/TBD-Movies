using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Media.Discovery;
using TBDMovies.UI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace TBDMovies.UI.Models;

/// <summary>One associated local file shown in the Movie Details media-files list.</summary>
public sealed record MovieFileRecord(
    string FileName,
    string FilePath,
    string Extension,
    string Availability,
    string Facts = "",
    string AvailabilityKey = "UnknownMedia",
    int MediaFileId = 0,
    bool IsPrimary = false,
    bool IsPresent = true,
    IReadOnlyList<SubtitleBadgeModel>? Subtitles = null)
{
    public Visibility PrimaryBadgeVisibility => IsPrimary ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SetPrimaryButtonVisibility => !IsPrimary ? Visibility.Visible : Visibility.Collapsed;
    public bool CanPlayOrOpen => IsPresent && AvailabilityKey != "Missing" && AvailabilityKey != "StorageUnavailable";
    public Visibility SubtitlesVisibility => (Subtitles?.Count ?? 0) > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string PrimaryLabel => LocalizationService.Text("PrimaryVersion");
    public string SetPrimaryLabel => LocalizationService.Text("SetAsPrimary");
    public string PlayLabel => LocalizationService.Text("PlayThisVersion");
    public string OpenFolderLabel => LocalizationService.Text("OpenThisFolder");
    public string CopyPathLabel => LocalizationService.Text("CopyThisPath");
}

/// <summary>One configured media root in Settings, with its per-row Kind, Enabled, Scan, Replace, and Remove actions.</summary>
public sealed record MediaFolderRow(string Path, MediaFolderKind Kind, bool Enabled)
{
    public int KindIndex => (int)Kind;
    public string ReplaceLabel => LocalizationService.Text("ReplaceFolder");
    public string RemoveLabel => LocalizationService.Text("RemoveFolder");
    public string ScanNowLabel => LocalizationService.Text("ScanNow");
    public string EnabledLabel => LocalizationService.Text("FolderEnabled");
    public string KindAutoLabel => LocalizationService.Text("FolderKindAuto");
    public string KindMoviesLabel => LocalizationService.Text("FolderKindMovies");
    public string KindTvLabel => LocalizationService.Text("FolderKindTv");
    public string KindMixedLabel => LocalizationService.Text("FolderKindMixed");
}

public sealed record MovieRecord(
    int Id,
    string Title,
    int Year,
    string Runtime,
    double Rating,
    IReadOnlyList<string> Genres,
    string Overview,
    string? OriginalTitle = null,
    string? Preference = null,
    bool InWatchlist = false,
    bool HasLocalFile = false,
    string? FileName = null,
    string? FilePath = null,
    string? FileFacts = null,
    IReadOnlyList<WatchHistoryRecord>? WatchHistory = null,
    int? MediaFileId = null,
    string? PosterReference = null,
    int FileCount = 1,
    IReadOnlyList<MovieFileRecord>? MediaFiles = null,
    bool ReviewMatch = false,
    bool HasPendingMetadata = false,
    DateTimeOffset DateAdded = default,
    DateTimeOffset? LastOpenedAt = null,
    string? BackdropReference = null,
    string? CustomDisplayTitle = null,
    string? CanonicalTitle = null,
    bool Watched = false,
    string? ExternalId = null,
    string? Tagline = null,
    int? CollectionId = null,
    string? CollectionName = null) : INotifyPropertyChanged
{
    public DateTimeOffset? LastOpenedAt { get; private set; } = LastOpenedAt;
    public string? PosterReference { get; private set; } = PosterReference;

    internal void RecordOpened(DateTimeOffset openedAt) => LastOpenedAt = openedAt;

    internal void UpdatePosterReference(string posterReference)
    {
        if (string.IsNullOrWhiteSpace(posterReference)
            || string.Equals(PosterReference, posterReference, StringComparison.Ordinal))
        {
            return;
        }

        PosterReference = posterReference;
        _posterSource = null;
        _posterRequested = false;
        _posterRetryAfterUtc = default;
        _posterFailedPath = null;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PosterSource)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPosterMissing)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// A subtle "N files" badge shown on the card only when a movie owns more than one local file
    /// (multiple versions/copies). The full per-file detail lives in Movie Details, so the card stays
    /// uncluttered.
    /// </summary>
    public bool HasMultipleFiles => FileCount > 1;

    public Visibility MultiFileBadgeVisibility => FileCount > 1 ? Visibility.Visible : Visibility.Collapsed;

    public string MultiFileBadgeText => LocalizationService.Format("FilesCountFormat", FileCount);

    /// <summary>Every local file associated with this movie, for the Movie Details media-files list.</summary>
    public IReadOnlyList<MovieFileRecord> Files => MediaFiles ?? [];

    public bool HasMultipleFilesListed => (MediaFiles?.Count ?? 0) > 1;

    public Visibility MultiFileListVisibility => (MediaFiles?.Count ?? 0) > 1 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// "Review match" card badge: intentionally hidden on already-matched cards (see commit 7cd5e9c),
    /// shown only when both <see cref="ReviewMatch"/> and <see cref="HasPendingMetadata"/> are true.
    /// </summary>
    public Visibility ReviewMatchBadgeVisibility => ReviewMatch && HasPendingMetadata ? Visibility.Visible : Visibility.Collapsed;

    public string ReviewMatchLabel => LocalizationService.Text("ReviewMatch");

    /// <summary>
    /// Metadata grouping rank for the metadata-first Library order: 0 = confirmed metadata, 1 = metadata
    /// present but Review Match recommended, 2 = no usable metadata. Title and Year retain grouping;
    /// Recent and Date Added order by timestamp independently of metadata.
    /// </summary>
    public int MetadataGroupRank => HasPendingMetadata ? 2 : ReviewMatch ? 1 : 0;

    private ImageSource? _posterSource;
    private bool _posterRequested;
    private ArtworkLoader? _horizontalArtwork;

    /// <summary>Earliest retry after a failed poster download (transient failures must not
    /// leave the card posterless until the model is recreated, but must not spin either).</summary>
    private DateTime _posterRetryAfterUtc;

    /// <summary>Cached file that failed to decode (corrupt/truncated); treated as missing for
    /// a while instead of recreating the same broken bitmap on every bind.</summary>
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

    /// <summary>
    /// Year · runtime · rating, with the parts the catalog does not know yet left out: a movie
    /// registered from a file name has no runtime or rating until metadata enrichment exists, and a
    /// line reading "2024 · · 0.0" would be a fake fact. Digits() keeps the numbers Western when the
    /// line is read inside the right-to-left shell; see LocalizationService.Digits.
    /// </summary>
    public string MetaLine
    {
        get
        {
            var parts = new List<string>(3);

            if (Year > 0)
            {
                parts.Add(Year.ToString(CultureInfo.InvariantCulture));
            }

            if (!string.IsNullOrWhiteSpace(Runtime))
            {
                parts.Add(Runtime);
            }

            if (Rating > 0)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"{Rating:0.0}"));
            }

            return LocalizationService.Digits(string.Join(" · ", parts));
        }
    }

    public string YearText => Year > 0 ? LocalizationService.Number(Year) : string.Empty;

    public Visibility YearVisibility => Year > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string HorizontalSummaryLine => FileCount > 1
        ? LocalizationService.Format("FilesCountFormat", FileCount)
        : string.Empty;

    public bool IsLiked => string.Equals(Preference, "liked", StringComparison.OrdinalIgnoreCase);

    public bool IsBlacklisted => string.Equals(Preference, "blacklisted", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Artwork for the card grids and the details hero. Fetching metadata images is a backend
    /// concern that does not exist yet, so this is null today and every surface draws the
    /// placeholder instead. Both occupy the same fixed 2:3 rectangle and the image is drawn with
    /// UniformToFill, so a real poster later changes the pixels inside the frame and nothing else.
    /// </summary>
    public ImageSource? PosterSource
    {
        get
        {
            if (_posterSource != null)
            {
                return _posterSource;
            }

            if (string.IsNullOrWhiteSpace(PosterReference) || !AppServices.IsAvailable)
            {
                return null;
            }

            var cachedPath = AppServices.TryGetCachedPosterPathInMemory("TMDB", PosterReference);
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
                var posterRef = PosterReference;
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
                                if (PosterReference == posterRef)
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
                        Trace.WriteLine($"[MovieCardModel] EnsurePosterCachedAsync failed for {posterRef}: {ex.Message}");
                    }
                    finally
                    {
                        ArtworkLoader.DownloadSemaphore.Release();
                        if (!succeeded)
                        {
                            // Reset the requested flag (with a cooldown) so a transient
                            // failure retries on a later bind instead of never.
                            _posterRequested = false;
                            _posterRetryAfterUtc = DateTime.UtcNow + TimeSpan.FromSeconds(30);
                        }
                    }
                });
            }

            return null;
        }
    }

    public bool IsPosterMissing => _posterSource is null && (string.IsNullOrWhiteSpace(PosterReference) || !AppServices.IsAvailable || AppServices.TryGetCachedPosterPathInMemory("TMDB", PosterReference) is not { } cached || IsRecentlyFailedPoster(cached));

    /// <summary>Landscape artwork for horizontal Library cards, with the existing poster as view fallback.</summary>
    public ImageSource? HorizontalArtworkSource => HorizontalArtwork.Source;

    public Visibility HorizontalPosterVisibility => HorizontalArtworkSource is null
        ? Visibility.Visible
        : Visibility.Collapsed;

    private ArtworkLoader HorizontalArtwork => _horizontalArtwork ??= new ArtworkLoader(
        new[] { BackdropReference },
        () =>
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HorizontalArtworkSource)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HorizontalPosterVisibility)));
        });

    /// <summary>
    /// A GridView item container takes its accessible name from the item's ToString(), so the
    /// record default would make Narrator read the whole property list of the card.
    /// </summary>
    public override string ToString() => Title;
}

/// <summary>
/// One stored watch event. <paramref name="EventId" /> is the catalog's id: the remove button needs
/// it to call RemoveWatchEvent, so a row without one cannot be removed.
/// </summary>
public sealed record WatchHistoryRecord(string Date, string Label, int? EventId = null);

/// <summary>One watch-history row: the entry plus the localized label of its remove button.</summary>
public sealed record WatchHistoryDisplayRecord(WatchHistoryRecord Entry, string RemoveLabel)
{
    public string Date => Entry.Date;

    public string Label => Entry.Label;
}

/// <summary>
/// A media item rendered inside one of the My Lists collections. It is a movie or a TV show: system lists
/// only ever hold movies, but a custom list can hold either, so the card exposes one set of
/// poster/title/badge properties backed by whichever record it wraps.
/// </summary>
public sealed record ListMediaItem : INotifyPropertyChanged, IDisposable
{
    public MovieRecord? Movie { get; }
    public TVShowRecord? Show { get; }
    private readonly ShowCardItem? _showCard;

    public bool ShowLocalBadge { get; }
    public bool IsLocal { get; }
    public string LocalBadgeText { get; }
    public int? TmdbId { get; }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ListMediaItem(
        MovieRecord movie,
        bool showLocalBadge,
        bool isLocal,
        string localBadgeText,
        int? tmdbId = null)
    {
        Movie = movie;
        ShowLocalBadge = showLocalBadge;
        IsLocal = isLocal;
        LocalBadgeText = localBadgeText;
        TmdbId = tmdbId;
        movie.PropertyChanged += OnSourceChanged;
    }

    public ListMediaItem(
        TVShowRecord show,
        bool showLocalBadge,
        bool isLocal,
        string localBadgeText,
        int? tmdbId = null)
    {
        Show = show;
        _showCard = new ShowCardItem(show, string.Empty);
        ShowLocalBadge = showLocalBadge;
        IsLocal = isLocal;
        LocalBadgeText = localBadgeText;
        TmdbId = tmdbId;
        _showCard.PropertyChanged += OnSourceChanged;
    }

    public void Dispose()
    {
        if (Movie is not null)
        {
            Movie.PropertyChanged -= OnSourceChanged;
        }
        if (_showCard is not null)
        {
            _showCard.PropertyChanged -= OnSourceChanged;
        }
    }

    private void OnSourceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PosterSource) or nameof(IsPosterMissing))
        {
            PropertyChanged?.Invoke(this, e);
        }
    }

    public bool IsShow => Show is not null;

    public string TypeLabel => LocalizationService.Text(IsShow ? "TvShow" : "HomeMovieType");

    public string Title => Movie?.Title ?? Show?.Title ?? string.Empty;

    public string CanonicalTitle => Movie?.CanonicalTitle ?? Show?.CanonicalTitle ?? Title;

    public int Year => Movie?.Year ?? Show?.Year ?? 0;

    public string YearText => Year > 0 ? LocalizationService.Number(Year) : string.Empty;

    public Visibility YearVisibility => Year > 0 ? Visibility.Visible : Visibility.Collapsed;

    public ImageSource? PosterSource => Movie is not null ? Movie.PosterSource : _showCard?.PosterSource;

    public bool IsPosterMissing => Movie is not null ? Movie.IsPosterMissing : (_showCard?.IsPosterMissing ?? true);

    internal void UpdatePosterReference(string posterReference)
    {
        if (Movie is not null)
        {
            Movie.UpdatePosterReference(posterReference);
        }
        else
        {
            _showCard?.UpdatePosterReference(posterReference);
        }
    }

    public bool IsRemote => !IsLocal;

    public override string ToString() => Title;
}

/// <summary>
/// A list on the My Lists page. The tab icons live in the page markup next to their tab, so a
/// definition only carries what the page has to look up: the filter key, the label and whether the
/// list is a built-in one (system lists cannot be renamed or deleted).
/// </summary>
public sealed record MediaListDefinition(string Key, string LabelKey, bool IsSystem);

/// <summary>
/// One row in the Check Library issue list. <paramref name="MediaFileId" /> is the registered file the
/// row is about, so the row action resolves the exact record instead of matching on a file name that
/// two folders can share; a metadata row has no file and leaves it null. <paramref name="MovieId" /> is
/// set only on a metadata-review row and identifies the movie whose metadata the Review action opens; a
/// missing-file row leaves it null. The two id kinds are mutually exclusive: a row is either about a
/// missing file (MediaFileId) or about a movie's metadata (MovieId).
/// </summary>
public sealed record LibraryIssueDisplayRecord(
    string Item,
    string Issue,
    string ActionLabel,
    int? MediaFileId = null,
    string? RelinkLabel = null,
    int? MovieId = null)
{
    public bool HasMediaFile => MediaFileId.HasValue;
    public Visibility HasMediaFileVisibility => MediaFileId.HasValue ? Visibility.Visible : Visibility.Collapsed;
    public Visibility HasMovieIdVisibility => MovieId.HasValue ? Visibility.Visible : Visibility.Collapsed;
    public string EffectiveRelinkLabel => RelinkLabel ?? LocalizationService.Text("Relink");
    public string FixMatchLabel => LocalizationService.Text("FixMatch");
}

public sealed record OperationLogRecord(
    string Id,
    string Timestamp,
    string Time,
    string Operation,
    string Target,
    string Status,
    string Detail,
    bool CanUndo = false)
{
    public bool IsSuccess => string.Equals(Status, "success", StringComparison.OrdinalIgnoreCase);

    public bool NeedsAttention => !IsSuccess;

    public Visibility UndoButtonVisibility => CanUndo ? Visibility.Visible : Visibility.Collapsed;

    public string UndoToolTip => LocalizationService.Text("UndoOperation");
}
