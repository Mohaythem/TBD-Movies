using System.Collections.Concurrent;
using System.Text;
using TBDMovies.Application.Contracts;
using TBDMovies.Application.Dto;
using TBDMovies.Application.External;
using TBDMovies.Application.Repositories;
using TBDMovies.Domain.Core.Operations;
using TBDMovies.Domain.Core.Safety;

namespace TBDMovies.Application.Services;

public sealed class OperationHistoryService : IOperationHistoryUiActions
{
    private readonly IFileOperationStore _store;
    private readonly IFileOperationCoordinator? _coordinator;
    private readonly IMediaFileRepository? _mediaFiles;
    private readonly IMovieRepository? _movies;
    private readonly ILibraryRevisionTracker? _tracker;
    private readonly Func<IReadOnlyList<string>>? _approvedRootsProvider;
    private readonly string? _sidecarLedgerDirectory;
    private readonly ConcurrentDictionary<string, PreparedUndo> _undoPreviews = new(StringComparer.Ordinal);
    // Original operation ids with a ConfirmUndo currently executing. Two previews of the same
    // operation confirmed concurrently would otherwise both pass the "not yet reversed" check
    // (the reversal row only exists once the first Execute commits) and undo twice.
    private readonly HashSet<string> _undoInFlight = new(StringComparer.Ordinal);
    private readonly object _undoInFlightGate = new();
    private const int MaxUndoPreviews = 64;
    private static readonly TimeSpan UndoPreviewLifetime = TimeSpan.FromMinutes(30);

    public OperationHistoryService(
        IFileOperationStore store,
        IFileOperationCoordinator? coordinator = null,
        IMediaFileRepository? mediaFiles = null,
        IMovieRepository? movies = null,
        ILibraryRevisionTracker? tracker = null,
        Func<IReadOnlyList<string>>? approvedRootsProvider = null,
        string? sidecarLedgerDirectory = null)
    {
        _store = store;
        _coordinator = coordinator;
        _mediaFiles = mediaFiles;
        _movies = movies;
        _tracker = tracker;
        _approvedRootsProvider = approvedRootsProvider;
        _sidecarLedgerDirectory = sidecarLedgerDirectory;
    }

    public IReadOnlyList<OperationHistoryItem> ListOperationHistory(OperationHistoryQuery? query = null)
    {
        var request = query ?? new OperationHistoryQuery();
        if (request.Limit <= 0 || request.Offset < 0) throw new ArgumentOutOfRangeException(nameof(query));
        return _store.ListHistory(request.Limit, request.Offset).Select(MapHistory).ToList();
    }

