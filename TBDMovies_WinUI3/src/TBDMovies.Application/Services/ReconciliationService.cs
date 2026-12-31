using System.Collections.Concurrent;
using System.IO;
using TBDMovies.Application.Contracts;
using TBDMovies.Application.Dto;
using TBDMovies.Application.External;
using TBDMovies.Application.Repositories;
using TBDMovies.Domain.Library.Availability;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Media;

namespace TBDMovies.Application.Services;

public enum RelinkFailureKind
{
    FileInaccessible,
    SizeMismatch,
    AlreadyLinked,
}

public sealed class RelinkValidationException : InvalidOperationException
{
    public RelinkFailureKind Kind { get; }
    public string? OwningTitle { get; }
    public long? ExpectedSize { get; }
    public long? ActualSize { get; }

    public RelinkValidationException(
        RelinkFailureKind kind,
        string message,
        string? owningTitle = null,
        long? expectedSize = null,
        long? actualSize = null)
        : base(message)
    {
        Kind = kind;
        OwningTitle = owningTitle;
        ExpectedSize = expectedSize;
        ActualSize = actualSize;
    }
}

public sealed class ReconciliationService : IReconciliationUiActions
{
    private readonly IMediaFileRepository _mediaFiles;
    private readonly IAvailabilityInspector _inspector;
    private readonly IMovieRepository? _movies;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ConcurrentDictionary<string, PreparedRelink> _relinks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PreparedBatchRelink> _batchRelinks = new(StringComparer.Ordinal);

    private readonly ICatalogUnitOfWorkFactory? _uowFactory;
    private readonly ITvEpisodeRepository? _tvEpisodes;

    public ReconciliationService(
        IMediaFileRepository mediaFiles,
        IAvailabilityInspector inspector,
        IMovieRepository? movies = null,
        Func<DateTimeOffset>? clock = null,
        ICatalogUnitOfWorkFactory? uowFactory = null,
        ITvEpisodeRepository? tvEpisodes = null)
    {
        _mediaFiles = mediaFiles;
        _inspector = inspector;
        _movies = movies;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _uowFactory = uowFactory;
        _tvEpisodes = tvEpisodes;
    }

