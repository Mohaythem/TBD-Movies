using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Dto;
using TBDMovies.Application.External;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Personal;
using TBDMovies.Domain.Library.Shows;
using TBDMovies.Domain.Metadata.Contracts;
using TBDMovies.FileSystem.Discovery;
using TBDMovies.FileSystem.Playback.Trackers;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using TBDMovies.Infrastructure.Trakt;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class Phase3CoreFlowsRegressionTests : IDisposable
{
    private readonly string _dbPath;
    private readonly string _connectionString;
    private readonly string _workspace;
    private readonly CatalogUnitOfWorkFactory _uowFactory;
    private readonly PersonalLibraryRepository _personalRepo;

    public Phase3CoreFlowsRegressionTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"tbdmovies_p3core_{Guid.NewGuid():N}.db");
        _connectionString = $"Data Source={_dbPath}";
        new DatabaseMigrator(_connectionString).Migrate();
        _uowFactory = new CatalogUnitOfWorkFactory(_connectionString);
        _personalRepo = new PersonalLibraryRepository(_connectionString);
        _workspace = Path.Combine(Path.GetTempPath(), $"tbdmovies_p3core_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workspace);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { if (File.Exists(_dbPath)) File.Delete(_dbPath); } catch { }
        try { if (Directory.Exists(_workspace)) Directory.Delete(_workspace, recursive: true); } catch { }
    }

    private SqliteConnection OpenFkConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    private static MovieCatalogData MovieData(string? provider, string? externalId, string title, int? year) =>
        new(
            provider: provider,
            externalId: externalId,
            title: title,
            originalTitle: null,
            year: year,
            overview: null,
            genres: System.Collections.Immutable.ImmutableArray<string>.Empty,
            runtimeMinutes: null,
            rating: null,
            posterReference: null,
            metadataStatus: provider is null ? MetadataStatus.Pending : MetadataStatus.Ready);

    // -------------------------------------------------------------------------
    // H8: AddToCustomListCore must purge duplicate cloud row BEFORE updating local tmdb_id
    // -------------------------------------------------------------------------

    [Fact]
    public void H8_AddMovieAndShowToCustomList_WhenLocalRowHasNullTmdbAndCloudDuplicateExists_PurgesCloudFirst()
    {
        var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        int movieAId, movieBId, showAId, showBId;

        using (var uow = _uowFactory.Begin())
        {
            movieAId = uow.Movies.Create(MovieData(null, null, "Unmatched Movie A", 2022), now).Id;
            movieBId = uow.Movies.Create(MovieData("tmdb", "9002", "Matched Movie B", 2023), now).Id;
            showAId = uow.TvShows.Create(new TvShowCatalogData(null, null, "Unmatched Show A", null, 2021), now).Id;
            showBId = uow.TvShows.Create(new TvShowCatalogData("tmdb", "9102", "Matched Show B", null, 2020), now).Id;
            uow.Commit();
        }

        var listId = _personalRepo.CreateCustomList("Phase3 H8 List", now);

        // Add unmatched local items (inserted with tmdb_id = NULL) and matched control items.
        _personalRepo.AddMovieToCustomList(listId, movieAId, now);
        _personalRepo.AddMovieToCustomList(listId, movieBId, now);
        _personalRepo.AddShowToCustomList(listId, showAId, now);
        _personalRepo.AddShowToCustomList(listId, showBId, now);

        // Add cloud rows for TMDB IDs that will later match Movie A and Show A.
        _personalRepo.AddCloudMediaToCustomList(listId, CustomListMediaKind.Movie, 9001, now, "Movie A Cloud", 2022);
        _personalRepo.AddCloudMediaToCustomList(listId, CustomListMediaKind.Show, 9101, now, "Show A Cloud", 2021);

        // Now match Movie A -> 9001 and Show A -> 9101.
        using (var uow = _uowFactory.Begin())
        {
            uow.Movies.UpdateMetadata(movieAId, MovieData("tmdb", "9001", "Matched Movie A", 2022), now);
            uow.TvShows.UpdateMetadata(showAId, new TvShowCatalogData("tmdb", "9101", "Matched Show A", null, 2021), now);
            uow.Commit();
        }

        // Re-adding local Movie A / Show A previously crashed with SQLITE_CONSTRAINT_UNIQUE
        // because fixLocal ran UPDATE tmdb_id BEFORE purgeCloud deleted the cloud duplicate.
        _personalRepo.AddMovieToCustomList(listId, movieAId, now.AddMinutes(1));
        _personalRepo.AddShowToCustomList(listId, showAId, now.AddMinutes(1));

        var items = _personalRepo.ListCustomListItems(listId);
        Assert.Equal(4, items.Count);
        Assert.Contains(items, i => i.Kind == CustomListMediaKind.Movie && i.Id == movieAId && i.TmdbId == 9001 && !i.IsCloudOnly);
        Assert.Contains(items, i => i.Kind == CustomListMediaKind.Movie && i.Id == movieBId && i.TmdbId == 9002 && !i.IsCloudOnly);
        Assert.Contains(items, i => i.Kind == CustomListMediaKind.Show && i.Id == showAId && i.TmdbId == 9101 && !i.IsCloudOnly);
        Assert.Contains(items, i => i.Kind == CustomListMediaKind.Show && i.Id == showBId && i.TmdbId == 9102 && !i.IsCloudOnly);
        Assert.DoesNotContain(items, i => i.IsCloudOnly);
    }

    // -------------------------------------------------------------------------
    // H9: AddCloudMediaToCustomList must not collide with ux_custom_list_members_movie/show
    // -------------------------------------------------------------------------

    [Fact]
    public void H9_AddCloudMediaToCustomList_WhenLocalRowHasNullTmdb_UpdatesLocalRowWithoutUniqueCollision()
    {
        var now = new DateTimeOffset(2026, 12, 20, 12, 30, 0, TimeSpan.Zero);
        int movieAId, movieBId, showAId, showBId;

        using (var uow = _uowFactory.Begin())
        {
            movieAId = uow.Movies.Create(MovieData(null, null, "Local Movie A", 2022), now).Id;
            movieBId = uow.Movies.Create(MovieData("tmdb", "8002", "Local Movie B", 2023), now).Id;
            showAId = uow.TvShows.Create(new TvShowCatalogData(null, null, "Local Show A", null, 2021), now).Id;
            showBId = uow.TvShows.Create(new TvShowCatalogData("tmdb", "8102", "Local Show B", null, 2020), now).Id;
            uow.Commit();
        }

        var listId = _personalRepo.CreateCustomList("Phase3 H9 List", now);
        _personalRepo.AddMovieToCustomList(listId, movieAId, now);
        _personalRepo.AddMovieToCustomList(listId, movieBId, now);
        _personalRepo.AddShowToCustomList(listId, showAId, now);
        _personalRepo.AddShowToCustomList(listId, showBId, now);

        // Also seed a duplicate cloud row for Show A (Case B: both local tmdb_id=NULL and cloud row exist)
        // while leaving Movie A with only the local tmdb_id=NULL row (Case A).
        using (var conn = OpenFkConnection())
        {
            using var insertCloudShow = conn.CreateCommand();
            insertCloudShow.CommandText = """
                INSERT INTO custom_list_members (list_id, media_kind, tmdb_id, movie_id, show_id, cloud_title, cloud_year, added_at)
                VALUES ($list, 'SHOW', 8101, NULL, NULL, 'Old Cloud Show A', 2021, $now);
                """;
            insertCloudShow.Parameters.AddWithValue("$list", listId);
            insertCloudShow.Parameters.AddWithValue("$now", now.ToString("O"));
            insertCloudShow.ExecuteNonQuery();
        }

        // Match Movie A -> 8001 and Show A -> 8101 in catalog tables.
        using (var uow = _uowFactory.Begin())
        {
            uow.Movies.UpdateMetadata(movieAId, MovieData("tmdb", "8001", "Local Movie A", 2022), now);
            uow.TvShows.UpdateMetadata(showAId, new TvShowCatalogData("tmdb", "8101", "Local Show A", null, 2021), now);
            uow.Commit();
        }

        // Previously collided with ux_custom_list_members_movie / ux_custom_list_members_show.
        _personalRepo.AddCloudMediaToCustomList(listId, CustomListMediaKind.Movie, 8001, now.AddMinutes(1), "Cloud Title A", 2022);
        _personalRepo.AddCloudMediaToCustomList(listId, CustomListMediaKind.Show, 8101, now.AddMinutes(1), "Cloud Show A", 2021);

        var items = _personalRepo.ListCustomListItems(listId);
        Assert.Equal(4, items.Count);
        Assert.Contains(items, i => i.Kind == CustomListMediaKind.Movie && i.Id == movieAId && i.TmdbId == 8001 && !i.IsCloudOnly);
        Assert.Contains(items, i => i.Kind == CustomListMediaKind.Movie && i.Id == movieBId && i.TmdbId == 8002 && !i.IsCloudOnly);
        Assert.Contains(items, i => i.Kind == CustomListMediaKind.Show && i.Id == showAId && i.TmdbId == 8101 && !i.IsCloudOnly);
        Assert.Contains(items, i => i.Kind == CustomListMediaKind.Show && i.Id == showBId && i.TmdbId == 8102 && !i.IsCloudOnly);
        Assert.DoesNotContain(items, i => i.IsCloudOnly);
    }

    // -------------------------------------------------------------------------
    // H14: SendRatingMutationAsync explicit kind matching + null/incomplete guards
    // -------------------------------------------------------------------------

    [Fact]
    public async Task H14_SendRatingMutationAsync_RejectsNullInvalidAndIncompleteKinds_WithoutSendingHttpRequest()
    {
        var handler = new RecordingHttpHandler();
        using var http = new HttpClient(handler);
        using var client = new TraktDataClient(http);
        var ratedAt = new DateTimeOffset(2026, 12, 20, 13, 0, 0, TimeSpan.Zero);

        var nullKind = await client.SetRatingAsync(null!, 100, null, null, 8, ratedAt, "tok");
        var emptyKind = await client.SetRatingAsync("   ", 100, null, null, 8, ratedAt, "tok");
        var unknownKind = await client.SetRatingAsync("anime", 100, null, null, 8, ratedAt, "tok");
        var incompleteEpisodeNoSeason = await client.SetRatingAsync("episode", 100, null, 2, 8, ratedAt, "tok");
        var incompleteEpisodeNoEp = await client.SetRatingAsync("episode", 100, 1, null, 8, ratedAt, "tok");
        var invalidEpisodeZero = await client.SetRatingAsync("episode", 100, 1, 0, 8, ratedAt, "tok");
        var incompleteSeason = await client.SetRatingAsync("season", 100, null, null, 8, ratedAt, "tok");
        var negativeSeason = await client.SetRatingAsync("season", 100, -1, null, 8, ratedAt, "tok");
        var removeUnknown = await client.RemoveRatingAsync("bogus", 100, null, null, "tok");

        Assert.All(
            new[] { nullKind, emptyKind, unknownKind, incompleteEpisodeNoSeason, incompleteEpisodeNoEp, invalidEpisodeZero, incompleteSeason, negativeSeason, removeUnknown },
            result =>
            {
                Assert.False(result.Success);
                Assert.False(string.IsNullOrWhiteSpace(result.Error));
            });

        // Crucially, NONE of the invalid/incomplete calls may fall through to the movie endpoint.
        Assert.Empty(handler.Bodies);
    }

    [Fact]
    public async Task H14_SendRatingMutationAsync_SendsDistinctPayloadsForMovieShowSeasonAndEpisode()
    {
        var handler = new RecordingHttpHandler();
        using var http = new HttpClient(handler);
        using var client = new TraktDataClient(http);
        var ratedAt = new DateTimeOffset(2026, 12, 20, 13, 0, 0, TimeSpan.Zero);

        var movieRes = await client.SetRatingAsync("movie", 501, null, null, 9, ratedAt, "tok");
        var showRes = await client.SetRatingAsync("show", 502, null, null, 8, ratedAt, "tok");
        var seasonRes = await client.SetRatingAsync("season", 503, 0, null, 7, ratedAt, "tok");
        var episodeRes = await client.SetRatingAsync("episode", 504, 2, 5, 10, ratedAt, "tok");

        Assert.True(movieRes.Success);
        Assert.True(showRes.Success);
        Assert.True(seasonRes.Success);
        Assert.True(episodeRes.Success);
        Assert.Equal(4, handler.Bodies.Count);

        using (var doc = JsonDocument.Parse(handler.Bodies[0]))
        {
            Assert.True(doc.RootElement.TryGetProperty("movies", out var movies));
            Assert.Equal(501, movies[0].GetProperty("ids").GetProperty("tmdb").GetInt32());
            Assert.Equal(9, movies[0].GetProperty("rating").GetInt32());
            Assert.False(doc.RootElement.TryGetProperty("shows", out _));
        }

        using (var doc = JsonDocument.Parse(handler.Bodies[1]))
        {
            Assert.True(doc.RootElement.TryGetProperty("shows", out var shows));
            Assert.Equal(502, shows[0].GetProperty("ids").GetProperty("tmdb").GetInt32());
            Assert.Equal(8, shows[0].GetProperty("rating").GetInt32());
            Assert.False(doc.RootElement.TryGetProperty("movies", out _));
        }

        using (var doc = JsonDocument.Parse(handler.Bodies[2]))
        {
            var season = doc.RootElement.GetProperty("shows")[0].GetProperty("seasons")[0];
            Assert.Equal(503, doc.RootElement.GetProperty("shows")[0].GetProperty("ids").GetProperty("tmdb").GetInt32());
            Assert.Equal(0, season.GetProperty("number").GetInt32());
            Assert.Equal(7, season.GetProperty("rating").GetInt32());
            Assert.False(season.TryGetProperty("episodes", out _));
        }

        using (var doc = JsonDocument.Parse(handler.Bodies[3]))
        {
            var season = doc.RootElement.GetProperty("shows")[0].GetProperty("seasons")[0];
            var ep = season.GetProperty("episodes")[0];
            Assert.Equal(504, doc.RootElement.GetProperty("shows")[0].GetProperty("ids").GetProperty("tmdb").GetInt32());
            Assert.Equal(2, season.GetProperty("number").GetInt32());
            Assert.Equal(5, ep.GetProperty("number").GetInt32());
            Assert.Equal(10, ep.GetProperty("rating").GetInt32());
        }
    }

    // -------------------------------------------------------------------------
    // H15: RegisterEpisodeImport reuses existing cloud-only show, rejects existing local show
    // -------------------------------------------------------------------------

    [Fact]
    public void H15_RegisterEpisodeImport_ReusesCloudOnlyProviderOwner_AndRejectsLocalProviderOwner()
    {
        var now = new DateTimeOffset(2026, 12, 20, 14, 0, 0, TimeSpan.Zero);
        int cloudShowId, localShowId;

        using (var uow = _uowFactory.Begin())
        {
            var cloudShow = uow.TvShows.Create(
                new TvShowCatalogData(provider: "tmdb", externalId: "7701", title: "Canonical Cloud Show"),
                now);
            uow.TvShows.SetCloudOnly(cloudShow.Id, true);
            cloudShowId = cloudShow.Id;

            var localShow = uow.TvShows.Create(
                new TvShowCatalogData(provider: "tmdb", externalId: "7702", title: "Canonical Local Show"),
                now);
            localShowId = localShow.Id;
            uow.Commit();
        }

        var import = new ImportService(_uowFactory, new NoProvider());

        // 1. Episode with different local alias targeting the cloud-only show's TMDB candidate:
        // must reuse cloudShowId and promote it out of cloud-only.
        var cloudEpPath = WriteMediaFile("Alt.Cloud.Alias.S01E01.1080p.mkv");
        var cloudDiscovered = new MediaDiscoveryService()
            .Discover(_workspace, recursive: false)
            .Single(item => string.Equals(item.Path, cloudEpPath, StringComparison.OrdinalIgnoreCase));
        var cloudCandidate = new TvCandidate(
            Provider: "tmdb",
            ExternalId: "7701",
            Title: "Canonical Cloud Show",
            OriginalTitle: null,
            FirstAirYear: 2024,
            Overview: null,
            Rating: null,
            PosterReference: null);

        var cloudResult = import.RegisterEpisodeImport(new ConfirmEpisodeImportCommand(
            cloudEpPath,
            cloudDiscovered.FileSize ?? 0,
            cloudDiscovered.ParsedMedia!,
            now,
            SelectedCandidate: cloudCandidate));

        Assert.Equal(cloudShowId, cloudResult.Show.Id);
        using (var uow = _uowFactory.Begin())
        {
            var allLocalShows = uow.TvShows.ListAll();
            Assert.Contains(allLocalShows, s => s.Id == cloudShowId);
            Assert.Contains(allLocalShows, s => s.Id == localShowId);
        }

        // 2. Episode with different local alias targeting an existing LOCAL show's TMDB candidate:
        // must still throw rather than silently merging into another local series.
        var localEpPath = WriteMediaFile("Different.Local.Name.S01E01.1080p.mkv");
        var localDiscovered = new MediaDiscoveryService()
            .Discover(_workspace, recursive: false)
            .Single(item => string.Equals(item.Path, localEpPath, StringComparison.OrdinalIgnoreCase));
        var localCandidate = new TvCandidate(
            Provider: "tmdb",
            ExternalId: "7702",
            Title: "Canonical Local Show",
            OriginalTitle: null,
            FirstAirYear: 2024,
            Overview: null,
            Rating: null,
            PosterReference: null);

        var ex = Assert.Throws<InvalidOperationException>(() => import.RegisterEpisodeImport(new ConfirmEpisodeImportCommand(
            localEpPath,
            localDiscovered.FileSize ?? 0,
            localDiscovered.ParsedMedia!,
            now,
            SelectedCandidate: localCandidate)));

        Assert.Contains("belongs to another series", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    // -------------------------------------------------------------------------
    // H25 & H26: MpvPipeTimelineTracker no BOM, LF newline, request_id matching, reset on timeout
    // -------------------------------------------------------------------------

    [Fact]
    public async Task H25_H26_MpvPipeTimelineTracker_WritesUtf8NoBomWithLf_AndMatchesRequestIdAcrossEventsAndStaleReplies()
    {
        var receivedRawLines = new List<byte[]>();
        var receivedRequestIds = new List<int>();
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var (clientStream, serverStream) = DuplexChannelStream.CreatePair();

        var serverTask = Task.Run(async () =>
        {
            await using var server = serverStream;
            using var writer = new StreamWriter(server, utf8NoBom, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };

            for (var step = 0; step < 3; step++)
            {
                var lineBytes = await ReadRawLineAsync(server, serverCts.Token);
                receivedRawLines.Add(lineBytes);

                var json = utf8NoBom.GetString(lineBytes).TrimEnd('\n');
                using var doc = JsonDocument.Parse(json);
                var reqId = doc.RootElement.GetProperty("request_id").GetInt32();
                var prop = doc.RootElement.GetProperty("command")[1].GetString();
                receivedRequestIds.Add(reqId);

                if (prop == "time-pos")
                {
                    // Inject an unsolicited event and a stale/mismatched response before the real reply.
                    await writer.WriteLineAsync("{\"event\":\"property-change\",\"name\":\"volume\"}");
                    await writer.WriteLineAsync("{\"data\":9999.0,\"request_id\":999,\"error\":\"success\"}");
                    await writer.WriteLineAsync($"{{\"data\":42.5,\"request_id\":{reqId},\"error\":\"success\"}}");
                }
                else if (prop == "pause")
                {
                    await writer.WriteLineAsync("{\"data\":false,\"request_id\":998,\"error\":\"success\"}");
                    await writer.WriteLineAsync($"{{\"data\":true,\"request_id\":{reqId},\"error\":\"success\"}}");
                }
                else if (prop == "duration")
                {
                    await writer.WriteLineAsync($"{{\"data\":1200.0,\"request_id\":{reqId},\"error\":\"success\"}}");
                }
            }
        }, serverCts.Token);

        await using var tracker = new MpvPipeTimelineTracker(_ => Task.FromResult<Stream>(clientStream));
        var snapshot = await tracker.PollAsync(serverCts.Token);
        await serverTask;

        Assert.NotNull(snapshot);
        Assert.Equal(42.5, snapshot!.PositionSeconds);
        Assert.True(snapshot.IsPaused);
        Assert.Equal(1200.0, snapshot.DurationSeconds);

        // H25: No UTF-8 BOM (0xEF 0xBB 0xBF) on first command, and LF-only (no CR) on every command.
        Assert.Equal(3, receivedRawLines.Count);
        Assert.Equal((byte)'{', receivedRawLines[0][0]);
        foreach (var raw in receivedRawLines)
        {
            Assert.Equal((byte)'\n', raw[^1]);
            Assert.DoesNotContain((byte)'\r', raw);
        }

        // H26: Monotonically increasing request_id across queries.
        Assert.Equal(new[] { 1, 2, 3 }, receivedRequestIds);
    }

    [Fact]
    public async Task H26_MpvPipeTimelineTracker_ResetsPipeOnTimeoutAndRecoversOnNextPoll()
    {
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var connectCount = 0;

        var (client1, server1) = DuplexChannelStream.CreatePair();
        var (client2, server2) = DuplexChannelStream.CreatePair();

        await using var tracker = new MpvPipeTimelineTracker(_ =>
        {
            var attempt = Interlocked.Increment(ref connectCount);
            return Task.FromResult<Stream>(attempt == 1 ? client1 : client2);
        });

        // Poll 1: server1 intentionally does not reply; short cancellation token triggers timeout/catch.
        using (var shortPollCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150)))
        {
            var timedOut = await tracker.PollAsync(shortPollCts.Token);
            Assert.Null(timedOut);
        }

        // Verify first connection was disposed/reset on failure.
        Assert.True(client1.WasDisposed);
        await server1.DisposeAsync();

        // Poll 2: tracker reconnects cleanly via connectAsync (server2) and succeeds.
        var server2Task = Task.Run(async () =>
        {
            await using var s2 = server2;
            using var writer = new StreamWriter(s2, utf8NoBom, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };

            for (var step = 0; step < 3; step++)
            {
                var lineBytes = await ReadRawLineAsync(s2, testCts.Token);
                using var doc = JsonDocument.Parse(utf8NoBom.GetString(lineBytes).TrimEnd('\n'));
                var reqId = doc.RootElement.GetProperty("request_id").GetInt32();
                var prop = doc.RootElement.GetProperty("command")[1].GetString();

                var reply = prop switch
                {
                    "time-pos" => $"{{\"data\":88.0,\"request_id\":{reqId},\"error\":\"success\"}}",
                    "pause" => $"{{\"data\":false,\"request_id\":{reqId},\"error\":\"success\"}}",
                    _ => $"{{\"data\":600.0,\"request_id\":{reqId},\"error\":\"success\"}}"
                };
                await writer.WriteLineAsync(reply);
            }
        }, testCts.Token);

        var recovered = await tracker.PollAsync(testCts.Token);
        await server2Task;

        Assert.Equal(2, connectCount);
        Assert.NotNull(recovered);
        Assert.Equal(88.0, recovered!.PositionSeconds);
        Assert.False(recovered.IsPaused);
        Assert.Equal(600.0, recovered.DurationSeconds);
    }

    private sealed class DuplexChannelStream : Stream
    {
        private readonly ChannelReader<byte[]> _inbound;
        private readonly ChannelWriter<byte[]> _outbound;
        private byte[]? _currentChunk;
        private int _chunkOffset;
        public bool WasDisposed { get; private set; }

        private DuplexChannelStream(ChannelReader<byte[]> inbound, ChannelWriter<byte[]> outbound)
        {
            _inbound = inbound;
            _outbound = outbound;
        }

        public static (DuplexChannelStream Client, DuplexChannelStream Server) CreatePair()
        {
            var c2s = Channel.CreateUnbounded<byte[]>();
            var s2c = Channel.CreateUnbounded<byte[]>();
            return (new DuplexChannelStream(s2c.Reader, c2s.Writer), new DuplexChannelStream(c2s.Reader, s2c.Writer));
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (_currentChunk is null || _chunkOffset >= _currentChunk.Length)
            {
                if (!await _inbound.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                    return 0;
                if (_inbound.TryRead(out var next) && next.Length > 0)
                {
                    _currentChunk = next;
                    _chunkOffset = 0;
                }
            }

            var toCopy = Math.Min(buffer.Length, _currentChunk.Length - _chunkOffset);
            _currentChunk.AsSpan(_chunkOffset, toCopy).CopyTo(buffer.Span);
            _chunkOffset += toCopy;
            return toCopy;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count <= 0) return;
            var copy = new byte[count];
            Buffer.BlockCopy(buffer, offset, copy, 0, count);
            _outbound.TryWrite(copy);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!buffer.IsEmpty) _outbound.TryWrite(buffer.ToArray());
            return ValueTask.CompletedTask;
        }

        protected override void Dispose(bool disposing)
        {
            WasDisposed = true;
            _outbound.TryComplete();
            base.Dispose(disposing);
        }
    }

    private static async Task<byte[]> ReadRawLineAsync(Stream stream, CancellationToken ct)
    {
        var bytes = new List<byte>(128);
        var buf = new byte[1];
        while (true)
        {
            var read = await stream.ReadAsync(buf.AsMemory(0, 1), ct);
            if (read == 0) break;
            bytes.Add(buf[0]);
            if (buf[0] == (byte)'\n') break;
        }
        return bytes.ToArray();
    }

    private string WriteMediaFile(string fileName)
    {
        var path = Path.Combine(_workspace, fileName);
        File.WriteAllBytes(path, new byte[2048]);
        return path;
    }

    private sealed class RecordingHttpHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Bodies.Add(body);

            return new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent(
                    "{\"added\":{\"movies\":1,\"shows\":1,\"seasons\":1,\"episodes\":1}}",
                    Encoding.UTF8,
                    "application/json")
            };
        }
    }

    private sealed class NoProvider : IMetadataProvider
    {
        public string ProviderName => "none";
        public IReadOnlyList<MovieCandidate> Search(MovieSearchQuery query) => Array.Empty<MovieCandidate>();
        public MovieMetadata? GetMovie(string externalId) => null;
    }
}
