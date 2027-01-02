using System.Collections.Immutable;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Contracts;
using TBDMovies.Application.Dto;
using TBDMovies.Application.External;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Shows;
using TBDMovies.Domain.Media.Discovery;
using TBDMovies.Domain.Media.Parser;
using TBDMovies.FileSystem.Inspection;
using TBDMovies.FileSystem.Playback.Trackers;
using TBDMovies.Infrastructure.Metadata.Cache;
using TBDMovies.Infrastructure.Persistence;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using TBDMovies.UI.Services;
using Xunit;

namespace TBDMovies.Tests.Infrastructure;

/// <summary>
/// Audit 2026-12-31 F3 (backend): 27-14 polymorphic orphan sweep, 28-S7
/// inbound ignored-paths fail-closed + B-M3 ScanCompleted on error, D-M2
/// poster cache size cap, D-M3 bounded player-tracker reads, B-S2
/// HasSavedProgress non-finite duration, A-M3 NetworkReadGuard probe
/// stamp, C-S3 PostHandoffRequestLifetime throwing cancel callback.
/// (B-M5 diagnostics-only change has no unit seam; covered by inspection.)
/// </summary>
public sealed class Audit20261231BackendTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"tbdmovies_f3_20261231_{Guid.NewGuid():N}");
    private readonly string _cs;

    public Audit20261231BackendTests()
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

    private void Exec(string sql)
    {
        using var connection = SqliteConnections.Open(_cs);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private long ScalarLong(string sql)
    {
        using var connection = SqliteConnections.Open(_cs);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    // ------------------------------------------------------------ 27-14

    [Fact]
    public void Migrate_SweepsPolymorphicOrphans_KeepsLiveRows_Idempotent()
    {
        int movieId, showId, seasonId, episodeId;
        using (var connection = SqliteConnections.Open(_cs))
        {
            movieId = new MovieRepository(connection).Create(new MovieCatalogData(
                provider: "tmdb", externalId: "f3-live", title: "Live", originalTitle: null, year: 2026,
                overview: null, genres: ImmutableArray<string>.Empty, runtimeMinutes: 100, rating: null,
                posterReference: null, metadataStatus: MetadataStatus.Ready), Now).Id;
            showId = new TvShowRepository(connection).Create(
                new TvShowCatalogData("tmdb", "f3-show", "Show"), Now).Id;
            seasonId = new TvSeasonRepository(connection).Create(showId, 1, "S1", null, Now).Id;
            episodeId = new TvEpisodeRepository(connection).Create(
                seasonId, 1, "E1", null, null, null, Now).Id;
        }

        // Live rows for every kind/type, plus orphans whose parents are gone
        // (ids far beyond any live row, as left by a pre-cleanup delete).
        Exec($"""
            INSERT INTO personal_ratings(media_kind, media_id, rating, rated_at, updated_at) VALUES
                ('MOVIE', {movieId}, 9, '2026-12-31', '2026-12-31'),
                ('SHOW', {showId}, 8, '2026-12-31', '2026-12-31'),
                ('EPISODE', {episodeId}, 7, '2026-12-31', '2026-12-31'),
                ('MOVIE', 900001, 9, '2026-12-31', '2026-12-31'),
                ('SHOW', 900002, 8, '2026-12-31', '2026-12-31'),
                ('EPISODE', 900003, 7, '2026-12-31', '2026-12-31');
            INSERT INTO localized_metadata(entity_type, entity_id, lang, title) VALUES
                ('movie', {movieId}, 'ar', 'Live Movie'),
                ('show', {showId}, 'ar', 'Live Show'),
                ('season', {seasonId}, 'ar', 'Live Season'),
                ('episode', {episodeId}, 'ar', 'Live Episode'),
                ('movie', 900001, 'ar', 'Orphan Movie'),
                ('show', 900002, 'ar', 'Orphan Show'),
                ('season', 900004, 'ar', 'Orphan Season'),
                ('episode', 900003, 'ar', 'Orphan Episode');
            """);

        // Already at latest version: the fast path must still sweep.
        new DatabaseMigrator(_cs).Migrate();

        Assert.Equal(3, ScalarLong("SELECT COUNT(*) FROM personal_ratings;"));
        Assert.Equal(4, ScalarLong("SELECT COUNT(*) FROM localized_metadata;"));
        Assert.Equal(0, ScalarLong("SELECT COUNT(*) FROM personal_ratings WHERE media_id >= 900000;"));
        Assert.Equal(0, ScalarLong("SELECT COUNT(*) FROM localized_metadata WHERE entity_id >= 900000;"));
        Assert.Equal(1, ScalarLong($"SELECT COUNT(*) FROM personal_ratings WHERE media_kind = 'MOVIE' AND media_id = {movieId};"));
        Assert.Equal(1, ScalarLong($"SELECT COUNT(*) FROM localized_metadata WHERE entity_type = 'season' AND entity_id = {seasonId};"));

        // Idempotent: a second run changes nothing.
        new DatabaseMigrator(_cs).Migrate();
        Assert.Equal(3, ScalarLong("SELECT COUNT(*) FROM personal_ratings;"));
        Assert.Equal(4, ScalarLong("SELECT COUNT(*) FROM localized_metadata;"));
    }

    // ------------------------------------------------------ 28-S7 / B-M3

    [Fact]
    public async Task InboundScan_IgnoredPathsReadThrows_AbortsFailClosed_AndRaisesScanCompleted()
    {
        var folder = Path.Combine(_dir, "inbound");
        Directory.CreateDirectory(folder);
        var itemPath = Path.Combine(folder, "Excluded.Movie.2024.mkv");
        var fake = new FakeImportUiActions([MakeMovieItem(itemPath)]);

        using var service = new InboundMonitorService(
            fake,
            isIncomplete: _ => false,
            getIgnoredPaths: () => throw new IOException("settings store unavailable"));
        var events = new List<InboundScanResult>();
        service.ScanCompleted += (_, result) => events.Add(result);
        service.Configure(folder, enabled: true, triggerInitialScan: false);

        var result = await service.TriggerScanAsync();

        Assert.False(result.Scanned);
        Assert.NotNull(result.ErrorMessage);
        Assert.Empty(fake.ImportedPaths);
        // B-M3: the error result reaches subscribers (Home's error summary).
        var raised = Assert.Single(events);
        Assert.NotNull(raised.ErrorMessage);
    }

    [Fact]
    public async Task InboundScan_PrepareThrows_RaisesScanCompletedWithError()
    {
        var folder = Path.Combine(_dir, "inbound2");
        Directory.CreateDirectory(folder);
        var fake = new FakeImportUiActions([]) { ThrowOnPrepare = true };

        using var service = new InboundMonitorService(
            fake,
            isIncomplete: _ => false,
            getIgnoredPaths: () => new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        var events = new List<InboundScanResult>();
        service.ScanCompleted += (_, result) => events.Add(result);
        service.Configure(folder, enabled: true, triggerInitialScan: false);

        var result = await service.TriggerScanAsync();

        Assert.NotNull(result.ErrorMessage);
        Assert.NotNull(Assert.Single(events).ErrorMessage);
    }

    private static DiscoveredMedia MakeMovieItem(string path) =>
        new(
            path,
            1024,
            new ParsedMedia(Path.GetFileName(path), MediaType.Movie, "Excluded Movie", 2024, null, null, null, ".mkv"),
            DiscoveryClassification.MovieCandidate,
            null);

    private sealed class FakeImportUiActions(IReadOnlyList<DiscoveredMedia> items) : IImportUiActions
    {
        public List<string> ImportedPaths { get; } = [];
        public bool ThrowOnPrepare { get; init; }

        public bool IsMediaFileRegistered(string filePath) => false;

        public ImportReviewSession PrepareImportReview(
            string rootPath,
            bool recursive,
            Action<ImportReviewProgress>? progress = null,
            Func<bool>? isCancelled = null)
            => ThrowOnPrepare
                ? throw new IOException("discovery failed")
                : new ImportReviewSession(items);

        public Task<ImportMetadataPreview> PreviewMetadataAsync(DiscoveredMedia item, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ImportMetadataPreview> RetryMetadataAsync(DiscoveredMedia item, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ImportBatchResult> ImportSelectedAsync(
            IReadOnlyList<ImportSelection> selections,
            CancellationToken cancellationToken = default,
            Action<ImportProgress>? progress = null)
        {
            ImportedPaths.AddRange(selections.Select(s => s.Item.Path));
            return Task.FromResult(new ImportBatchResult([]));
        }

        public MovieFileIngestionResult ConfirmMovieImport(ConfirmMovieImportCommand command) => throw new NotSupportedException();
        public MovieFileIngestionResult RegisterMovieImport(ConfirmMovieImportCommand command) => throw new NotSupportedException();
        public MovieFileIngestionResult EnrichMovieImport(ConfirmMovieImportCommand command, MovieFileIngestionResult registration) => throw new NotSupportedException();
        public Task<ManualMovieSearchResult> ManualMovieSearchAsync(string title, string? year = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public EpisodeFileIngestionResult RegisterEpisodeImport(ConfirmEpisodeImportCommand command) => throw new NotSupportedException();
    }

    // ------------------------------------------------------------- D-M2

    [Fact]
    public async Task PosterCache_OversizedCachedFile_IsPrunedNotRead_SmallPosterStillLoads()
    {
        var cacheDir = Path.Combine(_dir, "posters");
        Directory.CreateDirectory(cacheDir);
        using var cache = new DiskPosterCache(
            cacheDir,
            new HttpClient(new NotFoundHandler()),
            maxPosterSizeBytes: 1024);

        // Plant an oversized "poster" at the legacy cache name (JPEG magic
        // header, 4 KiB body > 1 KiB cap) and a valid small one.
        var oversizedPath = Path.Combine(cacheDir, "tmdb_big.jpg");
        File.WriteAllBytes(oversizedPath, JpegBytes(4096));
        var smallPath = Path.Combine(cacheDir, "tmdb_small.jpg");
        File.WriteAllBytes(smallPath, JpegBytes(512));

        // Not reported as cached, and pruned so re-download can happen.
        Assert.Null(cache.GetCachedPosterPath("TMDB", "/big.jpg"));
        Assert.False(File.Exists(oversizedPath));

        // Neither load path reads it into memory (download 404s → null).
        Assert.Null(cache.LoadPoster(new PosterRequest("TMDB", "/big.jpg")));
        Assert.Null(await cache.LoadPosterAsync(new PosterRequest("TMDB", "/big.jpg")));

        // A within-cap cached poster still loads through both paths.
        var sync = cache.LoadPoster(new PosterRequest("TMDB", "/small.jpg"));
        Assert.NotNull(sync);
        Assert.Equal(512, sync!.Content.Length);
        var asyncLoaded = await cache.LoadPosterAsync(new PosterRequest("TMDB", "/small.jpg"));
        Assert.NotNull(asyncLoaded);
        Assert.Equal(512, asyncLoaded!.Content.Length);
    }

    [Fact]
    public void PosterCache_WarmPathIndex_SkipsOversizedFiles_IndexesWithinCap()
    {
        var cacheDir = Path.Combine(_dir, "posters_warm");
        Directory.CreateDirectory(cacheDir);
        using var cache = new DiskPosterCache(
            cacheDir,
            new HttpClient(new NotFoundHandler()),
            maxPosterSizeBytes: 1024);

        // Review 2026-12-31: warming must not index an over-cap file —
        // the in-memory lookup is returned unchecked to UI cards.
        File.WriteAllBytes(Path.Combine(cacheDir, "tmdb_big.jpg"), JpegBytes(4096));
        var smallPath = Path.Combine(cacheDir, "tmdb_small.jpg");
        File.WriteAllBytes(smallPath, JpegBytes(512));
        var exactPath = Path.Combine(cacheDir, "tmdb_exact.jpg");
        File.WriteAllBytes(exactPath, JpegBytes(1024));

        var warmed = cache.WarmPathIndex();

        Assert.Equal(2, warmed);
        Assert.Null(cache.TryGetCachedPosterPathInMemory("TMDB", "/big.jpg"));
        Assert.Equal(Path.GetFullPath(smallPath), cache.TryGetCachedPosterPathInMemory("TMDB", "/small.jpg"));
        // Exactly at the cap is still usable (cap is a strict > check).
        Assert.Equal(Path.GetFullPath(exactPath), cache.TryGetCachedPosterPathInMemory("TMDB", "/exact.jpg"));
    }

    private static byte[] JpegBytes(int length)
    {
        var bytes = new byte[length];
        bytes[0] = 0xFF;
        bytes[1] = 0xD8;
        return bytes;
    }

    private sealed class NotFoundHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    // ------------------------------------------------------------- D-M3

    [Fact]
    public async Task TrackerBoundedReads_OversizedBody_ReturnsNull_SmallBodyReads()
    {
        var oversized = new byte[MpcWebTimelineTracker.MaxResponseBytes + 1];
        Assert.Null(await MpcWebTimelineTracker.ReadBoundedStringAsync(
            new ByteArrayContent(oversized), CancellationToken.None));
        Assert.Null(await VlcHttpTimelineTracker.ReadBoundedStringAsync(
            new ByteArrayContent(oversized), CancellationToken.None));

        // No Content-Length (non-seekable stream): the streaming cap applies.
        Assert.Null(await MpcWebTimelineTracker.ReadBoundedStringAsync(
            new StreamContent(new NonSeekableStream(oversized)), CancellationToken.None));
        Assert.Null(await VlcHttpTimelineTracker.ReadBoundedStringAsync(
            new StreamContent(new NonSeekableStream(oversized)), CancellationToken.None));

        Assert.Equal("ok", await MpcWebTimelineTracker.ReadBoundedStringAsync(
            new ByteArrayContent(Encoding.UTF8.GetBytes("ok")), CancellationToken.None));
        Assert.Equal("ok", await VlcHttpTimelineTracker.ReadBoundedStringAsync(
            new ByteArrayContent(Encoding.UTF8.GetBytes("ok")), CancellationToken.None));
    }

    [Fact]
    public async Task MpvTracker_OversizedLine_ResetsConnection_AndRecoversOnNextPoll()
    {
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var connectCount = 0;
        var (client1, server1) = DuplexStream.CreatePair();
        var (client2, server2) = DuplexStream.CreatePair();

        await using var tracker = new MpvPipeTimelineTracker(_ =>
        {
            var attempt = Interlocked.Increment(ref connectCount);
            return Task.FromResult<Stream>(attempt == 1 ? client1 : client2);
        });

        // Poll 1: peer answers with one endless line past the cap.
        var server1Task = Task.Run(async () =>
        {
            await using var server = server1;
            using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
            _ = await reader.ReadLineAsync(testCts.Token);
            var huge = new string('x', MpvPipeTimelineTracker.MaxLineChars + 4096) + "\n";
            var bytes = Encoding.UTF8.GetBytes(huge);
            await server.WriteAsync(bytes, testCts.Token);
            await server.FlushAsync(testCts.Token);
        }, testCts.Token);

        Assert.Null(await tracker.PollAsync(testCts.Token));
        await server1Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(client1.WasDisposed);

        // Poll 2: fresh connection, well-behaved replies.
        var server2Task = Task.Run(async () =>
        {
            await using var server = server2;
            using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
            using var writer = new StreamWriter(server, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
            for (var step = 0; step < 3; step++)
            {
                var line = await reader.ReadLineAsync(testCts.Token);
                Assert.NotNull(line);
                using var doc = JsonDocument.Parse(line!);
                var requestId = doc.RootElement.GetProperty("request_id").GetInt32();
                var property = doc.RootElement.GetProperty("command")[1].GetString();
                var reply = property switch
                {
                    "time-pos" => $"{{\"data\":42.5,\"request_id\":{requestId},\"error\":\"success\"}}",
                    "pause" => $"{{\"data\":true,\"request_id\":{requestId},\"error\":\"success\"}}",
                    _ => $"{{\"data\":600.0,\"request_id\":{requestId},\"error\":\"success\"}}",
                };
                await writer.WriteLineAsync(reply);
            }
        }, testCts.Token);

        var snapshot = await tracker.PollAsync(testCts.Token);
        await server2Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(snapshot);
        Assert.Equal(42.5, snapshot!.PositionSeconds);
        Assert.True(snapshot.IsPaused);
        Assert.Equal(600.0, snapshot.DurationSeconds);
        Assert.Equal(2, connectCount);
    }

    /// <summary>Read-only non-seekable stream so StreamContent sends no Content-Length.</summary>
    private sealed class NonSeekableStream(byte[] data) : Stream
    {
        private readonly MemoryStream _inner = new(data);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => _inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Minimal in-memory duplex stream pair for the mpv IPC tests.</summary>
    private sealed class DuplexStream : Stream
    {
        private readonly ChannelReader<byte[]> _incoming;
        private readonly ChannelWriter<byte[]> _outgoing;
        private byte[] _current = [];
        private int _currentPos;
        private bool _disposed;

        private DuplexStream(ChannelReader<byte[]> incoming, ChannelWriter<byte[]> outgoing)
        {
            _incoming = incoming;
            _outgoing = outgoing;
        }

        public bool WasDisposed => _disposed;

        public static (DuplexStream Client, DuplexStream Server) CreatePair()
        {
            var clientToServer = Channel.CreateUnbounded<byte[]>();
            var serverToClient = Channel.CreateUnbounded<byte[]>();
            return (
                new DuplexStream(serverToClient.Reader, clientToServer.Writer),
                new DuplexStream(clientToServer.Reader, serverToClient.Writer));
        }

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (_currentPos >= _current.Length)
            {
                if (!await _incoming.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    return 0;
                }

                if (!_incoming.TryRead(out var chunk))
                {
                    continue;
                }

                _current = chunk;
                _currentPos = 0;
            }

            var count = Math.Min(buffer.Length, _current.Length - _currentPos);
            _current.AsMemory(_currentPos, count).CopyTo(buffer);
            _currentPos += count;
            return count;
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await _outgoing.WriteAsync(buffer.ToArray(), cancellationToken).ConfigureAwait(false);
        }

        public override void Write(byte[] buffer, int offset, int count)
            => _outgoing.TryWrite(buffer.AsSpan(offset, count).ToArray());

        public override int Read(byte[] buffer, int offset, int count)
            => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            _disposed = true;
            _outgoing.TryComplete();
            base.Dispose(disposing);
        }
    }

    // ------------------------------------------------------------- B-S2

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void HasSavedProgress_NonFiniteDuration_IsNotProgress(double duration)
    {
        var item = new CommandPaletteContinueItem(
            1, null, null, "Movie", 2026, null, null, null,
            @"D:\Movies\Film.mkv", 600, duration, Now);

        Assert.False(CommandPaletteCommands.HasSavedProgress(item));
    }

    [Fact]
    public void HasSavedProgress_UnknownDuration_StillCounts()
    {
        var item = new CommandPaletteContinueItem(
            1, null, null, "Movie", 2026, null, null, null,
            @"D:\Movies\Film.mkv", 600, null, Now);

        Assert.True(CommandPaletteCommands.HasSavedProgress(item));
    }

    // ------------------------------------------------------------- A-M3

    [Fact]
    public void NetworkReadGuard_ProbeThatNeverGetsSlot_StampsProbe_SoNextCallFailsFast()
    {
        using var release = new ManualResetEventSlim(false);
        using var hungReadDone = new ManualResetEventSlim(false);
        // Review 2026-12-31: margins widened for loaded Windows CI —
        // 250 ms timeout (probe interval max(4 x timeout, 250 ms) =
        // 1000 ms), sleep well past the interval, and the fail-fast
        // bound at half the queue timeout a buggy unstamped probe
        // would block for.
        var guard = new NetworkReadGuard(TimeSpan.FromMilliseconds(250), maxConcurrencyPerShare: 1);
        var started = 0;

        try
        {
            // First read hangs past its deadline and holds the only slot.
            var first = guard.Execute(
                @"\\server\share\movie.mkv",
                () =>
                {
                    Interlocked.Increment(ref started);
                    release.Wait();
                    hungReadDone.Set();
                    return true;
                },
                () => false);
            Assert.False(first);
            Assert.Equal(1, started);

            // Wait out the probe interval (1000 ms), then the next
            // caller becomes the probe — but the slot is still held by
            // the hung read, so it queues for the full timeout and
            // gives up without ever running.
            Thread.Sleep(1800);
            var probe = guard.Execute(
                @"\\server\share\other.mkv",
                () => { Interlocked.Increment(ref started); return true; },
                () => false);
            Assert.False(probe);
            Assert.Equal(1, started);

            // A-M3: that slot-starved probe stamped LastProbeTimestamp,
            // so the following caller fails fast instead of also
            // blocking ~250 ms in the queue.
            var stopwatch = Stopwatch.StartNew();
            var third = guard.Execute(
                @"\\server\share\third.mkv",
                () => { Interlocked.Increment(ref started); return true; },
                () => false);
            stopwatch.Stop();

            Assert.False(third);
            Assert.Equal(1, started);
            Assert.True(
                stopwatch.Elapsed < TimeSpan.FromMilliseconds(125),
                $"third call blocked {stopwatch.ElapsedMilliseconds} ms instead of failing fast");
        }
        finally
        {
            // Always free the hung read, even when an assert above
            // fails, so it cannot leak a thread-pool thread into later
            // tests; wait for it to observe the release before the
            // events are disposed.
            release.Set();
            hungReadDone.Wait(TimeSpan.FromSeconds(5));
        }
    }

    // ------------------------------------------------------------- C-S3

    [Fact]
    public void PostHandoff_ThrowingCancelCallback_DoesNotOrphanNewRequest()
    {
        using var lifetime = new PostHandoffRequestLifetime();
        var first = lifetime.Begin();
        using var registration = first.Token.Register(
            () => throw new InvalidOperationException("callback bug"));

        // Begin cancels the previous request; the throwing callback must
        // not escape and orphan the new request.
        var second = lifetime.Begin();
        Assert.False(first.IsCurrent);
        Assert.True(second.IsCurrent);

        using var secondRegistration = second.Token.Register(
            () => throw new InvalidOperationException("callback bug 2"));
        lifetime.Cancel();
        Assert.False(second.IsCurrent);
    }

    [Fact]
    public void PostHandoff_ThrowingCancelCallback_DisposeStillCleansUp()
    {
        var lifetime = new PostHandoffRequestLifetime();
        var request = lifetime.Begin();
        using var registration = request.Token.Register(
            () => throw new InvalidOperationException("callback bug"));

        lifetime.Dispose();
        Assert.False(request.IsCurrent);
        Assert.Throws<ObjectDisposedException>(() => lifetime.Begin());
    }
}
