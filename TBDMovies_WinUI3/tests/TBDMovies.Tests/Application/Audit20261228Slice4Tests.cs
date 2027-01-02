using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Dto;
using TBDMovies.Application.Playback;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Trakt;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Personal;
using TBDMovies.Domain.Playback;
using TBDMovies.FileSystem.Subtitles;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Xunit;

namespace TBDMovies.Tests.Application;

/// <summary>
/// Slice 4 guards for the 2026-12-28 audit (deferred-items slice D + stats
/// slice E): D-B6 cloud custom-list ADD pending, D-A8 diary Trakt push throw,
/// D-A9/D-A10 TraktAuth device-flow windows, D-A13 SharePrefix extended-UNC,
/// D-A16 instant-exit launch anchor, D-A18/D-A19 subtitle archive folders and
/// episode parsing, D-A22 MatchMediaDialog stale state, D-A24 Settings
/// confirm claim/queue-wait, D-A25 probe-persist path guard, D-B7
/// localization parity, E-M1 Stats monthly fallback. UI properties are
/// source-pinned (WinUI cannot be referenced from tests), following the
/// Audit20261227Slice1/4 pattern; everything referenceable is tested for real.
/// </summary>
public sealed class Audit20261228Slice4Tests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), $"tbdmovies_s4_{Guid.NewGuid():N}");
    private readonly string _connectionString;
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

    public Audit20261228Slice4Tests()
    {
        Directory.CreateDirectory(_directory);
        _connectionString = $"Data Source={Path.Combine(_directory, "library.db")}";
        new DatabaseMigrator(_connectionString).Migrate();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); } catch { }
    }

    private static string UiDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "src", "TBDMovies.UI");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate src/TBDMovies.UI from the test output directory.");
    }

    // Line endings normalized to \n so multiline source pins behave the
    // same on CRLF and LF checkouts (audit 2026-12-30 M4).
    private static string UiSource(params string[] parts) =>
        File.ReadAllText(Path.Combine(UiDirectory(), Path.Combine(parts))).Replace("\r\n", "\n");

    // ---------- D-B6: cloud custom-list ADD queues a pending ADD ----------

    [Fact]
    public void CloudAdd_ToSyncedList_QueuesPendingAdd_DedupedOnReAdd()
    {
        var repo = new PersonalLibraryRepository(_connectionString);
        var listId = repo.UpsertTraktCustomList("Synced", 424242, "synced", Now);

        repo.AddCloudMediaToCustomList(listId, CustomListMediaKind.Movie, 550, Now, "Fight Club", 1999);
        repo.AddCloudMediaToCustomList(listId, CustomListMediaKind.Movie, 550, Now, "Fight Club", 1999);

        var pending = repo.ListPendingActions(listId)
            .Where(a => a.ActionType == "ADD")
            .ToList();
        var action = Assert.Single(pending);
        Assert.Equal(550, action.TmdbId);
        Assert.Equal(CustomListMediaKind.Movie, action.MediaKind);
    }

    [Fact]
    public void CloudAdd_FromSyncPull_QueuesNoPendingAdd()
    {
        var repo = new PersonalLibraryRepository(_connectionString);
        var listId = repo.UpsertTraktCustomList("Synced", 424243, "synced", Now);

        // The sync-pull caller passes recordPending: false — the item came
        // FROM Trakt, an ADD back would be churn.
        repo.AddCloudMediaToCustomList(
            listId, CustomListMediaKind.Show, 1399, Now, "Show", 2011, recordPending: false);

        Assert.DoesNotContain(repo.ListPendingActions(listId), a => a.ActionType == "ADD");
        Assert.Single(repo.ListCustomListItems(listId));
    }

    [Fact]
    public void CloudAdd_ToUnlinkedList_QueuesNoPendingAdd()
    {
        var repo = new PersonalLibraryRepository(_connectionString);
        var listId = repo.CreateCustomList("Local only", Now);

        repo.AddCloudMediaToCustomList(listId, CustomListMediaKind.Movie, 550, Now, "Fight Club", 1999);

        Assert.DoesNotContain(repo.ListPendingActions(listId), a => a.ActionType == "ADD");
    }

    [Fact]
    public void CloudAdd_LocalMergeBranch_QueuesPendingAdd()
    {
        var repo = new PersonalLibraryRepository(_connectionString);
        var listId = repo.CreateCustomList("Merge", Now);

        using (var conn = new SqliteConnection(_connectionString))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO movies (id, title, year, provider, external_id, date_added, metadata_status, created_at, updated_at)
                VALUES (101, 'Fight Club', 1999, 'tmdb', '550', '2026-01-01', 'READY', '2026-01-01', '2026-01-01');
                """;
            cmd.ExecuteNonQuery();
        }

        // Local member added while unlinked (no pending), then the list gets
        // linked, then the cloud add hits the local-merge early return.
        repo.AddMovieToCustomList(listId, 101, Now);
        using (var conn = new SqliteConnection(_connectionString))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE custom_lists SET trakt_list_id = 424244 WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", listId);
            cmd.ExecuteNonQuery();
        }

        repo.AddCloudMediaToCustomList(listId, CustomListMediaKind.Movie, 550, Now, "Fight Club", 1999);

        var pending = repo.ListPendingActions(listId).Where(a => a.ActionType == "ADD").ToList();
        Assert.Single(pending);
        Assert.Equal(550, pending[0].TmdbId);
    }

    // ---------- D-A25: probe persist is conditional on the probed path ----------

    [Fact]
    public void MarkMissingIfPathUnchanged_OnlyMarksWhenPathStillMatches()
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        var files = new MediaFileRepository(conn);
        var probedPath = Path.Combine(_directory, "movie.mkv");
        var added = files.Add(new VerifiedMediaFileFacts(probedPath, 100, ".mkv", null, null, null, Now));

        // Relinked during the probe: the probed (old) path no longer matches.
        Assert.False(files.MarkMissingIfPathUnchanged(
            added.Id, Path.Combine(_directory, "other.mkv"), Now));
        Assert.Equal(MediaFileStatus.Present, files.GetById(added.Id)!.Status);

        Assert.True(files.MarkMissingIfPathUnchanged(added.Id, probedPath, Now));
        Assert.Equal(MediaFileStatus.Missing, files.GetById(added.Id)!.Status);

        // Gone row: no-op, no throw.
        Assert.False(files.MarkMissingIfPathUnchanged(added.Id + 999, probedPath, Now));
    }

    [Fact]
    public void MovieDetails_probe_persist_uses_path_conditional_mark()
    {
        var page = UiSource("Views", "MovieDetailsPage.xaml.cs");
        Assert.Contains("MarkMediaFileMissingIfPathUnchanged(id, file.FilePath)", page, StringComparison.Ordinal);
    }

    // ---------- D-A13: SharePrefix extended-UNC grouping ----------

    [Theory]
    [InlineData(@"\\?\UNC\serverA\share\movie.mkv", @"\\SERVERA\SHARE")]
    [InlineData(@"\\.\UNC\serverA\share\movie.mkv", @"\\SERVERA\SHARE")]
    [InlineData(@"\\serverA\share\movie.mkv", @"\\SERVERA\SHARE")]
    [InlineData(@"\\serverB\share\movie.mkv", @"\\SERVERB\SHARE")]
    [InlineData(@"D:\Movies\movie.mkv", @"D:\")]
    public void SharePrefix_GroupsByRealShare(string path, string expected)
    {
        Assert.Equal(expected, StorageAnalysisRepository.SharePrefix(path));
    }

    [Fact]
    public void SharePrefix_GlobalRoot_DoesNotGroupUnrelatedPaths()
    {
        var a = StorageAnalysisRepository.SharePrefix(@"\\?\GLOBALROOT\Device\HarddiskVolume1\a.mkv");
        var b = StorageAnalysisRepository.SharePrefix(@"\\?\GLOBALROOT\Device\HarddiskVolume2\b.mkv");
        Assert.NotEqual(a, b);
    }

    // ---------- D-A18/D-A19: subtitle archive folders + episode parsing ----------

    private static byte[] ZipOf(params (string Name, string Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name);
                using var writer = new StreamWriter(entry.Open());
                writer.Write(content);
            }
        }
        return ms.ToArray();
    }

    private static string Srt(string marker) => $"1\n00:00:01,000 --> 00:00:02,000\n{marker}";

    [Fact]
    public void Extract_EpisodeInFolderNames_PicksRequestedEpisode()
    {
        var zip = ZipOf(
            ("S01E01/sub.srt", Srt("E01")),
            ("S01E05/sub.srt", Srt("E05")),
            ("S01E06/sub.srt", Srt("E06")));

        var (bytes, _) = SubtitleDownloadService.ExtractSubtitleEntry(zip, "ar", 1, 5);

        Assert.Contains("E05", Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public void Extract_LanguageInFolderNames_PicksRequestedLanguage()
    {
        var zip = ZipOf(
            ("English/sub.srt", Srt("EN")),
            ("Arabic/sub.srt", Srt("AR")));

        var (bytes, _) = SubtitleDownloadService.ExtractSubtitleEntry(zip, "ar", null, null);

        Assert.Contains("AR", Encoding.UTF8.GetString(bytes));
    }

    [Theory]
    [InlineData("Show.S01E06v2.ar.srt", 1, new[] { 6 })]
    [InlineData("Show.S01EP06.ar.srt", 1, new[] { 6 })]
    [InlineData("Show.S01E05E06.ar.srt", 1, new[] { 5, 6 })]
    [InlineData("Show.S01E05-E06.ar.srt", 1, new[] { 5, 6 })]
    [InlineData("Show.S01E06.ar.srt", 1, new[] { 6 })]
    [InlineData("Show.1x06v2.ar.srt", 1, new[] { 6 })]
    public void ParseSeasonEpisodes_HandlesPackSpellings(string name, int season, int[] episodes)
    {
        var (parsedSeason, parsedEpisodes) = SubtitleDownloadService.ParseSeasonEpisodes(name);
        Assert.Equal(season, parsedSeason);
        Assert.Equal(episodes, parsedEpisodes);
    }

    [Fact]
    public void Extract_WrongEpisodeVersionSuffix_IsExcludedNotSaved()
    {
        // Single-entry archive for E06 (v2 spelling) requested as E05 must
        // refuse, not save E06's subtitle as E05's.
        var zip = ZipOf(("Show.S01E06v2.ar.srt", Srt("E06")));

        Assert.Throws<InvalidOperationException>(
            () => SubtitleDownloadService.ExtractSubtitleEntry(zip, "ar", 1, 5));
    }

    [Fact]
    public void Extract_MultiEpisodeEntry_ServesEitherEpisode()
    {
        var zip = ZipOf(
            ("Show.S01E05E06.ar.srt", Srt("E05E06")),
            ("Show.S01E07.ar.srt", Srt("E07")));

        var (bytes, _) = SubtitleDownloadService.ExtractSubtitleEntry(zip, "ar", 1, 6);

        Assert.Contains("E05E06", Encoding.UTF8.GetString(bytes));
    }

    // ---------- D-A9/D-A10: TraktAuth device-flow windows ----------

    private sealed class GatedAuthClient : ITraktAuthClient
    {
        public TaskCompletionSource GenerateGate { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource GenerateEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource RefreshGate { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource RefreshEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Exception? RefreshException { get; set; }

        public async Task<TraktDeviceCode> GenerateDeviceCodeAsync(
            string clientId, CancellationToken cancellationToken = default)
        {
            GenerateEntered.TrySetResult();
            await GenerateGate.Task.ConfigureAwait(false);
            return new TraktDeviceCode("dev-1", "USER-1", "https://trakt.tv/activate", 600, 5, Now);
        }

        public Task<TraktPollResponse> PollDeviceTokenAsync(
            string deviceCode, string clientId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TraktPollResponse(
                TraktPollStatus.Success,
                Tokens: new TraktTokenPair(
                    "new-access", "new-refresh", "bearer", 3600, "public",
                    Now.ToUnixTimeSeconds())));

        public async Task<TraktTokenPair> RefreshTokenAsync(
            string clientId, string redirectUri, string refreshToken,
            CancellationToken cancellationToken = default)
        {
            RefreshEntered.TrySetResult();
            await RefreshGate.Task.ConfigureAwait(false);
            if (RefreshException is not null)
            {
                throw RefreshException;
            }

            return new TraktTokenPair(
                "refreshed-access", "refreshed-refresh", "bearer", 3600, "public",
                Now.ToUnixTimeSeconds());
        }

        public Task RevokeTokenAsync(
            string clientId, string token, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class MemoryCredentialStore : ITraktCredentialStore
    {
        private TraktCredentialPayload? _payload;
        public bool ThrowOnWrite { get; set; }

        public TraktCredentialPayload? Read() => _payload;

        public void Write(TraktCredentialPayload payload)
        {
            if (ThrowOnWrite)
            {
                throw new InvalidOperationException("synthetic store failure");
            }

            _payload = payload;
        }

        public void Delete() => _payload = null;
    }

    private static (TraktAuthService Service, GatedAuthClient Client, MemoryCredentialStore Store)
        ConnectedAuthService()
    {
        var client = new GatedAuthClient();
        var store = new MemoryCredentialStore();
        store.Write(new TraktCredentialPayload(
            "test-client-id", "old-access", "old-refresh", "bearer", 3600, "public",
            Now.ToUnixTimeSeconds()));
        var service = new TraktAuthService(
            client,
            store,
            new TraktAuthConfig("test-client-id", "https://localhost/callback"),
            new FixedTimeProvider(Now),
            (_, _) => Task.CompletedTask);
        return (service, client, store);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task InvalidGrant_DuringBeginWindow_DoesNotKillStartingDeviceFlow()
    {
        var (service, client, _) = ConnectedAuthService();
        client.RefreshException = new TraktInvalidGrantException("invalid_grant");

        // Detached refresh in flight, then the user clicks Connect: Begin is
        // in its GenerateDeviceCode network window (no code installed yet)
        // when the invalid_grant lands.
        var refresh = service.GetAccessTokenAsync(forceRefresh: true);
        await client.RefreshEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var begin = service.BeginDeviceAuthAsync();
        await client.GenerateEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        client.RefreshGate.TrySetResult();
        await Assert.ThrowsAsync<TraktAuthException>(() => refresh);

        client.GenerateGate.TrySetResult();
        var deviceCode = await begin.WaitAsync(TimeSpan.FromSeconds(10));
        var state = await service.CompleteDeviceAuthAsync(deviceCode)
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(state.IsConnected);
    }

    [Fact]
    public async Task RefreshStoreFailure_DoesNotKillPendingDeviceFlow()
    {
        var (service, client, store) = ConnectedAuthService();
        client.GenerateGate.TrySetResult();
        var deviceCode = await service.BeginDeviceAuthAsync()
            .WaitAsync(TimeSpan.FromSeconds(10));

        var refresh = service.GetAccessTokenAsync(forceRefresh: true);
        await client.RefreshEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        store.ThrowOnWrite = true;
        client.RefreshGate.TrySetResult();
        await Assert.ThrowsAsync<TraktAuthException>(() => refresh);
        store.ThrowOnWrite = false;

        // The pending flow's bound generation survived the store failure.
        var state = await service.CompleteDeviceAuthAsync(deviceCode)
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(state.IsConnected);
    }

    // ---------- D-A16: instant-exit window anchored at launch ----------

    private sealed class SlowPrepLauncher : IPlayerProcessLauncher
    {
        public Action? OnLaunch { get; set; }
        public Func<double, double?, Task>? OnEnded { get; private set; }

        public Task<bool> LaunchAndTrackAsync(
            string mediaPath,
            double startPositionSeconds,
            double? totalDurationSeconds,
            MediaPlayerType playerType,
            string? customPlayerPath,
            string? customArgsTemplate,
            Func<double, double?, Task> onPlaybackEnded,
            CancellationToken cancellationToken = default,
            Func<double, double?, bool, Task>? onProgressTick = null,
            string? subtitleFilePath = null)
        {
            OnEnded = onPlaybackEnded;
            // Launch prep (NAS probe, player config, cold start) eats 30s
            // before the process actually starts.
            OnLaunch?.Invoke();
            return Task.FromResult(true);
        }
    }

    private sealed class FakePersonal : IPersonalLibraryRepository
    {
        public PlaybackProgressRecord? SavedProgress { get; set; }
        public List<int> Clears { get; } = [];
        public List<int> WatchEvents { get; } = [];

        public PlaybackProgressRecord? GetPlaybackProgress(int mediaFileId) => SavedProgress;

        public void SavePlaybackProgress(
            int mediaFileId, double positionSeconds, double? totalDurationSeconds, DateTimeOffset now) =>
            SavedProgress = new PlaybackProgressRecord(mediaFileId, positionSeconds, totalDurationSeconds, now);

        public void ClearPlaybackProgress(int mediaFileId)
        {
            Clears.Add(mediaFileId);
            SavedProgress = null;
        }

        private static PersonalMovieState State(int id) =>
            new(id, PersonalPreference.NoOpinion, null, 0, null, null, null);
        public PersonalMovieState GetState(int movieId) => State(movieId);
        public PersonalMovieState SetPreference(int movieId, PersonalPreference preference, DateTimeOffset now) => State(movieId);
        public PersonalMovieState ClearPreference(int movieId, DateTimeOffset now) => State(movieId);
        public PersonalMovieState AddToWatchlist(int movieId, DateTimeOffset now) => State(movieId);
        public PersonalMovieState RemoveFromWatchlist(int movieId, DateTimeOffset now) => State(movieId);
        public WatchEvent AddWatchEvent(int movieId, DateTimeOffset watchedAt, DateTimeOffset createdAt)
        {
            WatchEvents.Add(movieId);
            return null!;
        }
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
    }

    [Fact]
    public async Task InstantExit_AfterLongLaunchPrep_StillGuarded()
    {
        var now = Now;
        var personal = new FakePersonal
        {
            SavedProgress = new PlaybackProgressRecord(7, 550, 1000, now)
        };
        var launcher = new SlowPrepLauncher { OnLaunch = () => now = now.AddSeconds(30) };
        var service = new PlaybackTrackingService(
            launcher, personalLibraryRepository: personal, clock: () => now);

        var target = new PlaybackMediaTarget(
            7, @"C:\Movies\film.mkv", 600, IsMovie: true,
            MovieId: 3, MovieTmdbId: 550, MovieTitle: "Film");
        Assert.True(await service.StartPlaybackAsync(target));

        // Player exits 2s after actually launching, at the resume point.
        now = now.AddSeconds(2);
        await launcher.OnEnded!(550, 600);

        Assert.Empty(personal.WatchEvents);
        Assert.Empty(personal.Clears);
        Assert.False(service.LastPlaybackEnded!.QualifiedAsWatched);
    }

    // ---------- D-B7: localization parity ----------

    private static (HashSet<string> English, HashSet<string> Arabic) LocalizationKeys()
    {
        var source = UiSource("Services", "LocalizationService.cs");
        var arabicStart = source.IndexOf("Arabic = new Dictionary", StringComparison.Ordinal);
        Assert.True(arabicStart > 0, "Arabic dictionary not found");
        var englishPart = source[..arabicStart];
        var arabicPart = source[arabicStart..];
        var arabicEnd = arabicPart.IndexOf(
            "public static UiLanguage CurrentLanguage", StringComparison.Ordinal);
        Assert.True(arabicEnd > 0, "Arabic dictionary end not found");
        arabicPart = arabicPart[..arabicEnd];

        var keyPattern = new Regex("""\["([^"]+)"\]\s*=""");
        var english = keyPattern.Matches(englishPart).Select(m => m.Groups[1].Value).ToList();
        var arabic = keyPattern.Matches(arabicPart).Select(m => m.Groups[1].Value).ToList();

        // No duplicate keys inside either dictionary.
        Assert.Equal(english.Count, english.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(arabic.Count, arabic.Distinct(StringComparer.Ordinal).Count());
        return (english.ToHashSet(StringComparer.Ordinal), arabic.ToHashSet(StringComparer.Ordinal));
    }

    [Fact]
    public void Localization_EnglishAndArabicKeySetsAreEqual()
    {
        var (english, arabic) = LocalizationKeys();
        Assert.Equal(
            english.OrderBy(k => k, StringComparer.Ordinal),
            arabic.OrderBy(k => k, StringComparer.Ordinal));
    }

    [Fact]
    public void Localization_LiteralReferencesAndDynamicKeysExist()
    {
        var (english, _) = LocalizationKeys();

        var referenced = new HashSet<string>(StringComparer.Ordinal);
        var literalPattern = new Regex("""(?:Text|Format)\("([A-Za-z0-9_]+)"(?!\s*\+)""");
        var confirmPattern = new Regex("""ConfirmAsync\("([A-Za-z0-9_]+)"\s*,\s*"([A-Za-z0-9_]+)""");
        foreach (var path in Directory.EnumerateFiles(UiDirectory(), "*.cs", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(path);
            foreach (Match match in literalPattern.Matches(text))
            {
                referenced.Add(match.Groups[1].Value);
            }

            foreach (Match match in confirmPattern.Matches(text))
            {
                referenced.Add(match.Groups[1].Value);
                referenced.Add(match.Groups[2].Value);
            }
        }

        // Dynamic keys: "TvEvidence" + TvEvidenceSource, "TvWarning" + code.
        foreach (var name in Enum.GetNames<TvEvidenceSource>())
        {
            referenced.Add("TvEvidence" + name);
        }

        foreach (var name in Enum.GetNames<TvBatchWarningCode>())
        {
            referenced.Add("TvWarning" + name);
        }

        var missing = referenced
            .Where(k => !english.Contains(k))
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToArray();
        Assert.True(missing.Length == 0, $"Missing localization keys: {string.Join(", ", missing)}");
    }

    // ---------- UI source guards (D-A8, D-A22, D-A24, E-M1) ----------

    [Fact]
    public void Diary_TraktUnwatch_ResolvesTmdbInsideBackgroundTask()
    {
        var diary = UiSource("Views", "WatchDiaryDialog.cs");
        var push = diary[diary.IndexOf("private static void PushTraktUnwatchIfLastEvent", StringComparison.Ordinal)..];
        var taskRun = push.IndexOf("_ = Task.Run", StringComparison.Ordinal);
        var resolve = push.IndexOf("GetMovieTmdbId", StringComparison.Ordinal);
        Assert.True(taskRun >= 0 && resolve > taskRun,
            "TMDB resolution must happen inside the background task, not synchronously after the delete");
        Assert.Contains("ResolveTmdbIdWithRetry", push, StringComparison.Ordinal);
        Assert.Contains("AppDiagnosticsLog.Record", push, StringComparison.Ordinal);
    }

    [Fact]
    public void MatchMedia_StaleQuery_HidesSpinnerAndBlocksApply()
    {
        var dialog = UiSource("Views", "MatchMediaDialog.cs");
        Assert.Contains("private bool IsQueryStale()", dialog, StringComparison.Ordinal);
        // Both search branches plus the central OnCandidateChosen guard
        // (review must-fix: Enter/Down+Enter must not apply a stale
        // candidate) use the title+year stale check.
        Assert.Equal(3, dialog.Split("if (IsQueryStale())").Length - 1);
        var chosen = dialog[dialog.IndexOf("private void OnCandidateChosen()", StringComparison.Ordinal)..];
        Assert.True(
            chosen.IndexOf("if (IsQueryStale())", StringComparison.Ordinal)
                < chosen.IndexOf("_acceptedViaDoubleClick = true;", StringComparison.Ordinal),
            "OnCandidateChosen must refuse stale candidates before accepting");
        Assert.Contains("if (IsQueryStale() && _appliedLinkText is null)", dialog, StringComparison.Ordinal);
        Assert.Contains("MatchQueryChangedSearchAgain", dialog, StringComparison.Ordinal);
        Assert.Contains(
            "IsPrimaryButtonEnabled = _candidateList.SelectedItem != null && !IsQueryStale();",
            dialog, StringComparison.Ordinal);
    }

    [Fact]
    public void Settings_ConfirmsClaimAndBoundQueueWait()
    {
        var page = UiSource("Views", "SettingsPage.xaml.cs");
        Assert.Contains("_clearIgnoredBusy", page, StringComparison.Ordinal);
        Assert.Contains("ClearIgnoredConfirmBodyFormat", page, StringComparison.Ordinal);
        Assert.Contains("TraktConfigChangeDisconnectBody", page, StringComparison.Ordinal);
        var confirm = page[page.IndexOf("private async Task<bool> ConfirmTextAsync", StringComparison.Ordinal)..];
        Assert.Contains(
            "ContentDialogCoordinator.ShowAsync(dialog, TimeSpan.FromSeconds(60))",
            confirm, StringComparison.Ordinal);
        // Dead key-equality fallbacks are gone (keys exist in both dicts).
        Assert.DoesNotContain("== \"TraktClientIdRequired\" ?", page, StringComparison.Ordinal);
        Assert.DoesNotContain("== \"TraktRedirectUriInvalid\" ?", page, StringComparison.Ordinal);
    }

    [Fact]
    public void Stats_MonthlyFallbackOnlyForAllTime()
    {
        var page = UiSource("Views", "StatsPage.xaml.cs");
        Assert.Contains("isAllTime", page, StringComparison.Ordinal);
        var monthly = page[page.IndexOf("var monthlyActivity", StringComparison.Ordinal)..];
        Assert.Contains("Array.Empty<MonthlyWatchStatItem>()", monthly, StringComparison.Ordinal);
    }
}