    public void SaveOperationHistory(IReadOnlyList<OperationHistoryItem> items, string path)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Export path is required.", nameof(path));
        var builder = new StringBuilder("TBD Movies Operations Log").AppendLine().AppendLine();
        foreach (var item in items)
        {
            builder.Append(item.Type).Append(" - ").AppendLine(item.State.ToString());
            builder.AppendLine(string.IsNullOrWhiteSpace(item.MovieTitle) ? "Unlinked media operation" : item.MovieTitle);
            builder.Append("From: ").AppendLine(item.SourcePath ?? "Unknown");
            builder.Append("To: ").AppendLine(item.DestinationPath ?? "Unknown");
            builder.Append("Timestamp: ").AppendLine(item.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));
            builder.Append("Operation ID: ").AppendLine(item.Id).AppendLine();
        }
        // Write to a sibling temp file and move over the destination so a crash/full disk
        // mid-write cannot destroy a previous export, and a symlinked destination is replaced
        // itself rather than followed.
        var fullPath = Path.GetFullPath(path);
        var tempPath = fullPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(tempPath, builder.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            try { File.Delete(tempPath); } catch { /* best effort */ }
            throw;
        }
    }

    public OperationDetails GetOperationDetails(string operationId)
    {
        var record = Require(operationId);
        // A FAILED reversal attempt does not count as "reversed by" (undo may
        // be retried); prefer the live/committed reversal when one exists.
        var reversals = _store.ListHistory(int.MaxValue, 0)
            .Where(item => item.ReversesOperationId == record.Id)
            .ToList();
        // Audit 2026-12-27 S15: no fallback to a FAILED reversal — details
        // must not claim "reversed by" an operation that failed (and undo
        // can be retried, so that state is reachable and visible).
        var reversedBy = reversals.FirstOrDefault(item => item.State != OperationState.Failed)?.Id;
        return new OperationDetails(record, ResolveMovieTitle(record), reversedBy);
    }

    public UndoPreview PrepareUndo(string operationId)
    {
        RequireCoordinator();
        var record = Require(operationId);
        if (record.State != OperationState.Committed) throw new InvalidOperationException("Only committed operations can be reversed.");
        if (record.MediaFileId is null) throw new InvalidOperationException("Operation is not linked to a media file.");
        if (HasLiveReversal(record.Id))
            throw new InvalidOperationException("Operation has already been reversed.");
        var media = _mediaFiles?.GetById(record.MediaFileId.Value)
            ?? throw new InvalidOperationException("Current media-file state is unavailable.");
        if (!StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(media.CurrentPath), Path.GetFullPath(record.Destination)))
            throw new InvalidOperationException("Catalog path no longer matches the committed destination.");
        var roots = GetApprovedRoots(record);
        var identity = new SourceIdentity(
            record.DestinationSize ?? throw new InvalidOperationException("Destination verification is incomplete."),
            record.DestinationMTimeNs ?? throw new InvalidOperationException("Destination verification is incomplete."),
            record.DestinationDev ?? throw new InvalidOperationException("Destination verification is incomplete."),
            record.DestinationIno ?? throw new InvalidOperationException("Destination verification is incomplete."));
        var previewId = Guid.NewGuid().ToString("D");
        var previewPlan = new FileOperationPlan(
            $"preview-{previewId}", record.OperationType, record.Destination, record.Source,
            record.MediaFileId, record.Id);
        var recordedSidecars = SidecarOperationLedger.GetMoves(_sidecarLedgerDirectory, record.Id);
        var undoSidecars = SidecarSubtitlePlanner.PlanUndoMoves(recordedSidecars, roots);
        PruneUndoPreviews();
        _undoPreviews[previewId] = new PreparedUndo(record.Id, previewPlan, roots, identity, DateTimeOffset.UtcNow);
        return new UndoPreview(previewId, previewPlan, undoSidecars);
    }

    public UndoResult ConfirmUndo(string previewId)
    {
        var coordinator = RequireCoordinator();
        if (string.IsNullOrWhiteSpace(previewId) || !_undoPreviews.TryRemove(previewId, out var prepared))
            throw new KeyNotFoundException("Undo preview is no longer available.");
        if (DateTimeOffset.UtcNow - prepared.CreatedAt > UndoPreviewLifetime)
            throw new InvalidOperationException("Undo preview became stale.");
        lock (_undoInFlightGate)
        {
            if (!_undoInFlight.Add(prepared.OriginalOperationId))
                throw new InvalidOperationException("An undo for this operation is already in progress.");
        }
        try
        {
            var current = Require(prepared.OriginalOperationId);
            if (current.State != OperationState.Committed || current.MediaFileId is null ||
                HasLiveReversal(current.Id))
                throw new InvalidOperationException("Undo preview became stale.");
            // Re-validate everything PrepareUndo checked: the catalog row may have been
            // relinked/moved, the record's destination identity may have changed, and the
            // approved roots may have been revoked while the preview dialog was open.
            // Fresh roots are used (fail closed) instead of the preview-time snapshot.
            var media = _mediaFiles?.GetById(current.MediaFileId.Value)
                ?? throw new InvalidOperationException("Current media-file state is unavailable.");
            if (!StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(media.CurrentPath), Path.GetFullPath(current.Destination)))
                throw new InvalidOperationException("Catalog path no longer matches the committed destination.");
            var identity = new SourceIdentity(
                current.DestinationSize ?? throw new InvalidOperationException("Destination verification is incomplete."),
                current.DestinationMTimeNs ?? throw new InvalidOperationException("Destination verification is incomplete."),
                current.DestinationDev ?? throw new InvalidOperationException("Destination verification is incomplete."),
                current.DestinationIno ?? throw new InvalidOperationException("Destination verification is incomplete."));
            if (identity != prepared.Identity ||
                !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(current.Destination), Path.GetFullPath(prepared.Plan.Source)) ||
                !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(current.Source), Path.GetFullPath(prepared.Plan.Destination)))
                throw new InvalidOperationException("Undo preview became stale.");
            var roots = GetApprovedRoots(current);
            var (plan, _) = coordinator.Plan(
                current.OperationType,
                current.Destination,
                current.Source,
                roots,
                current.MediaFileId,
                current.Id,
                identity);
            var record = coordinator.Execute(plan.OperationId, roots);
            IReadOnlyList<SidecarSubtitleMove> restoredSidecars = Array.Empty<SidecarSubtitleMove>();
            if (record.State == OperationState.Committed)
            {
                var recordedSidecars = SidecarOperationLedger.GetMoves(_sidecarLedgerDirectory, current.Id);
                var reversePlans = SidecarSubtitlePlanner.PlanUndoMoves(recordedSidecars, roots);
                if (reversePlans.Count > 0)
                {
                    restoredSidecars = SidecarSubtitlePlanner.ExecuteSidecarMoves(reversePlans, roots);
                    // Ledger the undo's own sidecar moves under the undo record
                    // (mirroring OrganizationService), or undo-of-undo would
                    // restore the video only and silently strand the subtitles.
                    // Restored count vs preview-planned count stays visible to
                    // the caller via UndoResult.RestoredSidecarSubtitles.
                    if (restoredSidecars.Count > 0)
                    {
                        SidecarOperationLedger.RecordMoves(_sidecarLedgerDirectory, record.Id, restoredSidecars);
                    }
                }
            }
            var result = new UndoResult(record, restoredSidecars);
            _tracker?.IncrementAll();
            return result;
        }
        finally
        {
            lock (_undoInFlightGate) _undoInFlight.Remove(prepared.OriginalOperationId);
        }
    }

    public void DiscardUndoPreview(string previewId)
    {
        if (!string.IsNullOrWhiteSpace(previewId)) _undoPreviews.TryRemove(previewId, out _);
    }

    private void PruneUndoPreviews()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (id, preview) in _undoPreviews)
        {
            if (now - preview.CreatedAt > UndoPreviewLifetime)
                _undoPreviews.TryRemove(id, out _);
        }
        while (_undoPreviews.Count >= MaxUndoPreviews)
        {
            var oldest = _undoPreviews.OrderBy(pair => pair.Value.CreatedAt).FirstOrDefault();
            if (oldest.Value is null || !_undoPreviews.TryRemove(oldest.Key, out _)) break;
        }
    }

    public RecoveryAssessment InspectRecovery(string operationId)
    {
        var coordinator = RequireCoordinator();
        var record = Require(operationId);
        var inspection = coordinator.InspectRecovery(operationId, GetApprovedRoots(record));
        return new RecoveryAssessment(record, inspection.Situation, inspection.Message);
    }

    public RecoveryResult AttemptRecovery(string operationId)
    {
        var coordinator = RequireCoordinator();
        var record = Require(operationId);
        var recovered = coordinator.Recover(operationId, GetApprovedRoots(record));
        _tracker?.IncrementAll();
        return new RecoveryResult(recovered, recovered.State);
    }

    private OperationHistoryItem MapHistory(FileOperationRecord record) => new(
        record.Id,
        record.OperationType,
        ResolveMovieTitle(record),
        record.State,
        record.CreatedAt,
        record.Source,
        record.Destination,
        record.MediaFileId,
        record.UpdatedAt,
        record.ReversesOperationId);

    private string ResolveMovieTitle(FileOperationRecord record)
    {
        if (record.MediaFileId is null || _mediaFiles is null || _movies is null) return "Unlinked media operation";
        var media = _mediaFiles.GetById(record.MediaFileId.Value);
        return media?.MovieId is int movieId
            ? _movies.GetById(movieId)?.Title ?? "Unlinked media operation"
            : "Unlinked media operation";
    }

    private FileOperationRecord Require(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("Operation id is required.", nameof(id));
        return _store.GetById(id) ?? throw new KeyNotFoundException($"Operation {id} was not found.");
    }

    private IFileOperationCoordinator RequireCoordinator() =>
        _coordinator ?? throw new InvalidOperationException("File-operation coordination is not configured.");

    private IReadOnlyList<string> GetApprovedRoots() =>
        _approvedRootsProvider?.Invoke() ?? Array.Empty<string>();

    // A reversal that FAILED (source intact, destination absent — the only
    // way a reverse journal reaches Failed) must not block retrying the undo
    // forever. Nonterminal or Committed/RecoveryRequired reversals still block.
    private bool HasLiveReversal(string operationId) =>
        _store.ListHistory(int.MaxValue, 0).Any(item =>
            item.ReversesOperationId == operationId && item.State != OperationState.Failed);

    // H1: organize may move a file into a folder the user picked that is not a
    // configured media folder; undo roots built only from configured folders
    // then reject the destination and the file can never be undone. The undo
    // of a committed journal operation approves exactly that operation's own
    // source/destination directories in addition to the configured roots —
    // scoped to reversing this recorded move (identity + catalog path are
    // still verified), with no side effect of registering/scanning the folder
    // as a media root. This also un-strands moves made before this fix.
    private IReadOnlyList<string> GetApprovedRoots(FileOperationRecord record)
    {
        var roots = new List<string>(GetApprovedRoots());
        foreach (var path in new[] { record.Source, record.Destination })
        {
            try
            {
                var directory = Path.GetDirectoryName(Path.GetFullPath(path));
                if (!string.IsNullOrEmpty(directory))
                    roots.Add(directory);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Malformed journal path: configured roots alone decide.
            }
        }

        return roots.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private sealed record PreparedUndo(
        string OriginalOperationId,
        FileOperationPlan Plan,
        IReadOnlyList<string> Roots,
        SourceIdentity Identity,
        DateTimeOffset CreatedAt);
}
