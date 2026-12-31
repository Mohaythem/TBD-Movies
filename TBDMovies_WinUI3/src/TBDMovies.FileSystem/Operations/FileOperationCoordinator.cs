using System.ComponentModel;
using System.Security.Cryptography;
using TBDMovies.Application.External;
using TBDMovies.Application.Repositories;
using TBDMovies.Domain.Core.Operations;
using TBDMovies.Domain.Core.Safety;
using TBDMovies.FileSystem.Engine;
using TBDMovies.FileSystem.Inspection;
using TBDMovies.FileSystem.Safety;

namespace TBDMovies.FileSystem.Operations;

public sealed class FileOperationCoordinator : IFileOperationCoordinator, IDisposable
{
    private readonly IFileOperationStore _store;
    private readonly SafeTransferEngine _engine;
    private readonly Func<DateTimeOffset> _clock;

    public FileOperationCoordinator(IFileOperationStore store, Func<DateTimeOffset>? clock = null)
        : this(store, new SafeTransferEngine(), clock)
    {
    }

    internal FileOperationCoordinator(
        IFileOperationStore store,
        SafeTransferEngine engine,
        Func<DateTimeOffset>? clock = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public (FileOperationPlan Plan, SourceIdentity SourceIdentity) Plan(
        OperationType operationType,
        string source,
        string destination,
        IReadOnlyList<string> approvedRoots,
        int? mediaFileId = null,
        string? reversesOperationId = null,
        SourceIdentity? expectedSourceIdentity = null)
    {
        var preview = Preview(operationType, source, destination, approvedRoots, mediaFileId, reversesOperationId);
        var validatedIdentity = preview.SourceIdentity;
        if (expectedSourceIdentity is not null && expectedSourceIdentity != validatedIdentity)
            throw new SourceChangedException("Source identity changed after preview.");

        var plan = new FileOperationPlan(
            Guid.NewGuid().ToString("D"),
            operationType,
            preview.Plan.Source,
            preview.Plan.Destination,
            mediaFileId,
            reversesOperationId);
        var now = _clock();
        _store.Create(plan, now);
        _store.Transition(
            plan.OperationId,
            OperationState.Validated,
            new OperationUpdate(
                SourceSize: validatedIdentity.Size,
                SourceMTimeNs: validatedIdentity.MTimeNs,
                SourceDev: validatedIdentity.Dev,
                SourceIno: validatedIdentity.Ino));
        return (plan, validatedIdentity);
    }

    public (FileOperationPlan Plan, SourceIdentity SourceIdentity) Preview(
        OperationType operationType,
        string source,
        string destination,
        IReadOnlyList<string> approvedRoots,
        int? mediaFileId = null,
        string? reversesOperationId = null)
    {
        var validated = new PathPolicy(approvedRoots).ValidatePlan(source, destination, operationType);
        var plan = new FileOperationPlan(
            $"preview-{Guid.NewGuid():D}", operationType, validated.Source, validated.Destination,
            mediaFileId, reversesOperationId);
        return (plan, validated.Identity);
    }

    public FileOperationRecord Execute(string operationId, IReadOnlyList<string> approvedRoots)
    {
        var record = Require(operationId);
        if (record.State != OperationState.Validated)
            throw new InvalidOperationException($"Operation must be Validated, got {record.State}.");

        _store.Transition(record.Id, OperationState.Executing);
        try
        {
            record = Require(record.Id);
            var policy = new PathPolicy(approvedRoots);
            var identity = policy.Revalidate(record);
            var prepared = _engine.Prepare(record.Source, record.Destination, identity, record.Id);
            _store.Transition(
                record.Id,
                OperationState.FsVerified,
                new OperationUpdate(
                    DestinationSize: prepared.DestinationSize,
                    DestinationMTimeNs: prepared.DestinationMTimeNs,
                    DestinationDev: prepared.DestinationDev,
                    DestinationIno: prepared.DestinationIno,
                    DestinationSha256: prepared.DestinationSha256,
                    Strategy: prepared.Strategy));
            _engine.FinalizeSourceRemoval(record.Source, record.Destination, identity, prepared, record.Id);
            return _store.CommitVerified(record.Id);
        }
        catch (Exception exception)
        {
            _engine.Abandon(record.Id);
            RecordFailure(record.Id, exception);
            throw;
        }
    }

    public RecoveryInspection InspectRecovery(string operationId, IReadOnlyList<string> approvedRoots)
    {
        var record = Require(operationId);
        if (record.State is OperationState.Committed or OperationState.Failed)
            return Inspection(record, RecoverySituation.NotRequired, false, "Operation is terminal.");

        var sourceState = ProbeEntry(record.Source);
        var destinationState = ProbeEntry(record.Destination);
        if (sourceState == EntryState.Unknown || destinationState == EntryState.Unknown)
        {
            // Access denied / IO error / dead share: existence is unknown, which
            // must never be read as "missing" (that could mark a live operation
            // failed or reconcile against a destination we could not see), and
            // must not abort the whole recovery sweep either.
            return new RecoveryInspection(
                record.Id,
                record.State,
                RecoverySituation.NotActionable,
                sourceState == EntryState.Exists,
                destinationState == EntryState.Exists,
                false,
                "Could not determine whether source/destination exist (access denied or storage unavailable); automatic recovery is unsafe.");
        }

        var sourceExists = sourceState == EntryState.Exists;
        var destinationExists = destinationState == EntryState.Exists;

        if (record.State is OperationState.Planned or OperationState.Validated)
        {
            var actionable = sourceExists && !destinationExists;
            return new RecoveryInspection(
                record.Id,
                record.State,
                actionable ? RecoverySituation.SourceOnlyExecuting : RecoverySituation.NotActionable,
                sourceExists,
                destinationExists,
                actionable,
                actionable
                    ? "The intact source can be retained and the interrupted operation marked failed."
                    : "Filesystem execution has not started, but filesystem state is ambiguous.");
        }

        if (sourceExists && destinationExists)
            return new RecoveryInspection(record.Id, record.State, RecoverySituation.BothExist, true, true, false,
                "Both source and destination exist; TBDMovies will preserve both.");
        if (!sourceExists && !destinationExists)
            return new RecoveryInspection(record.Id, record.State, RecoverySituation.NeitherExists, false, false, false,
                "Neither source nor destination exists; automatic recovery is unsafe.");
        if (sourceExists)
        {
            var actionable = record.State == OperationState.Executing;
            return new RecoveryInspection(
                record.Id,
                record.State,
                actionable ? RecoverySituation.SourceOnlyExecuting : RecoverySituation.NotActionable,
                true,
                false,
                actionable,
                actionable
                    ? "The intact source can be retained and the interrupted operation marked failed."
                    : "Source-only state conflicts with the durable journal.");
        }

        if (approvedRoots is null || approvedRoots.Count == 0)
            return UnsafeDestination(record);

        try
        {
            var policy = new PathPolicy(approvedRoots);
            var canonicalDestination = policy.ValidateExistingRecoveryPath(record.Destination);
            if (!DestinationMatches(record, canonicalDestination))
                return UnsafeDestination(record);
        }
        // Win32Exception (identity probe denied/locked) and FormatException (malformed journal
        // hash) are verification failures, not reasons to abort a whole recovery sweep.
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                              or Win32Exception or FormatException)
        {
            return UnsafeDestination(record);
        }

        var canReconcile = record.State is OperationState.Executing or OperationState.FsVerified or OperationState.RecoveryRequired;
        return new RecoveryInspection(
            record.Id,
            record.State,
            canReconcile ? RecoverySituation.DestinationOnlyVerified : RecoverySituation.NotActionable,
            false,
            true,
            canReconcile,
            canReconcile ? "Verified destination can be committed to the catalog." : "Journal state is not actionable.");
    }

