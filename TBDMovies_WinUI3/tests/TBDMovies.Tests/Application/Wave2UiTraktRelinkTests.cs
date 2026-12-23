using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.External;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Services;
using TBDMovies.Application.Trakt;
using TBDMovies.Domain.Library.Availability;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Shows;
using TBDMovies.Domain.Media;
using TBDMovies.FileSystem.Inspection;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using TBDMovies.Infrastructure.Trakt;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class Wave2UiTraktRelinkTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 18, 0, 0, TimeSpan.Zero);
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"tbdmovies_wave2_{Guid.NewGuid():N}.db");
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), $"tbdmovies_wave2_ws_{Guid.NewGuid():N}");
    private readonly string _connectionString;
    private readonly CatalogUnitOfWorkFactory _factory;

    public Wave2UiTraktRelinkTests()
    {
        _connectionString = $"Data Source={_dbPath}";
        new DatabaseMigrator(_connectionString).Migrate();
        using (var conn = new SqliteConnection(_connectionString))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA foreign_keys = ON;";
            cmd.ExecuteNonQuery();
        }
        _factory = new CatalogUnitOfWorkFactory(_connectionString);
        Directory.CreateDirectory(_workspace);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { if (File.Exists(_dbPath)) File.Delete(_dbPath); } catch { }
        try { if (Directory.Exists(_workspace)) Directory.Delete(_workspace, true); } catch { }
    }

    private static string UiRoot
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, "src", "TBDMovies.UI");
                if (Directory.Exists(candidate)) return candidate;
            }
            throw new DirectoryNotFoundException("Could not locate src/TBDMovies.UI.");
        }
    }

    // -------------------------------------------------------------------------
    // Bug 1: WrapPanel & AddMediaPage button layout / visibility invariants
    // -------------------------------------------------------------------------

    [Fact]
    public void WrapPanel_SkipsCollapsedChildrenWithoutZeroArrange_AndUsesDpiRoundingEpsilon()
    {
        var source = File.ReadAllText(Path.Combine(UiRoot, "Controls", "WrapPanel.cs"));

        Assert.DoesNotContain("child.Measure(new Size(0, 0));", source);
        Assert.DoesNotContain("child.Arrange(new Rect(0, 0, 0, 0));", source);
        Assert.Contains("currentX + desired.Width > finalSize.Width + 0.01", source);
        Assert.Contains("currentY + desired.Height > finalSize.Height + 0.01", source);
    }

    [Fact]
    public void AddMediaPage_Refresh_MutuallyExcludesRefreshInboundAndCancel_AndInvalidatesMeasure()
    {
        var source = File.ReadAllText(Path.Combine(UiRoot, "Views", "AddMediaPage.xaml.cs"));
        var refreshStart = source.IndexOf("private void Refresh()", StringComparison.Ordinal);
        Assert.True(refreshStart >= 0);
        var refreshEnd = source.IndexOf("private string CurrentPhaseStatus", refreshStart, StringComparison.Ordinal);
        Assert.True(refreshEnd > refreshStart);
        var refreshBody = source[refreshStart..refreshEnd];

        Assert.Contains("var showRefreshInbound = hasInboundConfig && !_isScanning && !_isAdding && _state == AddMediaScanState.Idle;", refreshBody);
        Assert.Contains("RefreshInboundButton.Visibility = showRefreshInbound ? Visibility.Visible : Visibility.Collapsed;", refreshBody);
        Assert.Contains("CancelButton.Visibility = _isAdding || (_state == AddMediaScanState.Results && !_isScanning)", refreshBody);
        Assert.Contains("SourceActions.InvalidateMeasure();", refreshBody);
    }

    // -------------------------------------------------------------------------
    // Bug 2: Trakt offline sync state reset, fail-fast socket errors, capsule UI
    // -------------------------------------------------------------------------

    [Fact]
    public async Task TraktSyncService_OfflineAbortAtStep1_RaisesSyncStateChanged_WithoutFiringSyncCompleted()
    {
        var auth = new ConnectedAuthStub("uuid-offline-test", "access-token");
        var dataClient = new FailingAccountDataClient(
            new TraktClientException(TraktFailureKind.Network, "Network unavailable.", "users/settings"));
        var cache = new TraktCacheRepository(_connectionString);
        var config = new TraktAuthConfig("client-id", "https://localhost");

        using var service = new TraktSyncService(auth, dataClient, cache, config);

        var progressReports = new List<TraktSyncProgress>();
        var syncCompletedCount = 0;
        var stateChangedCount = 0;
        TraktSyncState? stateObservedInHandler = null;

        service.SyncProgressChanged += (_, p) => progressReports.Add(p);
        service.SyncCompleted += (_, _) => syncCompletedCount++;
        service.SyncStateChanged += (_, _) =>
        {
            stateChangedCount++;
            stateObservedInHandler = service.GetSyncState();
        };

        var result = await service.SyncAsync();

        Assert.False(result.Success);
        Assert.Equal(TraktSyncFailureKind.NetworkError, result.FailureKind);
        Assert.Single(progressReports);
        Assert.Equal(1, progressReports[0].CurrentStep);
        Assert.Equal(8, progressReports[0].TotalSteps);

        // SyncCompleted semantics remain intact (not fired on abort with 0 completed resources)
        Assert.Equal(0, syncCompletedCount);

        // SyncStateChanged MUST fire so TraktSyncCapsule exits 1/8 immediately
        Assert.Equal(1, stateChangedCount);
        Assert.NotNull(stateObservedInHandler);
        Assert.False(stateObservedInHandler!.IsSyncing);
        Assert.Equal(TraktSyncFailureKind.NetworkError, stateObservedInHandler.LastFailureKind);
        Assert.False(string.IsNullOrWhiteSpace(stateObservedInHandler.LastSyncError));
    }

    [Theory]
    [InlineData(SocketError.HostNotFound)]
    [InlineData(SocketError.NetworkUnreachable)]
    [InlineData(SocketError.HostUnreachable)]
    [InlineData(SocketError.NetworkDown)]
    public async Task TraktDataClient_OfflineSocketException_FailsFastWithoutRetrying(SocketError errorCode)
    {
        var attempts = 0;
        var delays = new List<TimeSpan>();
        using var handler = new ThrowingHttpHandler(_ =>
        {
            attempts++;
            throw new HttpRequestException("Offline", new SocketException((int)errorCode));
        });
        using var http = new HttpClient(handler);
        using var client = new TraktDataClient(
            httpClient: http,
            delayAsync: (delay, _) => { delays.Add(delay); return Task.CompletedTask; });

        var ex = await Assert.ThrowsAsync<TraktClientException>(() =>
            client.GetAccountAsync("client-id", "access-token"));

        Assert.Equal(TraktFailureKind.Network, ex.FailureKind);
        Assert.Equal(1, attempts);
        Assert.Empty(delays);
    }

    [Fact]
    public async Task TraktDataClient_TransientNetworkException_StillRetriesUpToMaxRetries()
    {
        var attempts = 0;
        var delays = new List<TimeSpan>();
        using var handler = new ThrowingHttpHandler(_ =>
        {
            attempts++;
            throw new HttpRequestException("Transient reset", new SocketException((int)SocketError.ConnectionReset));
        });
        using var http = new HttpClient(handler);
        using var client = new TraktDataClient(
            httpClient: http,
            options: new TraktDataClientOptions { MaxRateLimitRetries = 2 },
            delayAsync: (delay, _) => { delays.Add(delay); return Task.CompletedTask; });

        var ex = await Assert.ThrowsAsync<TraktClientException>(() =>
            client.GetAccountAsync("client-id", "access-token"));

        Assert.Equal(TraktFailureKind.Network, ex.FailureKind);
        Assert.Equal(3, attempts);
        Assert.Equal(2, delays.Count);
    }

    [Fact]
    public void TraktSyncCapsule_And_AppServices_WireSyncStateChanged_AndSurfaceErrors()
    {
        var appServices = File.ReadAllText(Path.Combine(UiRoot, "Services", "AppServices.cs"));
        var capsule = File.ReadAllText(Path.Combine(UiRoot, "Controls", "TraktSyncCapsule.xaml.cs"));

        Assert.Contains("public static event EventHandler? TraktSyncStateChanged;", appServices);
        Assert.Contains("TraktSyncStateChanged?.Invoke(null, EventArgs.Empty);", appServices);

        Assert.Contains("AppServices.TraktSyncStateChanged += OnTraktSyncStateChanged;", capsule);
        Assert.Contains("AppServices.TraktSyncStateChanged -= OnTraktSyncStateChanged;", capsule);
        Assert.Contains("AppToastService.Show(", capsule);
        Assert.Contains("\"TraktSyncOfflineError\"", capsule);
        Assert.Contains("\"TraktSyncFailedToast\"", capsule);
        Assert.Contains("state.LastSyncError", capsule);
        Assert.Contains("SystemFillColorCautionBrush", capsule);
    }

    // -------------------------------------------------------------------------
    // Bug 3: RelinkValidationException, zero-size legacy records, owning titles
    // -------------------------------------------------------------------------

    [Fact]
    public void ReconciliationService_ZeroSizeLegacyMissingFile_CanBeRelinkedAndAdoptsActualSize()
    {
        var originalPath = Path.Combine(_workspace, "missing", "legacy_zero.mp4");
        var candidatePath = Path.Combine(_workspace, "restored_legacy.mp4");
        var payload = new byte[4096];
        File.WriteAllBytes(candidatePath, payload);

        int mediaFileId;
        using (var uow = _factory.Begin())
        {
            var movie = uow.Movies.Create(
                new MovieCatalogData(null, null, "Legacy Film", null, null, null,
                    ImmutableArray<string>.Empty, null, null, null, MetadataStatus.Pending),
                Now);
            var file = uow.MediaFiles.Add(
                new VerifiedMediaFileFacts(originalPath, 0, ".mp4", null, null, null, Now),
                movie.Id);
            uow.MediaFiles.MarkMissing(file.Id, Now);
            uow.Commit();
            mediaFileId = file.Id;
        }

        var inspector = new LocalFileAvailabilityInspector();
        using var verifyUow = _factory.Begin();
        var service = new ReconciliationService(verifyUow.MediaFiles, inspector, verifyUow.Movies, () => Now, _factory, verifyUow.TvEpisodes);

        var preview = service.PrepareMediaRelink(mediaFileId, candidatePath);
        Assert.Equal(Path.GetFullPath(candidatePath), preview.CandidatePath);

        var result = service.ConfirmMediaRelink(preview.PreviewId);
        verifyUow.Commit();

        Assert.Equal(Path.GetFullPath(candidatePath), result.MediaFile.CurrentPath);
        Assert.Equal(4096, result.MediaFile.FileSize);
        Assert.Equal(MediaFileStatus.Present, result.MediaFile.Status);
    }

    [Fact]
    public void ReconciliationService_AlreadyLinkedCandidateOwnedByMovie_ThrowsTypedExceptionWithOwningTitle()
    {
        var ownedPath = Path.Combine(_workspace, "Spirited Away.mp4");
        File.WriteAllBytes(ownedPath, new byte[2048]);
        var missingPath = Path.Combine(_workspace, "Downloads", "Spirited Away.mp4");

        int missingFileId;
        using (var uow = _factory.Begin())
        {
            var windRises = uow.Movies.Create(
                new MovieCatalogData(null, null, "The Wind Rises", null, null, null,
                    ImmutableArray<string>.Empty, null, null, null, MetadataStatus.Pending),
                Now);
            uow.MediaFiles.Add(
                new VerifiedMediaFileFacts(ownedPath, 2048, ".mp4", null, null, null, Now),
                windRises.Id);

            var spiritedAway = uow.Movies.Create(
                new MovieCatalogData(null, null, "Spirited Away", null, null, null,
                    ImmutableArray<string>.Empty, null, null, null, MetadataStatus.Pending),
                Now);
            var missingFile = uow.MediaFiles.Add(
                new VerifiedMediaFileFacts(missingPath, 2048, ".mp4", null, null, null, Now),
                spiritedAway.Id);
            uow.MediaFiles.MarkMissing(missingFile.Id, Now);
            uow.Commit();
            missingFileId = missingFile.Id;
        }

        var inspector = new LocalFileAvailabilityInspector();
        using var verifyUow = _factory.BeginReadOnly();
        var service = new ReconciliationService(verifyUow.MediaFiles, inspector, verifyUow.Movies, () => Now, _factory, verifyUow.TvEpisodes);

        var ex = Assert.Throws<RelinkValidationException>(() => service.PrepareMediaRelink(missingFileId, ownedPath));
        Assert.Equal(RelinkFailureKind.AlreadyLinked, ex.Kind);
        Assert.Equal("The Wind Rises", ex.OwningTitle);
    }

    [Fact]
    public void ReconciliationService_AlreadyLinkedCandidateOwnedByTvShow_ThrowsTypedExceptionWithShowTitle()
    {
        var ownedPath = Path.Combine(_workspace, "Show_S01E01.mkv");
        File.WriteAllBytes(ownedPath, new byte[2048]);
        var missingPath = Path.Combine(_workspace, "Other_S01E01.mkv");

        int missingFileId;
        using (var uow = _factory.Begin())
        {
            var show = uow.TvShows.Create(
                new TvShowCatalogData(null, null, "Breaking Bad"),
                Now);
            var season = uow.TvSeasons.Create(show.Id, 1, "Season 1", null, Now);
            var ep1 = uow.TvEpisodes.Create(season.Id, 1, "Pilot", null, 58, null, Now);
            var ep2 = uow.TvEpisodes.Create(season.Id, 2, "Cat's in the Bag", null, 48, null, Now);

            var ownedFile = uow.MediaFiles.Add(
                new VerifiedMediaFileFacts(ownedPath, 2048, ".mkv", null, null, null, Now));
            uow.TvEpisodes.LinkMediaFile(ep1.Id, ownedFile.Id, Now);

            var missingFile = uow.MediaFiles.Add(
                new VerifiedMediaFileFacts(missingPath, 2048, ".mkv", null, null, null, Now));
            uow.TvEpisodes.LinkMediaFile(ep2.Id, missingFile.Id, Now);
            uow.MediaFiles.MarkMissing(missingFile.Id, Now);
            uow.Commit();
            missingFileId = missingFile.Id;
        }

        var inspector = new LocalFileAvailabilityInspector();
        using var verifyUow = _factory.BeginReadOnly();
        var service = new ReconciliationService(verifyUow.MediaFiles, inspector, verifyUow.Movies, () => Now, _factory, verifyUow.TvEpisodes);

        var ex = Assert.Throws<RelinkValidationException>(() => service.PrepareMediaRelink(missingFileId, ownedPath));
        Assert.Equal(RelinkFailureKind.AlreadyLinked, ex.Kind);
        Assert.Equal("Breaking Bad", ex.OwningTitle);
    }

    [Fact]
    public void ReconciliationService_SizeMismatchAndInaccessible_ThrowTypedRelinkValidationExceptions()
    {
        var originalPath = Path.Combine(_workspace, "missing", "film.mkv");
        var wrongSizePath = Path.Combine(_workspace, "wrong_size.mkv");
        var nonexistentPath = Path.Combine(_workspace, "does_not_exist.mkv");
        File.WriteAllBytes(wrongSizePath, new byte[4096]);

        int mediaFileId;
        using (var uow = _factory.Begin())
        {
            var movie = uow.Movies.Create(
                new MovieCatalogData(null, null, "Exact Size Film", null, null, null,
                    ImmutableArray<string>.Empty, null, null, null, MetadataStatus.Pending),
                Now);
            var file = uow.MediaFiles.Add(
                new VerifiedMediaFileFacts(originalPath, 2048, ".mkv", null, null, null, Now),
                movie.Id);
            uow.MediaFiles.MarkMissing(file.Id, Now);
            uow.Commit();
            mediaFileId = file.Id;
        }

        var inspector = new LocalFileAvailabilityInspector();
        using var verifyUow = _factory.BeginReadOnly();
        var service = new ReconciliationService(verifyUow.MediaFiles, inspector, verifyUow.Movies, () => Now, _factory, verifyUow.TvEpisodes);

        var sizeEx = Assert.Throws<RelinkValidationException>(() => service.PrepareMediaRelink(mediaFileId, wrongSizePath));
        Assert.Equal(RelinkFailureKind.SizeMismatch, sizeEx.Kind);
        Assert.Equal(2048L, sizeEx.ExpectedSize);
        Assert.Equal(4096L, sizeEx.ActualSize);

        var missingEx = Assert.Throws<RelinkValidationException>(() => service.PrepareMediaRelink(mediaFileId, nonexistentPath));
        Assert.Equal(RelinkFailureKind.FileInaccessible, missingEx.Kind);
    }

    [Fact]
    public void ReconciliationService_LinkFileToMovie_LinksCloudOnlyMovie_AndRejectsAlreadyOwnedPath()
    {
        var candidatePath = Path.Combine(_workspace, "The.Island.2007.mkv");
        var ownedPath = Path.Combine(_workspace, "Other.Movie.mkv");
        File.WriteAllBytes(candidatePath, new byte[4096]);
        File.WriteAllBytes(ownedPath, new byte[2048]);

        int cloudMovieId;
        using (var uow = _factory.Begin())
        {
            var cloudMovie = uow.Movies.Create(
                new MovieCatalogData("TMDB", "58476", "The Island", null, 2007, null,
                    ImmutableArray<string>.Empty, null, null, null, MetadataStatus.Ready),
                Now);
            uow.Movies.SetCloudOnly(cloudMovie.Id, true);

            var ownedMovie = uow.Movies.Create(
                new MovieCatalogData("TMDB", "149870", "The Wind Rises", null, 2013, null,
                    ImmutableArray<string>.Empty, null, null, null, MetadataStatus.Ready),
                Now);
            uow.MediaFiles.Add(new VerifiedMediaFileFacts(ownedPath, 2048, ".mkv", null, null, null, Now), ownedMovie.Id);
            uow.Commit();
            cloudMovieId = cloudMovie.Id;
        }

        var inspector = new LocalFileAvailabilityInspector();
        using var verifyUow = _factory.BeginReadOnly();
        var service = new ReconciliationService(verifyUow.MediaFiles, inspector, verifyUow.Movies, () => Now, _factory, verifyUow.TvEpisodes);

        var ownedEx = Assert.Throws<RelinkValidationException>(() => service.LinkFileToMovie(cloudMovieId, ownedPath));
        Assert.Equal(RelinkFailureKind.AlreadyLinked, ownedEx.Kind);
        Assert.Equal("The Wind Rises", ownedEx.OwningTitle);

        var linked = service.LinkFileToMovie(cloudMovieId, candidatePath);
        Assert.Equal(cloudMovieId, linked.MovieId);
        Assert.Equal(4096L, linked.FileSize);
        Assert.Equal(MediaFileStatus.Present, linked.Status);

        using var checkUow = _factory.BeginReadOnly();
        Assert.Contains(checkUow.Movies.ListAll(), m => m.Id == cloudMovieId);
        Assert.Single(checkUow.MediaFiles.GetByMovieId(cloudMovieId));
    }

    [Fact]
    public void ReconciliationService_LinkFileToEpisode_LinksCloudOnlyEpisode_ClearsCloudOnly_AndRejectsAlreadyOwnedPath()
    {
        var candidatePath = Path.Combine(_workspace, "Severance.S01E01.mkv");
        var ownedPath = Path.Combine(_workspace, "Dark.S01E01.mkv");
        var nonexistentPath = Path.Combine(_workspace, "Missing.S01E01.mkv");
        File.WriteAllBytes(candidatePath, new byte[4096]);
        File.WriteAllBytes(ownedPath, new byte[2048]);

        int cloudShowId;
        int targetEpisodeId;
        int siblingEpisodeId;
        using (var uow = _factory.Begin())
        {
            var cloudShow = uow.TvShows.Create(
                new TvShowCatalogData("TMDB", "95396", "Severance"),
                Now);
            uow.TvShows.SetCloudOnly(cloudShow.Id, true);
            var cloudSeason = uow.TvSeasons.Create(cloudShow.Id, 1, "Season 1", null, Now);
            var ep1 = uow.TvEpisodes.Create(cloudSeason.Id, 1, "Good News About Hell", null, 57, null, Now);
            var ep2 = uow.TvEpisodes.Create(cloudSeason.Id, 2, "Half Loop", null, 55, null, Now);

            var ownedShow = uow.TvShows.Create(
                new TvShowCatalogData("TMDB", "70523", "Dark"),
                Now);
            var ownedSeason = uow.TvSeasons.Create(ownedShow.Id, 1, "Season 1", null, Now);
            var ownedEp = uow.TvEpisodes.Create(ownedSeason.Id, 1, "Secrets", null, 52, null, Now);
            var ownedFile = uow.MediaFiles.Add(new VerifiedMediaFileFacts(ownedPath, 2048, ".mkv", null, null, null, Now));
            uow.TvEpisodes.LinkMediaFile(ownedEp.Id, ownedFile.Id, Now);

            uow.Commit();
            cloudShowId = cloudShow.Id;
            targetEpisodeId = ep1.Id;
            siblingEpisodeId = ep2.Id;
        }

        // Before linking, the cloud-only show is excluded from local ListAll()
        using (var preCheckUow = _factory.BeginReadOnly())
        {
            Assert.DoesNotContain(preCheckUow.TvShows.ListAll(), s => s.Id == cloudShowId);
        }

        var inspector = new LocalFileAvailabilityInspector();
        using var verifyUow = _factory.BeginReadOnly();
        var service = new ReconciliationService(verifyUow.MediaFiles, inspector, verifyUow.Movies, () => Now, _factory, verifyUow.TvEpisodes);

        var ownedEx = Assert.Throws<RelinkValidationException>(() => service.LinkFileToEpisode(cloudShowId, targetEpisodeId, ownedPath));
        Assert.Equal(RelinkFailureKind.AlreadyLinked, ownedEx.Kind);
        Assert.Equal("Dark", ownedEx.OwningTitle);

        var missingEx = Assert.Throws<RelinkValidationException>(() => service.LinkFileToEpisode(cloudShowId, targetEpisodeId, nonexistentPath));
        Assert.Equal(RelinkFailureKind.FileInaccessible, missingEx.Kind);

        var linked = service.LinkFileToEpisode(cloudShowId, targetEpisodeId, candidatePath);
        Assert.Null(linked.MovieId);
        Assert.Equal(4096L, linked.FileSize);
        Assert.Equal(MediaFileStatus.Present, linked.Status);
        Assert.Equal(Path.GetFullPath(candidatePath), linked.CurrentPath);

        using var checkUow = _factory.BeginReadOnly();
        Assert.Contains(checkUow.TvShows.ListAll(), s => s.Id == cloudShowId);
        Assert.Single(checkUow.TvEpisodes.ListMediaFiles(targetEpisodeId));
        Assert.Empty(checkUow.TvEpisodes.ListMediaFiles(siblingEpisodeId));
    }

    [Fact]
    public void MovieAndTvDetailsPages_EnableDirectRelinkMode_ForCloudAndNoFileRecords()
    {
        var movieSource = File.ReadAllText(Path.Combine(UiRoot, "Views", "MovieDetailsPage.xaml.cs"));
        var movieStart = movieSource.IndexOf("private void UpdatePlayButtonVisuals(", StringComparison.Ordinal);
        Assert.True(movieStart >= 0);
        var movieEnd = movieSource.IndexOf("private async Task RelinkMovieFileAsync()", movieStart, StringComparison.Ordinal);
        Assert.True(movieEnd > movieStart);
        var movieBody = movieSource[movieStart..movieEnd];

        Assert.Contains("_isRelinkMode = isMissing && !_storageUnavailable && !_isOrganizing && _movie.Id > 0;", movieBody);
        Assert.DoesNotContain("(_movie.MediaFileId is not null || _movie.Files.Count > 0)", movieBody);

        var tvSource = File.ReadAllText(Path.Combine(UiRoot, "Views", "TVShowDetailsPage.xaml.cs"));
        var tvXaml = File.ReadAllText(Path.Combine(UiRoot, "Views", "TVShowDetailsPage.xaml"));
        Assert.Contains("x:Name=\"HeroRelinkNextButton\"", tvXaml);
        Assert.Contains("Style=\"{StaticResource TvDetailsAccentButtonStyle}\"", tvXaml);
        Assert.Contains("LocalizationService.Format(\"RelinkEpisodeFormat\", episodeCode)", tvSource);
        Assert.Contains("AppServices.Reconciliation.LinkFileToEpisode(", tvSource);
        Assert.Contains("HeroRelinkNextButton.Visibility = Visibility.Visible;", tvSource);
        Assert.Contains("ContinueWatchingCard.Visibility = _hasStartedWatchingShow && hasContent", tvSource);
    }

    [Fact]
    public void LocalizationService_HasEnAndArParity_ForWave2Keys_AndCheckLibraryCatchesRelinkValidationException()
    {
        var locSource = File.ReadAllText(Path.Combine(UiRoot, "Services", "LocalizationService.cs"));
        var keys = new[]
        {
            "RelinkEpisodeFormat",
            "RelinkAlreadyLinkedFormat",
            "RelinkSizeMismatchFormat",
            "RelinkInaccessibleHelp",
            "TraktSyncOfflineError",
        };

        foreach (var key in keys)
        {
            var matches = Regex.Matches(locSource, "\\[\"" + key + "\"\\] = \"((?:\\\\.|[^\"])*)\"");
            Assert.Equal(2, matches.Count);
            Assert.NotEqual(matches[0].Groups[1].Value, matches[1].Groups[1].Value);
            Assert.Matches("[\\u0600-\\u06ff]", matches[1].Groups[1].Value);
        }

        var checkLibrary = File.ReadAllText(Path.Combine(UiRoot, "Views", "CheckLibraryPage.xaml.cs"));
        Assert.Contains("catch (RelinkValidationException ex)", checkLibrary);
        Assert.Contains("RelinkAlreadyLinkedFormat", checkLibrary);
        Assert.Contains("RelinkSizeMismatchFormat", checkLibrary);
        Assert.Contains("RelinkInaccessibleHelp", checkLibrary);
    }

    // -------------------------------------------------------------------------
    // Test helpers
    // -------------------------------------------------------------------------

    private sealed class ConnectedAuthStub(string accountId, string accessToken) : ITraktAuthService
    {
        public TraktAuthState GetAuthState() =>
            new(TraktAuthConnectionStatus.Connected, IsConnected: true, RequiresReconnect: false, AccountId: accountId, ExpiresAt: Now.AddHours(2));

        public Task<TraktDeviceCode> BeginDeviceAuthAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<TraktAuthState> CompleteDeviceAuthAsync(TraktDeviceCode deviceCode, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<string> GetAccessTokenAsync(bool forceRefresh = false, string? rejectedAccessToken = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(accessToken);

        public Task RejectAccessTokenAsync(string rejectedAccessToken, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<bool> RecordVerifiedAccountAsync(string verifiedAccountId, string boundAccessToken, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task DisconnectAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class FailingAccountDataClient(Exception exception) : TraktDataClientStubBase
    {
        public override Task<JsonElement> GetAccountAsync(string clientId, string accessToken, CancellationToken cancellationToken = default) =>
            Task.FromException<JsonElement>(exception);
    }

    private sealed class ThrowingHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    private sealed class LocalFileAvailabilityInspector : IAvailabilityInspector
    {
        public AvailabilityInspection Inspect(string path)
        {
            if (!File.Exists(path))
            {
                return new AvailabilityInspection(path, AvailabilityInspectionStatus.Missing);
            }

            var info = new FileInfo(path);
            return new AvailabilityInspection(
                path,
                AvailabilityInspectionStatus.Present,
                Identity: new MediaFileIdentity(info.Length, 0, 0, 0, 0));
        }

        public bool IsStorageAvailable(string path) => true;
    }
}