    public LibraryReconciliationProgress ReconcileLibraryFiles(
        Action<LibraryReconciliationProgress>? progress = null,
        Func<bool>? isCancelled = null)
    {
        var files = _mediaFiles.ListAll();
        var checkedCount = 0;
        var missingCount = 0;
        var errors = 0;
        var storageUnavailableCount = 0;

        // Evaluate storage availability once per distinct root, not once per file. A disconnected drive
        // with thousands of files is then a single cheap probe, and no file on it is inspected or written.
        var rootAvailable = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        var pendingUpdates = new List<(int FileId, bool IsMissing, DateTimeOffset? MissingAt, VerifiedMediaFileFacts? Facts)>();

        // Files whose storage was unavailable or whose inspection errored in this pass must
        // never be pruned below: their absence was not confirmed on reachable storage.
        var doNotPruneIds = new HashSet<int>();

        foreach (var file in files.OrderBy(file => IsNetworkPath(file.CurrentPath)))
        {
            if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
            checkedCount++;

            var rootKey = StorageRootKey(file.CurrentPath);
            if (!rootAvailable.TryGetValue(rootKey, out var available))
            {
                available = _inspector.IsStorageAvailable(file.CurrentPath);
                rootAvailable[rootKey] = available;
                if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
            }

            if (!available)
            {
                // Storage unavailable: not deleted media. Do not mark missing and do not rewrite the
                // path. The registration and its last-known state are preserved; reconnecting restores
                // availability on the next pass without re-registration. It is reported separately so a
                // completed check never implies an offline drive's files are available.
                storageUnavailableCount++;
                doNotPruneIds.Add(file.Id);
                progress?.Invoke(new LibraryReconciliationProgress(checkedCount, missingCount, 0, errors, file.CurrentPath, storageUnavailableCount));
                continue;
            }

            var inspection = _inspector.Inspect(file.CurrentPath);
            if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
            if (inspection.Status == AvailabilityInspectionStatus.Missing)
            {
                missingCount++;
                if (file.Status != MediaFileStatus.Missing)
                {
                    pendingUpdates.Add((file.Id, true, _clock(), null));
                }
            }
            else if (inspection.Status == AvailabilityInspectionStatus.Present)
            {
                if (inspection.Size is null)
                {
                    // One malformed inspection must not abort the whole scan (and discard every
                    // other file's pending update): count it as an error and leave the row as is.
                    errors++;
                    doNotPruneIds.Add(file.Id);
                    progress?.Invoke(new LibraryReconciliationProgress(checkedCount, missingCount, 0, errors, file.CurrentPath, storageUnavailableCount));
                    continue;
                }
                var facts = new VerifiedMediaFileFacts(
                    file.CurrentPath,
                    inspection.Size.Value,
                    file.Extension ?? Path.GetExtension(file.CurrentPath),
                    file.Resolution,
                    file.Codec,
                    file.Source,
                    _clock());

                pendingUpdates.Add((file.Id, false, null, facts));
            }
            else if (inspection.Status == AvailabilityInspectionStatus.StorageUnavailable)
            {
                // A root that became unreachable between the batch probe and the per-file inspection.
                storageUnavailableCount++;
                rootAvailable[rootKey] = false;
                doNotPruneIds.Add(file.Id);
            }
            else
            {
                // Error: inspection failed for an access/I/O reason. Non-destructive: leave the row as is.
                errors++;
                doNotPruneIds.Add(file.Id);
            }
            progress?.Invoke(new LibraryReconciliationProgress(checkedCount, missingCount, 0, errors, file.CurrentPath, storageUnavailableCount));
        }

        const int BatchSize = 500;
        ICatalogUnitOfWork? batchUow = null;
        var pendingInBatch = 0;

        void CommitBatch()
        {
            if (batchUow != null)
            {
                try
                {
                    batchUow.Commit();
                }
                finally
                {
                    batchUow.Dispose();
                    batchUow = null;
                    pendingInBatch = 0;
                }
            }
        }

        try
        {
            foreach (var update in pendingUpdates)
            {
                if (isCancelled?.Invoke() == true) throw new OperationCanceledException();

                if (_uowFactory != null)
                {
                    batchUow ??= _uowFactory.Begin();
                    if (update.IsMissing)
                    {
                        batchUow.MediaFiles.MarkMissing(update.FileId, update.MissingAt!.Value);
                    }
                    else
                    {
                        batchUow.MediaFiles.RefreshVerifiedFacts(update.FileId, update.Facts!);
                    }

                    pendingInBatch++;
                    if (pendingInBatch >= BatchSize)
                    {
                        CommitBatch();
                    }
                }
                else if (update.IsMissing)
                {
                    _mediaFiles.MarkMissing(update.FileId, update.MissingAt!.Value);
                }
                else
                {
                    _mediaFiles.RefreshVerifiedFacts(update.FileId, update.Facts!);
                }
            }

            CommitBatch();
            PruneDeadMissingFiles(rootAvailable, doNotPruneIds);
        }
        finally
        {
            batchUow?.Dispose();
        }
        return new LibraryReconciliationProgress(checkedCount, missingCount, 0, errors, null, storageUnavailableCount);
    }

    public int PruneDeadMissingFiles() => PruneDeadMissingFiles(null, null);