    public FileOperationRecord Recover(string operationId, IReadOnlyList<string> approvedRoots)
    {
        var record = Require(operationId);
        var inspection = InspectRecovery(operationId, approvedRoots);
        switch (inspection.Situation)
        {
            case RecoverySituation.NotRequired:
            case RecoverySituation.NotActionable:
                return record;
            case RecoverySituation.SourceOnlyExecuting:
                return _store.Transition(
                    record.Id,
                    OperationState.Failed,
                    new OperationUpdate(
                        ErrorCode: "InterruptedBeforeDestination",
                        ErrorMessage: "Source is intact and destination is absent."));
            case RecoverySituation.DestinationOnlyVerified:
                if (record.State is OperationState.Executing or OperationState.RecoveryRequired)
                    _store.Transition(record.Id, OperationState.FsVerified);
                return _store.CommitVerified(record.Id);
            default:
                if (record.State != OperationState.RecoveryRequired)
                    return _store.Transition(
                        record.Id,
                        OperationState.RecoveryRequired,
                        new OperationUpdate(
                            ErrorCode: "AmbiguousFilesystemState",
                            ErrorMessage: inspection.Message));
                return record;
        }
    }

    public IReadOnlyList<StaleTempFileInfo> DetectStaleTempFiles(IEnumerable<string> directoryRoots) =>
        CrashTempFileInspector.FindStaleTempFiles(directoryRoots);

