using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TBDMovies.Application.Dto;
using TBDMovies.Application.External;
using TBDMovies.Application.Repositories;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Shows;
using TBDMovies.Domain.Media.Discovery;
using TBDMovies.Domain.Metadata.Contracts;

namespace TBDMovies.Application.Services;

/// <summary>
/// Stage of a background media folder scan.
/// </summary>
public enum FolderScanStage
{
    Discovering,
    Validating,
    Matching,
    Completed
}

/// <summary>
/// Progress update emitted by <see cref="MediaFolderScanService"/>.
/// </summary>
public sealed record FolderScanProgress(
    FolderScanStage Stage,
    string FolderPath,
    int Processed,
    int Total,
    string? CurrentFilePath = null);

/// <summary>
/// A discovered, unregistered media item paired with its validation and metadata preview state.
/// </summary>
public sealed record ScannedMediaItem(
    DiscoveredMedia Item,
    MediaFolderEntry SourceFolder,
    ImportMetadataPreview Preview,
    bool IsValidForImport,
    string? ValidationError = null);

/// <summary>
/// Aggregated results of scanning one or more <see cref="MediaFolderEntry"/> roots.
/// </summary>
public sealed record FolderScanResult(
    IReadOnlyList<ScannedMediaItem> ConfidentMatches,
    IReadOnlyList<ScannedMediaItem> NeedsReview,
    IReadOnlyList<DiscoveredMedia> UnregisteredFiles,
    IReadOnlyList<DiscoveredMedia> DiscoveryErrors);

/// <summary>
/// An unregistered media file paired with the configured folder entry where it was found.
/// </summary>
public sealed record UnregisteredFileEntry(DiscoveredMedia Item, MediaFolderEntry SourceFolder);

/// <summary>
/// Validation and preparation outcome for a manually picked file.
/// </summary>
public sealed record ManualFilePreparationResult(
    string FilePath,
    bool IsApproved,
    bool IsAlreadyRegistered,
    bool IsValid,
    DiscoveredMedia? Item = null,
    string? FailureReason = null);

/// <summary>
/// Read-only media folder scanner and review helper that respects <see cref="MediaFolderEntry"/>
/// configuration (<see cref="MediaFolderKind"/> and <c>Enabled</c>), approved roots, and
/// file-readiness validation without moving or deleting files.
/// </summary>
public sealed class MediaFolderScanService
{
    private readonly IMediaDiscoveryService _discovery;
    private readonly IImportFileValidator _fileValidator;
    private readonly ImportService _importService;
    private readonly MetadataMatchingService? _matchingService;
    private readonly ISettingsRepository? _settings;

    public MediaFolderScanService(
        IMediaDiscoveryService discovery,
        IImportFileValidator fileValidator,
        ImportService importService,
        MetadataMatchingService? matchingService = null,
        ISettingsRepository? settings = null)
    {
        _discovery = discovery ?? throw new ArgumentNullException(nameof(discovery));
        _fileValidator = fileValidator ?? throw new ArgumentNullException(nameof(fileValidator));
        _importService = importService ?? throw new ArgumentNullException(nameof(importService));
        _matchingService = matchingService;
        _settings = settings;
    }

    /// <summary>
    /// Scans all enabled <c>ui_media_folders</c> entries from settings.
    /// </summary>
    public async Task<FolderScanResult> ScanEnabledFoldersAsync(
        bool recursive = true,
        IProgress<FolderScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var entries = GetEnabledMediaFolders();
        var confident = new List<ScannedMediaItem>();
        var needsReview = new List<ScannedMediaItem>();
        var unregistered = new List<DiscoveredMedia>();
        var errors = new List<DiscoveredMedia>();

        // Audit 2026-12-29 B: overlapping enabled folders (a parent and its child both
        // configured) discover the same file twice; without dedupe it is validated,
        // metadata-previewed and offered for import twice.
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenUnregisteredPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var partial = await ScanFolderAsync(entry, recursive, progress, cancellationToken).ConfigureAwait(false);
            confident.AddRange(partial.ConfidentMatches.Where(item => seenPaths.Add(NormalizePathKey(item.Item.Path))));
            needsReview.AddRange(partial.NeedsReview.Where(item => seenPaths.Add(NormalizePathKey(item.Item.Path))));
            unregistered.AddRange(partial.UnregisteredFiles.Where(item => seenUnregisteredPaths.Add(NormalizePathKey(item.Path))));
            errors.AddRange(partial.DiscoveryErrors);
        }