    private int PruneDeadMissingFiles(
        Dictionary<string, bool>? knownRootAvailability,
        HashSet<int>? doNotPruneIds)
    {
        // Pruning permanently deletes a registration, so it is gated on the missing file's
        // storage being reachable: a version on a disconnected drive must survive (with its
        // progress/history links) even when a sibling copy is present locally. Reconnecting
        // the drive then restores it without re-import. Availability is probed once per root.
        var rootAvailable = knownRootAvailability is null
            ? new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, bool>(knownRootAvailability, StringComparer.OrdinalIgnoreCase);

        bool IsPrunable(string path, int fileId)
        {
            if (doNotPruneIds is not null && doNotPruneIds.Contains(fileId))
            {
                return false;
            }

            var rootKey = StorageRootKey(path);
            if (!rootAvailable.TryGetValue(rootKey, out var available))
            {
                available = _inspector.IsStorageAvailable(path);
                rootAvailable[rootKey] = available;
            }

            return available;
        }

        if (_uowFactory != null)
        {
            using var uow = _uowFactory.Begin();
            var pruned = PruneDeadMissingFilesCore(uow.MediaFiles, uow.TvEpisodes, IsPrunable);
            uow.Commit();
            return pruned;
        }
        return PruneDeadMissingFilesCore(_mediaFiles, _tvEpisodes, IsPrunable);
    }

    private static int PruneDeadMissingFilesCore(
        IMediaFileRepository mediaFiles,
        ITvEpisodeRepository? tvEpisodes,
        Func<string, int, bool> isPrunable)
    {
        var missingFiles = mediaFiles.ListMissing();
        var pruned = 0;
        foreach (var missingFile in missingFiles)
        {
            if (!isPrunable(missingFile.CurrentPath, missingFile.Id))
            {
                continue;
            }

            if (tvEpisodes != null && tvEpisodes.GetEpisodeIdForMediaFile(missingFile.Id) is int episodeId)
            {
                var epFiles = tvEpisodes.ListMediaFiles(episodeId);
                if (epFiles.Any(f => f.Id != missingFile.Id && f.Status == MediaFileStatus.Present))
                {
                    tvEpisodes.UnlinkMediaFile(missingFile.Id);
                    mediaFiles.Delete(missingFile.Id);
                    pruned++;
                }
            }
            else if (missingFile.MovieId is int movieId)
            {
                var movieFiles = mediaFiles.GetByMovieId(movieId);
                if (movieFiles.Any(f => f.Id != missingFile.Id && f.Status == MediaFileStatus.Present))
                {
                    mediaFiles.Delete(missingFile.Id);
                    pruned++;
                }
            }
        }
        return pruned;
    }