    public void Dispose() => _engine.Dispose();

    private FileOperationRecord Require(string operationId) =>
        _store.GetById(operationId) ?? throw new KeyNotFoundException($"Operation {operationId} was not found.");

    private void RecordFailure(string operationId, Exception exception)
    {
        // Never throws: the original execution exception is authoritative, and a journal
        // failure here must not mask it. Recovery handling unsticks the journal later.
        try
        {
            RecordFailureCore(operationId, exception);
        }
        catch
        {
        }
    }

    private void RecordFailureCore(string operationId, Exception exception)
    {
        var current = Require(operationId);
        if (current.State is OperationState.Committed or OperationState.Failed) return;
        // Unknown existence (denied/dead share) goes to RecoveryRequired, never
        // Failed: Failed asserts the source is intact and destination absent.
        var target = current.State == OperationState.Executing
                     && ProbeEntry(current.Source) == EntryState.Exists
                     && ProbeEntry(current.Destination) == EntryState.Missing
            ? OperationState.Failed
            : OperationState.RecoveryRequired;
        try
        {
            _store.Transition(
                current.Id,
                target,
                new OperationUpdate(ErrorCode: exception.GetType().Name, ErrorMessage: exception.Message));
        }
        catch (InvalidOperationException) when (target == OperationState.RecoveryRequired)
        {
            // The original exception remains authoritative if journal persistence also failed.
        }
    }

    private static bool DestinationMatches(FileOperationRecord record, string canonicalDestination)
    {
        if (record.DestinationSize is null || record.DestinationMTimeNs is null ||
            record.DestinationDev is null || record.DestinationIno is null)
            return false;
        var identity = PathPolicy.Identity(canonicalDestination);
        if (identity != new SourceIdentity(
                record.DestinationSize.Value,
                record.DestinationMTimeNs.Value,
                record.DestinationDev.Value,
                record.DestinationIno.Value))
            return false;
        if (record.DestinationSha256 is null) return true;
        using var stream = File.OpenRead(canonicalDestination);
        var actual = SHA256.HashData(stream);
        return CryptographicOperations.FixedTimeEquals(actual, Convert.FromHexString(record.DestinationSha256));
    }

    internal enum EntryState { Exists, Missing, Unknown }

    // Tri-state existence probe. Routed through NetworkReadGuard so a dead share
    // answers Unknown within the guard timeout instead of hanging recovery
    // unbounded; local paths run inline as before.
    internal static EntryState ProbeEntry(string path) => ProbeEntry(path, File.GetAttributes);

    internal static EntryState ProbeEntry(string path, Func<string, FileAttributes> probe)
    {
        try
        {
            return NetworkReadGuard.Shared.Execute(
                path,
                () =>
                {
                    try
                    {
                        _ = probe(path);
                        return EntryState.Exists;
                    }
                    catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
                    {
                        return EntryState.Missing;
                    }
                },
                () => EntryState.Unknown);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return EntryState.Unknown;
        }
    }

    private static RecoveryInspection Inspection(
        FileOperationRecord record,
        RecoverySituation situation,
        bool canReconcile,
        string message) =>
        new(record.Id, record.State, situation,
            ProbeEntry(record.Source) == EntryState.Exists,
            ProbeEntry(record.Destination) == EntryState.Exists,
            canReconcile, message);

    private static RecoveryInspection UnsafeDestination(FileOperationRecord record) =>
        new(record.Id, record.State, RecoverySituation.DestinationUnsafeOrChanged, false, true, false,
            "Destination is unsafe or no longer matches recorded verification evidence.");
}
