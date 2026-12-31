using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TBDMovies.Application.Diagnostics;
using TBDMovies.Application.External;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Services;
using TBDMovies.Application.Subtitles;
using TBDMovies.Domain.Core.Operations;
using TBDMovies.Domain.Core.Safety;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Personal;
using Xunit;

namespace TBDMovies.Tests.Application;

/// <summary>Slice B of the 2026-12-23 daily audit: deferred Application items.</summary>
public sealed class Audit20261223SliceBTests
{
    // ---------- SecurityDiagnostics redaction ----------

    [Theory]
    [InlineData("TMDB_API_KEY=supersecretvalue", "supersecretvalue")]
    [InlineData("legacy_tmdb_read_access_token=supersecretvalue", "supersecretvalue")]
    [InlineData("x-api-key: supersecretvalue", "supersecretvalue")]
    [InlineData("password=hunter2hunter2", "hunter2hunter2")]
    [InlineData("client_secret: supersecretvalue", "supersecretvalue")]
    [InlineData("Authorization: Basic dXNlcjpwYXNzd29yZA==", "dXNlcjpwYXNzd29yZA==")]
    [InlineData("GET https://user:supersecretvalue@example.com/path failed", "supersecretvalue")]
    [InlineData("Cookie: session=supersecretvalue; other=alsosecret", "alsosecret")]
    [InlineData("{\"api_key\":123456789}", "123456789")]
    [InlineData("token=supersecretvalue&next=/home", "supersecretvalue")]
    public void Redact_RemovesPrefixedAndHeaderStyleSecrets(string input, string secret)
    {
        Assert.DoesNotContain(secret, SecurityDiagnostics.Redact(input));
    }

    [Fact]
    public void Redact_KeepsNonSecretDiagnosticsReadable()
    {
        var redacted = SecurityDiagnostics.Redact("Vacuum pending for 3 rows; token expired, retrying");
        Assert.Contains("Vacuum pending for 3 rows", redacted);
    }

    // ---------- SettingsService credential rollback ----------

    private sealed class FakeMaintenance : ILibraryMaintenanceRepository
    {
        public (int Movies, int MediaFiles, int MetadataEntries, int Shows, int Seasons, int Episodes) ClearCatalog() => (0, 0, 0, 0, 0, 0);
    }

    private sealed class FakeSettings : ISettingsRepository
    {
        public Dictionary<string, string> Values { get; } = new();
        public string? Get(string key) => Values.TryGetValue(key, out var v) ? v : null;
        public void Set(string key, string value, DateTimeOffset updatedAt) => Values[key] = value;
        public void Delete(string key) => Values.Remove(key);
    }

    private sealed class ScriptedTmdbStore : ITmdbCredentialStore
    {
        public string? Value;
        public bool ThrowOnWrite;
        public string? Read() => Value;
        public void Write(string credential)
        {
            if (ThrowOnWrite) throw new IOException("vault write failed");
            Value = credential;
        }
        public void Delete() => Value = null;
    }

    private sealed class OkValidator : ITmdbCredentialValidator
    {
        public Task<ConnectionTestResult> ValidateCredentialAsync(string credential, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ConnectionTestResult(true, "ok"));
    }

    [Fact]
    public async Task SaveTmdb_FailedWrite_RestoresEnvironmentFallbackTokenAndState()
    {
        var store = new ScriptedTmdbStore { ThrowOnWrite = true };
        var envToken = new string('e', 32);
        var service = new SettingsService(
            new FakeMaintenance(),
            settings: new FakeSettings(),
            credentialStore: store,
            environmentTokenProvider: () => envToken);
        Assert.Equal(envToken, service.GetTmdbToken());
        Assert.Equal(TmdbCredentialState.Configured, service.GetTmdbCredentialState());

        var result = await service.SaveTmdbCredentialAsync(new string('n', 32), new OkValidator());

        Assert.False(result.Success);
        // Rollback verified (vault still empty): the working fallback token must survive,
        // and state must not claim Configured with a null token.
        Assert.Equal(envToken, service.GetTmdbToken());
        Assert.Equal(TmdbCredentialState.Configured, service.GetTmdbCredentialState());
    }