    /// <summary>The storage root used to share one availability probe across every file on it.</summary>
    private static string StorageRootKey(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            return string.IsNullOrEmpty(root) ? path : root;
        }
        catch
        {
            return path;
        }
    }

    private static bool IsNetworkPath(string path) =>
        NetworkPathClassifier.IsNetworkPath(path);

    public RelinkPreview PrepareMediaRelink(int mediaFileId, string candidatePath) =>
        PrepareMediaRelink(mediaFileId, candidatePath, () => false);

    public RelinkPreview PrepareMediaRelink(int mediaFileId, string candidatePath, Func<bool> isCancelled)
    {
        if (isCancelled()) throw new OperationCanceledException();
        var media = _mediaFiles.GetById(mediaFileId) ?? throw new KeyNotFoundException($"Media file {mediaFileId} was not found.");
        if (media.Status != MediaFileStatus.Missing)
            throw new InvalidOperationException("Only a missing media file can be relinked.");
        if (string.IsNullOrWhiteSpace(candidatePath) || !Path.IsPathFullyQualified(candidatePath))
            throw new ArgumentException("Candidate path must be absolute.", nameof(candidatePath));
        var canonical = Path.GetFullPath(candidatePath);
        if (!MediaFormatPolicy.IsSupportedVideoPath(canonical))
            throw new InvalidOperationException($"Unsupported media extension: '{Path.GetExtension(canonical)}'.");
        var inspection = _inspector.Inspect(canonical);
        if (isCancelled()) throw new OperationCanceledException();
        if (inspection.Status != AvailabilityInspectionStatus.Present || inspection.Size is null)
            throw new RelinkValidationException(
                RelinkFailureKind.FileInaccessible,
                "Candidate file does not exist or is not accessible.");
        if (media.FileSize > 0 && inspection.Size != media.FileSize)
            throw new RelinkValidationException(
                RelinkFailureKind.SizeMismatch,
                $"Candidate file size ({inspection.Size:N0} bytes) does not match expected size ({media.FileSize:N0} bytes).",
                expectedSize: media.FileSize,
                actualSize: inspection.Size);
        var owner = _mediaFiles.GetByPath(canonical);
        if (owner is not null && owner.Id != mediaFileId)
        {
            var owningTitle = ResolveOwningTitle(owner);
            throw new RelinkValidationException(
                RelinkFailureKind.AlreadyLinked,
                string.IsNullOrWhiteSpace(owningTitle)
                    ? "Another media record already owns the candidate path."
                    : $"Another media record ('{owningTitle}') already owns the candidate path.",
                owningTitle: owningTitle);
        }
        var targetSize = media.FileSize > 0 ? media.FileSize : inspection.Size.Value;
        var previewId = Guid.NewGuid().ToString("D");
        _relinks[previewId] = new PreparedRelink(media.Id, Path.GetFullPath(media.CurrentPath), canonical, targetSize);
        return new RelinkPreview(previewId, media.Id, canonical, true);
    }

    private string? ResolveOwningTitle(MediaFile owner)
    {
        if (owner.MovieId is int movieId)
        {
            var movie = _movies?.GetById(movieId);
            if (!string.IsNullOrWhiteSpace(movie?.Title))
            {
                return movie.Title;
            }

            if (_uowFactory is not null)
            {
                using var uow = _uowFactory.BeginReadOnly();
                var uowMovie = uow.Movies.GetById(movieId);
                if (!string.IsNullOrWhiteSpace(uowMovie?.Title))
                {
                    return uowMovie.Title;
                }
            }
        }

        if (_uowFactory is not null)
        {
            using var uow = _uowFactory.BeginReadOnly();
            if (uow.TvEpisodes.GetEpisodeIdForMediaFile(owner.Id) is int episodeId)
            {
                var episode = uow.TvEpisodes.GetById(episodeId);
                if (episode is not null)
                {
                    var season = uow.TvSeasons.GetById(episode.SeasonId);
                    if (season is not null)
                    {
                        var show = uow.TvShows.GetById(season.ShowId);
                        if (!string.IsNullOrWhiteSpace(show?.Title))
                        {
                            return show.Title;
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(episode.Title))
                    {
                        return episode.Title;
                    }
                }
            }
        }
        else if (_tvEpisodes is not null && _tvEpisodes.GetEpisodeIdForMediaFile(owner.Id) is int epId)
        {
            var episode = _tvEpisodes.GetById(epId);
            if (!string.IsNullOrWhiteSpace(episode?.Title))
            {
                return episode.Title;
            }
        }

        return null;
    }

    public RelinkResult ConfirmMediaRelink(string previewId) => ConfirmMediaRelink(previewId, () => false);

    public RelinkResult ConfirmMediaRelink(string previewId, Func<bool> isCancelled)
    {
        if (isCancelled()) throw new OperationCanceledException();
        if (!_relinks.TryRemove(previewId, out var prepared))
            throw new KeyNotFoundException("Relink preview is no longer available.");
        var current = _mediaFiles.GetById(prepared.MediaFileId) ?? throw new KeyNotFoundException("Media file was removed.");
        if (current.Status != MediaFileStatus.Missing ||
            !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(current.CurrentPath), Path.GetFullPath(prepared.ExpectedPath)))
            throw new InvalidOperationException("Media record changed after relink preview.");
        if (!MediaFormatPolicy.IsSupportedVideoPath(prepared.CandidatePath))
            throw new InvalidOperationException($"Candidate file changed after relink preview: unsupported extension '{Path.GetExtension(prepared.CandidatePath)}'.");
        var inspection = _inspector.Inspect(prepared.CandidatePath);
        if (isCancelled()) throw new OperationCanceledException();
        if (inspection.Status != AvailabilityInspectionStatus.Present || inspection.Size != prepared.FileSize)
            throw new InvalidOperationException("Candidate file changed after relink preview.");
        // Audit 2026-12-29 B: re-check ownership at confirm time, not only at preview.
        // A record registered for the candidate in between would otherwise surface as a
        // raw path_key unique-violation from Relink instead of the typed AlreadyLinked.
        var owner = _mediaFiles.GetByPath(prepared.CandidatePath);
        if (owner is not null && owner.Id != current.Id)
        {
            var owningTitle = ResolveOwningTitle(owner);
            throw new RelinkValidationException(
                RelinkFailureKind.AlreadyLinked,
                string.IsNullOrWhiteSpace(owningTitle)
                    ? "Another media record already owns the candidate path."
                    : $"Another media record ('{owningTitle}') already owns the candidate path.",
                owningTitle: owningTitle);
        }
        var updated = _mediaFiles.Relink(
            current.Id,
            current.CurrentPath,
            new VerifiedMediaFileFacts(
                prepared.CandidatePath,
                prepared.FileSize,
                current.Extension ?? Path.GetExtension(prepared.CandidatePath),
                current.Resolution,
                current.Codec,
                current.Source,
                _clock()));
        return new RelinkResult(updated, null);
    }

    public void DiscardMediaRelinkPreview(string previewId) => _relinks.TryRemove(previewId, out _);

    /// <summary>
    /// Links an accessible local video file directly to an existing movie record that currently has
    /// no local media file (for example, a cloud-only Trakt movie), clearing its cloud-only flag.
    /// </summary>
    public MediaFile LinkFileToMovie(int movieId, string candidatePath, Func<bool>? isCancelled = null)
    {
        if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
        if (movieId <= 0)
            throw new ArgumentOutOfRangeException(nameof(movieId), "Movie id must be positive.");
        if (string.IsNullOrWhiteSpace(candidatePath) || !Path.IsPathFullyQualified(candidatePath))
            throw new ArgumentException("Candidate path must be absolute.", nameof(candidatePath));

        var canonical = Path.GetFullPath(candidatePath);
        if (!MediaFormatPolicy.IsSupportedVideoPath(canonical))
            throw new InvalidOperationException($"Unsupported media extension: '{Path.GetExtension(canonical)}'.");

        var inspection = _inspector.Inspect(canonical);
        if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
        if (inspection.Status != AvailabilityInspectionStatus.Present || inspection.Size is null)
            throw new RelinkValidationException(
                RelinkFailureKind.FileInaccessible,
                "Candidate file does not exist or is not accessible.");

        var owner = _mediaFiles.GetByPath(canonical);
        if (owner is not null)
        {
            var owningTitle = ResolveOwningTitle(owner);
            throw new RelinkValidationException(
                RelinkFailureKind.AlreadyLinked,
                string.IsNullOrWhiteSpace(owningTitle)
                    ? "Another media record already owns the candidate path."
                    : $"Another media record ('{owningTitle}') already owns the candidate path.",
                owningTitle: owningTitle);
        }

        var facts = new VerifiedMediaFileFacts(
            canonical,
            inspection.Size.Value,
            Path.GetExtension(canonical),
            null,
            null,
            null,
            _clock());

        if (_uowFactory is not null)
        {
            using var uow = _uowFactory.Begin();
            var movie = uow.Movies.GetById(movieId)
                ?? throw new KeyNotFoundException($"Movie {movieId} was not found.");
            var created = uow.MediaFiles.Add(facts, movie.Id);
            uow.Movies.SetCloudOnly(movie.Id, false);
            uow.Commit();
            return created;
        }

        if (_movies is not null && _movies.GetById(movieId) is null)
        {
            throw new KeyNotFoundException($"Movie {movieId} was not found.");
        }

        var added = _mediaFiles.Add(facts, movieId);
        _movies?.SetCloudOnly(movieId, false);
        return added;
    }

    /// <summary>
    /// Links an accessible local video file directly to an existing TV episode record that currently has
    /// no local media file (for example, a cloud-only Trakt show episode), clearing the show's cloud-only flag.
    /// </summary>
    public MediaFile LinkFileToEpisode(int showId, int episodeId, string candidatePath, Func<bool>? isCancelled = null)
    {
        if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
        if (showId <= 0)
            throw new ArgumentOutOfRangeException(nameof(showId), "Show id must be positive.");
        if (episodeId <= 0)
            throw new ArgumentOutOfRangeException(nameof(episodeId), "Episode id must be positive.");
        if (string.IsNullOrWhiteSpace(candidatePath) || !Path.IsPathFullyQualified(candidatePath))
            throw new ArgumentException("Candidate path must be absolute.", nameof(candidatePath));

        var canonical = Path.GetFullPath(candidatePath);
        if (!MediaFormatPolicy.IsSupportedVideoPath(canonical))
            throw new InvalidOperationException($"Unsupported media extension: '{Path.GetExtension(canonical)}'.");

        var inspection = _inspector.Inspect(canonical);
        if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
        if (inspection.Status != AvailabilityInspectionStatus.Present || inspection.Size is null)
            throw new RelinkValidationException(
                RelinkFailureKind.FileInaccessible,
                "Candidate file does not exist or is not accessible.");

        var owner = _mediaFiles.GetByPath(canonical);
        if (owner is not null)
        {
            var owningTitle = ResolveOwningTitle(owner);
            throw new RelinkValidationException(
                RelinkFailureKind.AlreadyLinked,
                string.IsNullOrWhiteSpace(owningTitle)
                    ? "Another media record already owns the candidate path."
                    : $"Another media record ('{owningTitle}') already owns the candidate path.",
                owningTitle: owningTitle);
        }

        var now = _clock();
        var facts = new VerifiedMediaFileFacts(
            canonical,
            inspection.Size.Value,
            Path.GetExtension(canonical),
            null,
            null,
            null,
            now);

        if (_uowFactory is not null)
        {
            using var uow = _uowFactory.Begin();
            var show = uow.TvShows.GetById(showId)
                ?? throw new KeyNotFoundException($"TV show {showId} was not found.");
            var episode = uow.TvEpisodes.GetById(episodeId)
                ?? throw new KeyNotFoundException($"Episode {episodeId} was not found.");
            var season = uow.TvSeasons.GetById(episode.SeasonId);
            if (season is null || season.ShowId != show.Id)
            {
                throw new InvalidOperationException($"Episode {episodeId} does not belong to TV show {showId}.");
            }

            var created = uow.MediaFiles.Add(facts, movieId: null);
            uow.TvEpisodes.LinkMediaFile(episode.Id, created.Id, now);
            uow.TvShows.SetCloudOnly(show.Id, false);
            uow.Commit();
            return created;
        }

        if (_tvEpisodes is null)
        {
            throw new InvalidOperationException("TV episode repository is not configured.");
        }

        if (_tvEpisodes.GetById(episodeId) is null)
        {
            throw new KeyNotFoundException($"Episode {episodeId} was not found.");
        }

        var added = _mediaFiles.Add(facts, movieId: null);
        _tvEpisodes.LinkMediaFile(episodeId, added.Id, now);
        return added;
    }

    public BatchRelinkPreview PrepareBatchFolderRelink(string folderPath, Func<bool>? isCancelled = null)
    {
        if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
        if (string.IsNullOrWhiteSpace(folderPath) || !Path.IsPathFullyQualified(folderPath))
        {
            throw new ArgumentException("Folder path must be absolute.", nameof(folderPath));
        }

        var canonicalFolder = Path.GetFullPath(folderPath);
        if (!Directory.Exists(canonicalFolder))
        {
            throw new DirectoryNotFoundException($"Selected folder does not exist: '{canonicalFolder}'.");
        }

        var missingFiles = _mediaFiles.ListMissing();
        if (missingFiles.Count == 0)
        {
            return new BatchRelinkPreview(string.Empty, [], 0, 0);
        }

        var ownedPaths = new HashSet<string>(
            _mediaFiles.ListAll().Select(f => Path.GetFullPath(f.CurrentPath)),
            StringComparer.OrdinalIgnoreCase);

        var candidatesBySize = new Dictionary<long, List<(string Path, string FileName)>>();
        var enumOptions = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        // Audit 2026-12-29 B: lazy enumeration can throw mid-walk (folder disconnected,
        // subdirectory became inaccessible); keep candidates collected so far instead of
        // aborting the whole preview.
        using var enumerator = Directory.EnumerateFiles(canonicalFolder, "*", enumOptions).GetEnumerator();
        while (true)
        {
            string path;
            try
            {
                if (!enumerator.MoveNext())
                {
                    break;
                }

                path = enumerator.Current;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                break;
            }

            if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
            if (!MediaFormatPolicy.IsSupportedVideoPath(path)) continue;

            var canonical = Path.GetFullPath(path);
            if (ownedPaths.Contains(canonical)) continue;

            var inspection = _inspector.Inspect(canonical);
            if (inspection.Status != AvailabilityInspectionStatus.Present || inspection.Size is not long size || size <= 0) continue;

            if (!candidatesBySize.TryGetValue(size, out var list))
            {
                list = new List<(string, string)>();
                candidatesBySize[size] = list;
            }
            list.Add((canonical, Path.GetFileName(canonical)));
        }

        var matches = new List<BatchRelinkCandidate>();
        var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unmatched = 0;
        var ambiguous = 0;

        foreach (var missing in missingFiles)
        {
            if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
            if (missing.FileSize <= 0 || !candidatesBySize.TryGetValue(missing.FileSize, out var bucket))
            {
                unmatched++;
                continue;
            }

            var available = bucket.Where(c => !usedPaths.Contains(c.Path)).ToList();
            if (available.Count == 0)
            {
                unmatched++;
                continue;
            }

            string? matchedPath = null;
            if (available.Count == 1)
            {
                matchedPath = available[0].Path;
            }
            else
            {
                var missingName = Path.GetFileName(missing.CurrentPath);
                var nameMatches = available
                    .Where(c => string.Equals(c.FileName, missingName, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (nameMatches.Count == 1)
                {
                    matchedPath = nameMatches[0].Path;
                }
                else
                {
                    ambiguous++;
                    continue;
                }
            }

            usedPaths.Add(matchedPath);
            matches.Add(new BatchRelinkCandidate(missing.Id, missing.CurrentPath, matchedPath, missing.FileSize));
        }

        if (matches.Count == 0)
        {
            return new BatchRelinkPreview(string.Empty, [], unmatched, ambiguous);
        }

        var previewId = Guid.NewGuid().ToString("D");
        _batchRelinks[previewId] = new PreparedBatchRelink(matches);
        return new BatchRelinkPreview(previewId, matches, unmatched, ambiguous);
    }

    public BatchRelinkResult ConfirmBatchFolderRelink(string previewId, Func<bool>? isCancelled = null)
    {
        if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
        if (string.IsNullOrWhiteSpace(previewId) || !_batchRelinks.TryRemove(previewId, out var prepared))
        {
            throw new KeyNotFoundException("Batch relink preview is no longer available.");
        }

        var relinkedIds = new List<int>();
        var failedCount = 0;

        foreach (var item in prepared.Matches)
        {
            if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
            try
            {
                var current = _mediaFiles.GetById(item.MediaFileId);
                if (current is null || current.Status != MediaFileStatus.Missing ||
                    !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(current.CurrentPath), Path.GetFullPath(item.MissingPath)))
                {
                    failedCount++;
                    continue;
                }

                var inspection = _inspector.Inspect(item.CandidatePath);
                if (inspection.Status != AvailabilityInspectionStatus.Present || inspection.Size != item.FileSize)
                {
                    failedCount++;
                    continue;
                }

                // Audit 2026-12-29 B: same confirm-time ownership re-check as the
                // single relink; a candidate registered since preview is a failed
                // item, not a unique-violation aborting the batch.
                var owner = _mediaFiles.GetByPath(item.CandidatePath);
                if (owner is not null && owner.Id != current.Id)
                {
                    failedCount++;
                    continue;
                }

                _mediaFiles.Relink(
                    current.Id,
                    current.CurrentPath,
                    new VerifiedMediaFileFacts(
                        item.CandidatePath,
                        item.FileSize,
                        current.Extension ?? Path.GetExtension(item.CandidatePath),
                        current.Resolution,
                        current.Codec,
                        current.Source,
                        _clock()));
                relinkedIds.Add(current.Id);
            }
            catch
            {
                failedCount++;
            }
        }

        return new BatchRelinkResult(relinkedIds.Count, failedCount, relinkedIds);
    }

    public void DiscardBatchFolderRelinkPreview(string previewId)
    {
        if (!string.IsNullOrWhiteSpace(previewId))
        {
            _batchRelinks.TryRemove(previewId, out _);
        }
    }

    public LibraryHealthProgress CheckLibrary(
        Action<LibraryHealthProgress>? progress = null,
        Func<bool>? isCancelled = null)
    {
        // The file stage is the slow one - it stats every registered path - so its progress is
        // forwarded as it happens. Reporting only the final result would leave a caller's progress
        // callback silent for the whole scan.
        var fileProgress = ReconcileLibraryFiles(
            progress is null
                ? null
                : files => progress(new LibraryHealthProgress(files, 0, 0, 0, 0, 0, 0, 0, [], [])),
            isCancelled);
        var movies = _movies?.ListAll() ?? [];
        var issues = new List<MetadataHealthItem>();
        var complete = 0;
        foreach (var movie in movies)
        {
            if (isCancelled?.Invoke() == true) throw new OperationCanceledException();
            var missing = new List<MetadataHealthIssue>();
            if (string.IsNullOrWhiteSpace(movie.Overview)) missing.Add(MetadataHealthIssue.Overview);
            if (movie.RuntimeMinutes is null) missing.Add(MetadataHealthIssue.Runtime);
            if (movie.Genres.Length == 0) missing.Add(MetadataHealthIssue.Genres);
            if (movie.Year is null) missing.Add(MetadataHealthIssue.Year);
            if (string.IsNullOrWhiteSpace(movie.PosterReference)) missing.Add(MetadataHealthIssue.Poster);
            if (movie.MetadataStatus == MetadataStatus.NeedsMatch) missing.Add(MetadataHealthIssue.NeedsMatch);
            if (missing.Count == 0) complete++;
            else issues.Add(new MetadataHealthItem(movie.Id, movie.Title, MetadataHealthStatus.Incomplete, missing, [], null));
        }
        var result = new LibraryHealthProgress(
            fileProgress, movies.Count, movies.Count, complete, issues.Count, 0,
            issues.Count(item => item.MissingFields.Contains(MetadataHealthIssue.NeedsMatch)), 0,
            issues, []);
        progress?.Invoke(result);
        return result;
    }

    private sealed record PreparedRelink(int MediaFileId, string ExpectedPath, string CandidatePath, long FileSize);
    private sealed record PreparedBatchRelink(IReadOnlyList<BatchRelinkCandidate> Matches);
}