        return new FolderScanResult(confident, needsReview, unregistered, errors);
    }

    /// <summary>
    /// Scans a single <see cref="MediaFolderEntry"/> off the calling thread, respecting
    /// <see cref="MediaFolderEntry.Enabled"/> and <see cref="MediaFolderEntry.Kind"/>.
    /// </summary>
    public async Task<FolderScanResult> ScanFolderAsync(
        MediaFolderEntry folder,
        bool recursive = true,
        IProgress<FolderScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(folder);
        cancellationToken.ThrowIfCancellationRequested();

        if (!folder.Enabled || string.IsNullOrWhiteSpace(folder.Path))
        {
            return EmptyResult();
        }

        var discovered = await DiscoverForFolderAsync(folder, recursive, progress, cancellationToken)
            .ConfigureAwait(false);

        var errors = new List<DiscoveredMedia>();
        var candidates = new List<DiscoveredMedia>();
        var registeredPaths = discovered.Any(item =>
            item.Classification != DiscoveryClassification.Error
            && MatchesFolderKind(item.Classification, folder.Kind))
            ? _importService.GetRegisteredMediaPathKeys()
            : null;
        foreach (var item in discovered)
        {
            if (item.Classification == DiscoveryClassification.Error)
            {
                errors.Add(item);
            }
            else if (MatchesFolderKind(item.Classification, folder.Kind)
                     && !ImportService.IsMediaFileRegistered(item.Path, registeredPaths!))
            {
                candidates.Add(item);
            }
        }

        var confident = new List<ScannedMediaItem>();
        var needsReview = new List<ScannedMediaItem>();
        var total = candidates.Count;

        for (var i = 0; i < total; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = candidates[i];

            progress?.Report(new FolderScanProgress(FolderScanStage.Validating, folder.Path, i + 1, total, item.Path));
            var (isValid, validationError) = await ValidateItemAsync(item, cancellationToken).ConfigureAwait(false);

            ImportMetadataPreview preview;
            if (isValid)
            {
                progress?.Report(new FolderScanProgress(FolderScanStage.Matching, folder.Path, i + 1, total, item.Path));
                preview = await _importService.PreviewMetadataAsync(item, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                preview = new ImportMetadataPreview(ImportItemStatus.NeedsMatch, Failure: validationError);
            }

            var scanned = new ScannedMediaItem(item, folder, preview, isValid, validationError);
            if (isValid && preview.Status == ImportItemStatus.Matched)
            {
                confident.Add(scanned);
            }
            else
            {
                needsReview.Add(scanned);
            }
        }

        progress?.Report(new FolderScanProgress(FolderScanStage.Completed, folder.Path, total, total));
        return new FolderScanResult(confident, needsReview, candidates, errors);
    }

    /// <summary>
    /// Lists all unregistered media files across enabled <c>ui_media_folders</c> roots.
    /// </summary>
    public async Task<IReadOnlyList<UnregisteredFileEntry>> ListUnregisteredFilesAsync(
        bool recursive = true,
        IProgress<FolderScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var entries = GetEnabledMediaFolders();
        var results = new List<UnregisteredFileEntry>();
        if (entries.Count == 0)
        {
            return results;
        }

        var registeredPaths = _importService.GetRegisteredMediaPathKeys();
        // Audit 2026-12-29 B: overlapping enabled folders must not list a file twice.
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var discovered = await DiscoverForFolderAsync(entry, recursive, progress, cancellationToken)
                .ConfigureAwait(false);

            foreach (var item in discovered)
            {
                if (item.Classification != DiscoveryClassification.Error
                    && MatchesFolderKind(item.Classification, entry.Kind)
                    && !ImportService.IsMediaFileRegistered(item.Path, registeredPaths)
                    && seenPaths.Add(NormalizePathKey(item.Path)))
                {
                    results.Add(new UnregisteredFileEntry(item, entry));
                }
            }
        }

        return results;
    }

    /// <summary>
    /// Validates and prepares manually picked file paths, rejecting paths outside approved roots,
    /// already-registered files, and locked/incomplete files.
    /// </summary>
    public async Task<IReadOnlyList<ManualFilePreparationResult>> AddFilesManuallyAsync(
        IEnumerable<string> filePaths,
        IReadOnlyList<string>? approvedRootsOverride = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filePaths);
        var approvedRoots = approvedRootsOverride
            ?? ApprovedRootsReader.ResolveApprovedRoots(_settings, verifyDirectoryExists: false);

        var results = new List<ManualFilePreparationResult>();
        foreach (var rawPath in filePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            results.Add(await PrepareSingleManualFileAsync(rawPath, approvedRoots, cancellationToken).ConfigureAwait(false));
        }

        return results;
    }

    /// <summary>
    /// Updates metadata for an existing movie without re-registering or duplicating its media files.
    /// </summary>
    public Task<Movie> FixMatchAsync(
        int movieId,
        MovieCandidate candidate,
        bool reviewMatch = false,
        CancellationToken cancellationToken = default)
    {
        if (_matchingService is null)
            throw new InvalidOperationException("Metadata matching service is not configured.");

        return _matchingService.MatchMovieAsync(movieId, candidate, cancellationToken, reviewMatch: reviewMatch);
    }

    /// <summary>
    /// Updates metadata for an existing TV show without re-registering or duplicating its episode files.
    /// </summary>
    public Task<TvShow> FixMatchAsync(
        int showId,
        TvCandidate candidate,
        bool fetchEpisodes = true,
        CancellationToken cancellationToken = default)
    {
        if (_matchingService is null)
            throw new InvalidOperationException("Metadata matching service is not configured.");

        return _matchingService.MatchTvShowAsync(showId, candidate, fetchEpisodes, cancellationToken);
    }

    private IReadOnlyList<MediaFolderEntry> GetEnabledMediaFolders()
    {
        var raw = _settings?.Get("ui_media_folders");
        return MediaFolderConfigCodec.Parse(raw)
            .Where(entry => entry.Enabled)
            .ToArray();
    }

    private Task<IReadOnlyList<DiscoveredMedia>> DiscoverForFolderAsync(
        MediaFolderEntry folder,
        bool recursive,
        IProgress<FolderScanProgress>? progress,
        CancellationToken cancellationToken)
    {
        return Task.Run(() => _discovery.Discover(
            folder.Path,
            recursive,
            (discovered, _, current) => progress?.Report(
                new FolderScanProgress(FolderScanStage.Discovering, folder.Path, discovered, discovered, current)),
            () => cancellationToken.IsCancellationRequested), cancellationToken);
    }

    private async Task<(bool IsValid, string? Error)> ValidateItemAsync(
        DiscoveredMedia item,
        CancellationToken cancellationToken)
    {
        try
        {
            await Task.Run(() => _fileValidator.Validate(item, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
            return (true, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            return (false, ex.Message);
        }
    }

    private async Task<ManualFilePreparationResult> PrepareSingleManualFileAsync(
        string? rawPath,
        IReadOnlyList<string> approvedRoots,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(rawPath) || !Path.IsPathFullyQualified(rawPath.Trim()))
        {
            return new ManualFilePreparationResult(rawPath ?? string.Empty, false, false, false, FailureReason: "Path must be absolute.");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(rawPath.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new ManualFilePreparationResult(rawPath, false, false, false, FailureReason: ex.Message);
        }

        if (!IsPathWithinApprovedRoots(fullPath, approvedRoots))
        {
            return new ManualFilePreparationResult(fullPath, false, false, false, FailureReason: "Path is outside approved media roots.");
        }

        if (_importService.IsMediaFileRegistered(fullPath))
        {
            return new ManualFilePreparationResult(fullPath, true, true, false, FailureReason: "File is already registered in the library.");
        }

        var parentDir = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(parentDir))
        {
            return new ManualFilePreparationResult(fullPath, true, false, false, FailureReason: "File has no parent directory.");
        }

        var discovered = await Task.Run(() => _discovery.Discover(
            parentDir,
            recursive: false,
            isCancelled: () => cancellationToken.IsCancellationRequested), cancellationToken).ConfigureAwait(false);

        var match = discovered.FirstOrDefault(item =>
            item.Classification != DiscoveryClassification.Error
            && string.Equals(Path.GetFullPath(item.Path), fullPath, StringComparison.OrdinalIgnoreCase));

        if (match is null)
        {
            return new ManualFilePreparationResult(fullPath, true, false, false, FailureReason: "File could not be discovered as a supported media item.");
        }

        var (isValid, validationError) = await ValidateItemAsync(match, cancellationToken).ConfigureAwait(false);
        return isValid
            ? new ManualFilePreparationResult(fullPath, true, false, true, Item: match)
            : new ManualFilePreparationResult(fullPath, true, false, false, Item: match, FailureReason: validationError);
    }

    private static bool MatchesFolderKind(DiscoveryClassification classification, MediaFolderKind kind) =>
        kind switch
        {
            MediaFolderKind.Movies => classification == DiscoveryClassification.MovieCandidate,
            MediaFolderKind.Tv => classification == DiscoveryClassification.TvEpisodeCandidate,
            MediaFolderKind.Auto or MediaFolderKind.Mixed =>
                classification is DiscoveryClassification.MovieCandidate or DiscoveryClassification.TvEpisodeCandidate,
            _ => false
        };

    private static bool IsPathWithinApprovedRoots(string candidateFullPath, IReadOnlyList<string> approvedRoots)
    {
        foreach (var rawRoot in approvedRoots)
        {
            if (string.IsNullOrWhiteSpace(rawRoot) || !Path.IsPathFullyQualified(rawRoot))
                continue;

            var root = Path.GetFullPath(rawRoot.Trim());
            var relative = Path.GetRelativePath(root, candidateFullPath);
            if (relative == "."
                || (!relative.Equals("..", StringComparison.Ordinal)
                    && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                    && !Path.IsPathRooted(relative)))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizePathKey(string path)
    {
        try
        {
            return Path.GetFullPath(path.Trim());
        }
        catch
        {
            return path.Trim();
        }
    }

    private static FolderScanResult EmptyResult() =>
        new(
            Array.Empty<ScannedMediaItem>(),
            Array.Empty<ScannedMediaItem>(),
            Array.Empty<DiscoveredMedia>(),
            Array.Empty<DiscoveredMedia>());
}