    [Fact]
    public void SaveSubDl_FailedVerify_RestoresSanitizedPreviousKeyNotRawVaultBytes()
    {
        var original = "  \"key12345\"  ";
        // Read sequence: ctor initial read, pre-save previous read, verify read (mismatch,
        // forcing rollback), rollback verify read.
        var scripted = new Queue<string?>(new[] { original, original, "mismatch-value", original });
        var queueStore = new QueueSubDlStore(scripted, original);
        var service = new SettingsService(
            new FakeMaintenance(),
            settings: new FakeSettings(),
            subDlCredentialStore: queueStore);
        Assert.Equal("key12345", service.GetSubDlApiKey());

        Assert.False(service.SaveSubDlApiKey("newkey6789"));
        Assert.Equal("key12345", service.GetSubDlApiKey());
    }

    private sealed class QueueSubDlStore : ISubDlCredentialStore
    {
        private readonly Queue<string?> _reads;
        public string? Value;
        public QueueSubDlStore(Queue<string?> reads, string? initial)
        {
            _reads = reads;
            Value = initial;
        }
        public string? Read() => _reads.Count > 0 ? _reads.Dequeue() : Value;
        public void Write(string credential) => Value = credential;
        public void Delete() => Value = null;
    }

    // ---------- OperationHistoryService undo ----------

    private sealed class FakeStore : IFileOperationStore
    {
        public required FileOperationRecord Record;
        public FileOperationRecord? GetById(string id) => id == Record.Id ? Record : null;
        public IReadOnlyList<FileOperationRecord> ListHistory(int limit = 50, int offset = 0) => new[] { Record };
        public IReadOnlyList<FileOperationRecord> ListNonterminal() => Array.Empty<FileOperationRecord>();
        public FileOperationRecord Create(FileOperationPlan plan, DateTimeOffset now) => throw new NotImplementedException();
        public FileOperationRecord Transition(string id, OperationState state, OperationUpdate? update = null) => throw new NotImplementedException();
        public FileOperationRecord CommitVerified(string id) => throw new NotImplementedException();
    }

    private sealed class FakeCoordinator : IFileOperationCoordinator
    {
        public required FileOperationRecord Record;
        public Action? OnExecute;
        public int ExecuteCount;
        public (FileOperationPlan Plan, SourceIdentity SourceIdentity) Preview(OperationType t, string s, string d, IReadOnlyList<string> r, int? m = null, string? rev = null) =>
            throw new NotImplementedException();
        public (FileOperationPlan Plan, SourceIdentity SourceIdentity) Plan(OperationType t, string s, string d, IReadOnlyList<string> r, int? m = null, string? rev = null, SourceIdentity? expected = null) =>
            (new FileOperationPlan("undo-1", t, s, d, m, rev), expected ?? new SourceIdentity(1, 1, 1, 1));
        public FileOperationRecord Execute(string operationId, IReadOnlyList<string> approvedRoots)
        {
            ExecuteCount++;
            OnExecute?.Invoke();
            return Record;
        }
        public RecoveryInspection InspectRecovery(string operationId, IReadOnlyList<string> approvedRoots) => throw new NotImplementedException();
        public FileOperationRecord Recover(string operationId, IReadOnlyList<string> approvedRoots) => throw new NotImplementedException();
        public IReadOnlyList<StaleTempFileInfo> DetectStaleTempFiles(IEnumerable<string> directoryRoots) => Array.Empty<StaleTempFileInfo>();
    }

    private sealed class FakeMediaFiles : IMediaFileRepository
    {
        public required MediaFile File;
        public MediaFile? GetById(int id) => id == File.Id ? File : null;
        public MediaFile? GetByPath(string path) => null;
        public IReadOnlyList<MediaFile> GetByMovieId(int movieId) => Array.Empty<MediaFile>();
        public IReadOnlyList<MediaFile> ListAll() => new[] { File };
        public IReadOnlyList<MediaFile> ListMissing() => Array.Empty<MediaFile>();
        public IReadOnlySet<int> ListMovieIdsWithPresentFile() => new HashSet<int>();
        public IReadOnlyDictionary<int, int> CountFilesByMovie() => new Dictionary<int, int>();
        public MediaFile Add(VerifiedMediaFileFacts facts, int? movieId = null) => throw new NotImplementedException();
        public MediaFile LinkToMovie(int id, int movieId) => throw new NotImplementedException();
        public MediaFile RefreshVerifiedFacts(int id, VerifiedMediaFileFacts facts) => throw new NotImplementedException();
        public MediaFile MarkMissing(int id, DateTimeOffset observedAt) => throw new NotImplementedException();
        public MediaFile Relink(int id, string expectedPath, VerifiedMediaFileFacts facts) => throw new NotImplementedException();
        public void Delete(int id) => throw new NotImplementedException();
    }

