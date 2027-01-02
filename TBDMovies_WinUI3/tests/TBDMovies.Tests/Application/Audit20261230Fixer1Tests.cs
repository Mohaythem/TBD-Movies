using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Trakt;
using TBDMovies.Domain.Library.Personal;
using TBDMovies.Domain.Library.Shows;
using TBDMovies.Infrastructure.Persistence;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Xunit;

namespace TBDMovies.Tests.Application;

/// <summary>
/// Audit 2026-12-30 fixer 1: A-S1 (malformed Trakt list entries), A-S5
/// (create-list slug fallback), A-S3 (backdated batch mark-watched guards),
/// C-S1 (context-menu localized error messages), slice-C M1 (AddMedia
/// CorrectionVisibility/FileName notifications), 28-S17 (Library batch
/// timestamp), 27-24 (restore typed Trakt Client ID). UI-only items use
/// scoped source pins because the WinUI project cannot be referenced here.
/// </summary>
public sealed class Audit20261230Fixer1Tests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"tbdmovies_fixer1_20261230_{Guid.NewGuid():N}");
    private readonly string _cs;

    public Audit20261230Fixer1Tests()
    {
        Directory.CreateDirectory(_dir);
        _cs = $"Data Source={Path.Combine(_dir, "library.db")}";
        new DatabaseMigrator(_cs).Migrate();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        SqliteConnections.ClearWalCache();
        try { Directory.Delete(_dir, true); } catch { }
    }

    // ---------- A-S1: malformed list entries are skipped, not wedging sync ----------

    [Fact]
    public void ParseLists_SkipsMalformedEntries_KeepsGoodOnes()
    {
        const string payload = """
            [
              { "name": "Good", "ids": { "trakt": 101, "slug": "good" } },
              { "name": "No ids" },
              { "name": "Zero id", "ids": { "trakt": 0, "slug": "zero" } },
              { "name": "Negative id", "ids": { "trakt": -5, "slug": "neg" } },
              { "name": "", "ids": { "trakt": 102, "slug": "blank" } },
              { "name": "   ", "ids": { "trakt": 103, "slug": "spaces" } },
              { "name": 42, "ids": { "trakt": 104, "slug": "numeric-name" } },
              { "name": "Ids not object", "ids": "oops" },
              42,
              "not an object",
              null,
              { "name": "Slug wrong type", "description": 7, "ids": { "trakt": 105, "slug": 9 } },
              { "name": "Also good", "ids": { "trakt": 106, "slug": "also-good" } }
            ]
            """;
        using var doc = JsonDocument.Parse(payload);

        var lists = TraktDataProjections.ParseLists(doc.RootElement);

        Assert.Equal(new long[] { 101, 105, 106 }, lists.Select(l => l.TraktId).ToArray());
        Assert.Equal("good", lists[0].Slug);
        // Wrong-typed optional fields degrade to empty/null, entry survives.
        Assert.Equal(string.Empty, lists[1].Slug);
        Assert.Null(lists[1].Description);
    }

    // ---------- MF1 (review): skipped entry must not sweep-delete local list ----------

    private sealed class ReconcileAuthStub : ITraktAuthService
    {
        public TraktAuthState GetAuthState() =>
            TraktAuthState.ConnectedState("uuid-123", DateTimeOffset.UtcNow.AddHours(1));
        public Task<TraktDeviceCode> BeginDeviceAuthAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<TraktAuthState> CompleteDeviceAuthAsync(TraktDeviceCode deviceCode, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<string> GetAccessTokenAsync(bool forceRefresh = false, string? rejectedAccessToken = null, CancellationToken cancellationToken = default) =>
            Task.FromResult("token");
        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RejectAccessTokenAsync(string rejectedAccessToken, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public Task<bool> RecordVerifiedAccountAsync(string accountId, string expectedAccessToken, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private sealed class ReconcileDataStub : TraktDataClientStubBase
    {
    }

    private sealed class ReconcileCacheStub : ITraktCacheRepository
    {
        private readonly Dictionary<(string, string), TraktCacheEntry> _entries = new();
        public TraktCacheEntry? Get(string accountId, string resourceKey) =>
            _entries.TryGetValue((accountId, resourceKey), out var entry) ? entry : null;
        public IReadOnlyList<TraktCacheSummary> List(string accountId) => Array.Empty<TraktCacheSummary>();
        public void SaveComplete(string accountId, string resourceKey, string payloadJson, DateTimeOffset now, CancellationToken cancellationToken = default) =>
            _entries[(accountId, resourceKey)] = new TraktCacheEntry(accountId, resourceKey, payloadJson, now, now, null);
        public void RecordFailure(string accountId, string resourceKey, TraktCacheErrorCode errorCode, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
        }
        public void DeleteAccount(string accountId, CancellationToken cancellationToken = default) => _entries.Clear();
    }

    private TraktSyncService CreateReconcileService(PersonalLibraryRepository repo, string listsPayload)
    {
        var cache = new ReconcileCacheStub();
        cache.SaveComplete("uuid-123", TraktCacheResourceKeys.Lists, listsPayload, Now);
        return new TraktSyncService(
            new ReconcileAuthStub(), new ReconcileDataStub(), cache,
            TraktDefaults.CreateDefaultConfig(),
            settingsRepository: null, timeProvider: null, snapshotBuilder: null,
            personalLibraryRepository: repo);
    }

    [Fact]
    public async Task Reconcile_BlankNameRemoteEntry_KeepsLocalListAndMembers_GoodListsStillReconcile()
    {
        var repo = new PersonalLibraryRepository(_cs);
        var blankId = repo.UpsertTraktCustomList("Blank Remote", 777, "blank-remote", Now);
        repo.AddCloudMediaToCustomList(blankId, CustomListMediaKind.Movie, 550, Now, "Movie", 2020, recordPending: false);
        repo.UpsertTraktCustomList("Gone Remote", 999, "gone-remote", Now);

        using var service = CreateReconcileService(repo, """
            [
              { "name": "", "ids": { "trakt": 777, "slug": "blank-remote" } },
              { "name": "Good", "ids": { "trakt": 888, "slug": "good" } }
            ]
            """);

        var ok = await service.ReconcileCustomListsAsync(
            "uuid-123", userListsSuccess: true,
            new Dictionary<long, bool>(), new HashSet<long>(), CancellationToken.None);

        Assert.True(ok);
        var traktIds = repo.ListCustomLists().Select(l => l.TraktListId).ToArray();
        // Skipped-but-present 777 survives with its member; good 888
        // reconciles in; genuinely absent 999 is still swept.
        Assert.Contains(777L, traktIds);
        Assert.Contains(888L, traktIds);
        Assert.DoesNotContain(999L, traktIds);
        Assert.Equal(1, ScalarLong($"SELECT COUNT(*) FROM custom_list_members WHERE list_id = {blankId};"));
    }

    [Theory]
    [InlineData("""[{ "name": "", "ids": { "trakt": 777 } }]""")]   // non-empty, zero parse
    [InlineData("""{ "lists": [] }""")]                              // payload shape changed
    public async Task Reconcile_UnrecognizedListsPayload_AbortsWithoutSweep(string payload)
    {
        var repo = new PersonalLibraryRepository(_cs);
        repo.UpsertTraktCustomList("Blank Remote", 777, "blank-remote", Now);
        repo.UpsertTraktCustomList("Other Remote", 999, "other-remote", Now);

        using var service = CreateReconcileService(repo, payload);
        var ok = await service.ReconcileCustomListsAsync(
            "uuid-123", userListsSuccess: true,
            new Dictionary<long, bool>(), new HashSet<long>(), CancellationToken.None);

        Assert.False(ok);
        var traktIds = repo.ListCustomLists().Select(l => l.TraktListId).ToArray();
        Assert.Contains(777L, traktIds);
        Assert.Contains(999L, traktIds);
    }

    // ---------- S1 (review): blank slug never overwrites a good slug ----------

    [Fact]
    public void UpsertTraktCustomList_BlankSlug_KeepsStoredSlug()
    {
        var repo = new PersonalLibraryRepository(_cs);
        var id = repo.UpsertTraktCustomList("My List", 777, "my-list", Now);

        repo.UpsertTraktCustomList("My List", 777, "", Now);
        Assert.Equal("my-list", repo.ListCustomLists().Single(l => l.Id == id).TraktSlug);

        repo.UpsertTraktCustomList("My List", 777, "   ", Now);
        Assert.Equal("my-list", repo.ListCustomLists().Single(l => l.Id == id).TraktSlug);

        repo.UpsertTraktCustomList("My List", 777, null, Now);
        Assert.Equal("my-list", repo.ListCustomLists().Single(l => l.Id == id).TraktSlug);

        // A real slug still updates (trimmed).
        repo.UpsertTraktCustomList("My List", 777, "  renamed-list  ", Now);
        Assert.Equal("renamed-list", repo.ListCustomLists().Single(l => l.Id == id).TraktSlug);

        // New list with a blank slug stores NULL, not "".
        var newId = repo.UpsertTraktCustomList("Fresh", 888, "", Now);
        Assert.Null(repo.ListCustomLists().Single(l => l.Id == newId).TraktSlug);
    }

    // ---------- A-S5: create-list link falls back to a derived slug ----------

    [Theory]
    [InlineData("""{"ids":{"trakt":123}}""")]                       // slug absent
    [InlineData("""{"ids":{"trakt":123,"slug":null}}""")]
    [InlineData("""{"ids":{"trakt":123,"slug":""}}""")]
    [InlineData("""{"ids":{"trakt":123,"slug":"   "}}""")]
    [InlineData("""{"ids":{"trakt":123,"slug":42}}""")]
    public void TryParseCreatedListLink_MissingSlug_DerivesSlugFromName(string json)
    {
        using var doc = JsonDocument.Parse(json);

        var linked = TraktSyncService.TryParseCreatedListLink(
            doc.RootElement, "My List", out var traktListId, out var traktSlug);

        Assert.True(linked);
        Assert.Equal(123, traktListId);
        Assert.Equal("my-list", traktSlug);
    }

    [Fact]
    public void TryParseCreatedListLink_PresentSlug_IsKept()
    {
        using var doc = JsonDocument.Parse("""{"ids":{"trakt":123,"slug":"custom-slug"}}""");

        var linked = TraktSyncService.TryParseCreatedListLink(
            doc.RootElement, "My List", out var traktListId, out var traktSlug);

        Assert.True(linked);
        Assert.Equal(123, traktListId);
        Assert.Equal("custom-slug", traktSlug);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void TryParseCreatedListLink_BlankLocalName_FallsBackToIdSlug(string localName)
    {
        using var doc = JsonDocument.Parse("""{"ids":{"trakt":123}}""");

        var linked = TraktSyncService.TryParseCreatedListLink(
            doc.RootElement, localName, out var traktListId, out var traktSlug);

        Assert.True(linked);
        Assert.Equal(123, traktListId);
        Assert.Equal("list-123", traktSlug);
    }

    [Fact]
    public void TryParseCreatedListLink_PresentSlugWithSpaces_IsTrimmed()
    {
        using var doc = JsonDocument.Parse("""{"ids":{"trakt":123,"slug":"  custom-slug  "}}""");

        var linked = TraktSyncService.TryParseCreatedListLink(
            doc.RootElement, "My List", out _, out var traktSlug);

        Assert.True(linked);
        Assert.Equal("custom-slug", traktSlug);
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"ids":{"slug":"x"}}""")]
    [InlineData("""{"ids":{"trakt":0,"slug":"x"}}""")]
    [InlineData("""{"ids":{"trakt":-1,"slug":"x"}}""")]
    [InlineData("""{"ids":{"trakt":"123","slug":"x"}}""")]
    [InlineData("""{"ids":null}""")]
    [InlineData("""[]""")]
    public void TryParseCreatedListLink_NoUsableTraktId_ReturnsFalse(string json)
    {
        using var doc = JsonDocument.Parse(json);

        var linked = TraktSyncService.TryParseCreatedListLink(
            doc.RootElement, "My List", out var traktListId, out _);

        Assert.False(linked);
        Assert.Equal(0, traktListId);
    }

    // ---------- A-S3: backdated batch mark keeps newer active viewing ----------

    private (int ShowId, int SeasonId) SeedShow(string externalId)
    {
        using var connection = SqliteConnections.Open(_cs);
        var show = new TvShowRepository(connection)
            .Create(new TvShowCatalogData("tmdb", externalId, "Show " + externalId, year: 2026), Now);
        var season = new TvSeasonRepository(connection).Create(show.Id, 1, "S1", null, Now);
        return (show.Id, season.Id);
    }

    private int SeedEpisode(int seasonId, int number, string? airDate)
    {
        using var connection = SqliteConnections.Open(_cs);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO tv_episodes (season_id, episode_number, air_date, created_at, updated_at)
            VALUES ($season, $number, $air, $now, $now);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$season", seasonId);
        cmd.Parameters.AddWithValue("$number", number);
        cmd.Parameters.AddWithValue("$air", (object?)airDate ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$now", Now.ToString("O"));
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private long ScalarLong(string sql)
    {
        using var connection = SqliteConnections.Open(_cs);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private void Exec(string sql)
    {
        using var connection = SqliteConnections.Open(_cs);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void BackdatedShowMark_KeepsNewerActiveViewing_SkipsEpisodeAiredAfterWatchDate()
    {
        var (showId, seasonId) = SeedShow("20261230");
        var airedLongAgo = SeedEpisode(seasonId, 1, "2020-01-01");
        // Aired after the backdated watch (2026-11-30) but before "today"
        // (2026-12-30): keying the aired cutoff on createdAt inserted it.
        SeedEpisode(seasonId, 2, "2026-12-15");
        Exec($"""
            INSERT INTO active_viewings (media_kind, episode_id, title_snapshot, path, started_at)
            VALUES ('EPISODE', {airedLongAgo}, 'Show', 'C:/ep.mkv', '{Now.AddDays(-1):o}');
            """);

        var repo = new PersonalLibraryRepository(_cs);
        var inserted = repo.AddShowWatchEvents(showId, Now.AddDays(-30), Now);

        Assert.Equal(1, inserted);
        Assert.Equal(1, ScalarLong("SELECT COUNT(*) FROM watch_events;"));
        // Started after the claimed watch: Continue Watching survives.
        Assert.Equal(1, ScalarLong("SELECT COUNT(*) FROM active_viewings;"));

        // A current mark inserts the remaining episode and clears the
        // active viewing that predates it.
        Assert.Equal(1, repo.AddShowWatchEvents(showId, Now, Now));
        Assert.Equal(2, ScalarLong("SELECT COUNT(*) FROM watch_events;"));
        Assert.Equal(0, ScalarLong("SELECT COUNT(*) FROM active_viewings;"));
    }

    [Fact]
    public void BackdatedEpisodeBatchMark_KeepsNewerActiveViewing()
    {
        var (_, seasonId) = SeedShow("20261231");
        var episodeId = SeedEpisode(seasonId, 1, "2020-01-01");
        Exec($"""
            INSERT INTO active_viewings (media_kind, episode_id, title_snapshot, path, started_at)
            VALUES ('EPISODE', {episodeId}, 'Show', 'C:/ep.mkv', '{Now.AddDays(-1):o}');
            """);

        var repo = new PersonalLibraryRepository(_cs);
        var inserted = repo.AddEpisodeWatchEventsIfUnwatched(
            new[] { episodeId }, Now.AddDays(-30), Now);

        Assert.Equal(new[] { episodeId }, inserted.ToArray());
        Assert.Equal(1, ScalarLong("SELECT COUNT(*) FROM active_viewings;"));
    }

    [Fact]
    public void ExplicitIdsBatchMark_SkipsEpisodesUnairedAtWatchDate()
    {
        var (_, seasonId) = SeedShow("20261232");
        var aired = SeedEpisode(seasonId, 1, "2020-01-01");
        // Aired after the backdated watch, before "today".
        var airedAfterWatch = SeedEpisode(seasonId, 2, "2026-12-15");
        var unaired = SeedEpisode(seasonId, 3, "2027-06-01");

        var repo = new PersonalLibraryRepository(_cs);
        var inserted = repo.AddEpisodeWatchEventsIfUnwatched(
            new[] { aired, airedAfterWatch, unaired }, Now.AddDays(-30), Now);
        Assert.Equal(new[] { aired }, inserted.ToArray());

        // At "today" the middle episode is eligible; the future one is not.
        inserted = repo.AddEpisodeWatchEventsIfUnwatched(
            new[] { airedAfterWatch, unaired }, Now, Now);
        Assert.Equal(new[] { airedAfterWatch }, inserted.ToArray());
        Assert.Equal(2, ScalarLong("SELECT COUNT(*) FROM watch_events;"));
    }

    [Fact]
    public void BackdatedSeasonMark_SkipsEpisodeAiredAfterWatchDate()
    {
        var (showId, seasonId) = SeedShow("20261233");
        SeedEpisode(seasonId, 1, "2020-01-01");
        SeedEpisode(seasonId, 2, "2026-12-15");

        var repo = new PersonalLibraryRepository(_cs);
        Assert.Equal(1, repo.AddSeasonWatchEvents(showId, 1, Now.AddDays(-30), Now));
        Assert.Equal(1, repo.AddSeasonWatchEvents(showId, 1, Now, Now));
    }

    // ---------- UI source pins (C-S1, M1, 28-S17, 27-24) ----------

    private static string UiSource(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "src", "TBDMovies.UI");
            if (Directory.Exists(candidate))
            {
                // Review S4: normalize CRLF so multiline pins hold on
                // Windows checkouts too.
                return File.ReadAllText(Path.Combine(candidate, Path.Combine(parts)))
                    .Replace("\r\n", "\n").Replace("\r", "\n");
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate src/TBDMovies.UI from the test output directory.");
    }

    private static string MethodBody(string source, string startMarker, string endMarker)
    {
        var start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Marker not found: {startMarker}");
        var end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(end > start, $"End marker not found after {startMarker}: {endMarker}");
        return source.Substring(start, end - start);
    }

    [Fact]
    public void ContextMenu_KnownMessages_UseShowErrorMessageAsync()
    {
        var menu = UiSource("Services", "MediaCardContextMenu.cs");

        // 4 known-message sites (2 playback, open-folder, duplicate list
        // name) plus the ShowErrorAsync(Exception) forwarder.
        Assert.Equal(5, menu.Split("await ShowErrorMessageAsync(owner,").Length - 1);
        Assert.Equal(2, menu.Split("LocalizationService.TextOrDefault(result.ErrorCode, \"PlaybackFailed\")").Length - 1);
        Assert.Contains("ShowErrorMessageAsync(owner, LocalizationService.Text(key))", menu, StringComparison.Ordinal);
        Assert.Contains("ShowErrorMessageAsync(owner, LocalizationService.Text(\"DuplicateListName\"))", menu, StringComparison.Ordinal);
        // No localized message is wrapped in an exception again (that
        // rendered as the generic unexpected error).
        Assert.DoesNotContain("new InvalidOperationException(LocalizationService.", menu, StringComparison.Ordinal);
        // The exception path still maps through MetadataErrorText.
        Assert.Contains("ShowErrorMessageAsync(owner, MetadataErrorText.For(error))", menu, StringComparison.Ordinal);
        Assert.Contains("Content = message,", menu, StringComparison.Ordinal);
    }

    [Fact]
    public void AddMedia_CorrectTv_RaisesCorrectionVisibilityAndFileName()
    {
        var models = UiSource("Models", "AddMediaModels.cs");
        var correctTv = MethodBody(models, "public void CorrectTv", "public bool CanSelect");

        Assert.Contains("nameof(CorrectionVisibility)", correctTv, StringComparison.Ordinal);
        Assert.Contains("nameof(FileName)", correctTv, StringComparison.Ordinal);
    }

    [Fact]
    public void LibraryBatchMarkWatched_PassesBatchNowToLocalWrites()
    {
        var page = UiSource("Views", "LibraryPage.xaml.cs");

        Assert.Contains("RecordShowWatch(item.Id, now)", page, StringComparison.Ordinal);
        Assert.Contains("RecordWatch(item.Id, now)", page, StringComparison.Ordinal);
        Assert.DoesNotContain("RecordShowWatch(item.Id)", page, StringComparison.Ordinal);
        Assert.DoesNotContain("RecordWatch(item.Id)", page, StringComparison.Ordinal);
    }

    [Fact]
    public void SettingsSaveTraktConfig_RestoresTypedClientIdOnNonSuccessExits()
    {
        var page = UiSource("Views", "SettingsPage.xaml.cs");
        var handler = MethodBody(page,
            "private async void TraktSaveConfigButton_Click",
            "private async void TraktEditConfigButton_Click");

        Assert.Contains("TraktClientIdBox.Password = typedClientId;", handler, StringComparison.Ordinal);
        // Validation, throwing confirm, cancelled confirm, missing-id,
        // cancelled save, failed save.
        Assert.Equal(6, handler.Split("RestoreTypedClientId();").Length - 1);
        // Review S3: a restore re-enters editing mode so the finally
        // RefreshTraktStatus() cannot clear the restored box again.
        Assert.Contains("_editingTraktConfig = true;", handler, StringComparison.Ordinal);
    }
}