    private static (OperationHistoryService Service, FakeCoordinator Coordinator, FakeMediaFiles Media, string Destination) UndoFixture()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tbd-undo-test");
        var source = Path.Combine(dir, "a.mkv");
        var destination = Path.Combine(dir, "b.mkv");
        var now = DateTimeOffset.UtcNow;
        var record = new FileOperationRecord(
            "op-1", OperationType.Move, source, destination, OperationState.Committed,
            MediaFileId: 7, ReversesOperationId: null,
            SourceSize: 10, SourceMTimeNs: 20, SourceDev: 1, SourceIno: 2,
            DestinationSize: 10, DestinationMTimeNs: 20, DestinationDev: 1, DestinationIno: 2,
            DestinationSha256: null, Strategy: null, ErrorCode: null, ErrorMessage: null,
            CreatedAt: now, UpdatedAt: now);
        var media = new MediaFile(7, null, destination, 10, ".mkv", null, null, null,
            MediaFileStatus.Present, now, now);
        var coordinator = new FakeCoordinator { Record = record };
        var mediaFiles = new FakeMediaFiles { File = media };
        var service = new OperationHistoryService(
            new FakeStore { Record = record }, coordinator, mediaFiles);
        return (service, coordinator, mediaFiles, destination);
    }

    [Fact]
    public void ConfirmUndo_SecondPreviewOfSameOperation_CannotExecuteConcurrently()
    {
        var (service, coordinator, _, _) = UndoFixture();
        var first = service.PrepareUndo("op-1");
        var second = service.PrepareUndo("op-1");
        Exception? nested = null;
        coordinator.OnExecute = () =>
        {
            try { service.ConfirmUndo(second.PreviewId); }
            catch (Exception ex) { nested = ex; }
        };

        service.ConfirmUndo(first.PreviewId);

        Assert.IsType<InvalidOperationException>(nested);
        Assert.Equal(1, coordinator.ExecuteCount);
    }

    [Fact]
    public void ConfirmUndo_CatalogRelinkedAfterPreview_IsRejected()
    {
        var (service, coordinator, media, destination) = UndoFixture();
        var preview = service.PrepareUndo("op-1");
        var now = DateTimeOffset.UtcNow;
        media.File = new MediaFile(7, null, Path.Combine(Path.GetDirectoryName(destination)!, "elsewhere.mkv"),
            10, ".mkv", null, null, null, MediaFileStatus.Present, now, now);
        Assert.Throws<InvalidOperationException>(() => service.ConfirmUndo(preview.PreviewId));
        Assert.Equal(0, coordinator.ExecuteCount);
    }

    // ---------- ExternalCsvListImportService ----------

    [Fact]
    public void ParseEntries_RejectsNonTitleImdbIds()
    {
        var csv = "Const,Title,Year,Title Type,Your Rating\n" +
                  "nm0000123,Some Person,2000,movie,8\n" +
                  "tt0111161,The Shawshank Redemption,1994,movie,10\n";
        var (_, entries, _) = ExternalCsvListImportService.ParseEntries(csv);
        Assert.Equal(2, entries.Count);
        Assert.Null(entries[0].ImdbId);
        Assert.Equal("tt0111161", entries[1].ImdbId);
    }

    private sealed class FakeMovies : IMovieRepository
    {
        public required IReadOnlyList<Movie> Movies;
        public Movie? GetById(int id) => Movies.FirstOrDefault(m => m.Id == id);
        public Movie? GetByExternalId(string provider, string externalId) => null;
        public IReadOnlyList<Movie> ListAll() => Movies;
        public IReadOnlyList<Movie> ListPage(int afterId, int limit) => Movies;
        public int CountAll() => Movies.Count;
        public Movie Create(MovieCatalogData data, DateTimeOffset now) => throw new NotImplementedException();
        public Movie UpdateMetadata(int id, MovieCatalogData data, DateTimeOffset now) => throw new NotImplementedException();
        public void SetReviewMatch(int id, bool value) { }
        public void SetCustomDisplayTitle(int id, string? customDisplayTitle) { }
        public void RecordOpened(int id, DateTimeOffset openedAt) { }
        public void Delete(int id) { }
    }

    private sealed class FakePersonal : IPersonalLibraryRepository
    {
        public HashSet<int> ThrowOnRatingForMovieIds { get; } = new();
        public Dictionary<int, int> Ratings { get; } = new();
        private static PersonalMovieState State(int id) =>
            new(id, PersonalPreference.NoOpinion, null, 0, null, null, null);
        public PersonalMovieState GetState(int movieId) => State(movieId);
        public PersonalMovieState SetPreference(int movieId, PersonalPreference preference, DateTimeOffset now) => State(movieId);
        public PersonalMovieState ClearPreference(int movieId, DateTimeOffset now) => State(movieId);
        public PersonalMovieState AddToWatchlist(int movieId, DateTimeOffset now) => State(movieId);
        public PersonalMovieState RemoveFromWatchlist(int movieId, DateTimeOffset now) => State(movieId);
        public WatchEvent AddWatchEvent(int movieId, DateTimeOffset watchedAt, DateTimeOffset createdAt) => throw new NotImplementedException();
        public WatchEvent DeleteWatchEvent(int eventId) => throw new NotImplementedException();
        public IReadOnlyList<WatchEvent> GetWatchEvents(int movieId) => Array.Empty<WatchEvent>();
        public IReadOnlyList<PersonalMovieSummary> ListMovies(PersonalLibrarySection section, int limit = 100, int offset = 0) =>
            Array.Empty<PersonalMovieSummary>();
        public IReadOnlyList<CustomListRecord> ListCustomLists() => Array.Empty<CustomListRecord>();
        public int CreateCustomList(string name, DateTimeOffset now) => 1;
        public void RenameCustomList(int listId, string name, DateTimeOffset now) { }
        public void DeleteCustomList(int listId) { }
        public void DeleteCustomListCascade(int listId) { }
        public void AddMovieToCustomList(int listId, int movieId, DateTimeOffset now) { }
        public void RemoveMovieFromCustomList(int listId, int movieId) { }
        public IReadOnlySet<int> GetCustomListIdsForMovie(int movieId) => new HashSet<int>();
        public void AddShowToCustomList(int listId, int showId, DateTimeOffset now) { }
        public void RemoveShowFromCustomList(int listId, int showId) { }
        public IReadOnlySet<int> GetCustomListIdsForShow(int showId) => new HashSet<int>();
        public IReadOnlyList<CustomListMember> ListCustomListItems(int listId, int limit = int.MaxValue, int offset = 0) =>
            Array.Empty<CustomListMember>();
        public IReadOnlyDictionary<int, int> GetPersonalRatingsByKind(string mediaKind) => new Dictionary<int, int>();
        public void SetPersonalRating(string mediaKind, int mediaId, int rating, DateTimeOffset now)
        {
            if (ThrowOnRatingForMovieIds.Contains(mediaId)) throw new IOException("db locked");
            Ratings[mediaId] = rating;
        }
    }

    private static Movie MakeMovie(int id, string title, int year)
    {
        var now = DateTimeOffset.UtcNow;
        return new Movie(id,
            new MovieCatalogData(null, null, title, null, year, null, ImmutableArray<string>.Empty, null, null, null, MetadataStatus.Pending),
            now, now, now);
    }

    [Fact]
    public void Import_OneFailingRow_DoesNotAbortRemainingRows()
    {
        var movies = new FakeMovies { Movies = new[] { MakeMovie(1, "Alpha", 2001), MakeMovie(2, "Beta", 2002) } };
        var personal = new FakePersonal();
        personal.ThrowOnRatingForMovieIds.Add(1);
        var service = new ExternalCsvListImportService(movies, null, personal);
        var csv = "Const,Title,Year,Title Type,Your Rating\n" +
                  "tt0000001,Alpha,2001,movie,8\n" +
                  "tt0000002,Beta,2002,movie,9\n";

        var summary = service.ImportFromText(csv, new ExternalCsvImportOptions(TargetListName: null, ImportRatings: true));

        Assert.Equal(1, summary.Imported);
        Assert.Equal(1, summary.Skipped);
        Assert.Equal(9, personal.Ratings[2]);
    }
}
