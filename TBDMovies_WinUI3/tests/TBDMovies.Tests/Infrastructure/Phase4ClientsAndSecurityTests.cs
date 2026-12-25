using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Subtitles;
using TBDMovies.Application.Trakt;
using TBDMovies.Domain.Metadata.Contracts;
using TBDMovies.Infrastructure.Metadata.Cache;
using TBDMovies.Infrastructure.Metadata.Tmdb;
using TBDMovies.Infrastructure.Persistence;
using TBDMovies.Infrastructure.Security;
using TBDMovies.Infrastructure.Subtitles;
using TBDMovies.Infrastructure.Trakt;
using Xunit;

namespace TBDMovies.Tests.Infrastructure;

public sealed class Phase4ClientsAndSecurityTests : IDisposable
{
    private readonly string _tempRoot;

    public Phase4ClientsAndSecurityTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"tbdmovies_phase4_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public void WindowsCredentialVault_ReadAndZeroNativeBlob_CapsZeroingAtMaxBlobBytes()
    {
        const int guardBytes = 64;
        const byte sentinel = 0xAB;
        int totalAllocated = WindowsCredentialVault.MaxBlobBytes + guardBytes;
        IntPtr buffer = Marshal.AllocHGlobal(totalAllocated);

        try
        {
            var initial = new byte[totalAllocated];
            Array.Fill(initial, sentinel);
            Marshal.Copy(initial, 0, buffer, totalAllocated);

            Assert.Throws<InvalidOperationException>(() =>
                WindowsCredentialVault.ReadAndZeroNativeBlob(buffer, (uint)totalAllocated));

            var after = new byte[totalAllocated];
            Marshal.Copy(buffer, after, 0, totalAllocated);

            for (int i = 0; i < WindowsCredentialVault.MaxBlobBytes; i++)
            {
                Assert.Equal(0, after[i]);
            }

            for (int i = WindowsCredentialVault.MaxBlobBytes; i < totalAllocated; i++)
            {
                Assert.Equal(sentinel, after[i]);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [Fact]
    public void H10_DatabaseSafetyBackup_PruneOldBackups_PreservesFreshScrubTempAndDeletesStaleScrubTemp()
    {
        var dbDir = Path.Combine(_tempRoot, "h10_db");
        Directory.CreateDirectory(dbDir);
        var dbPath = Path.Combine(dbDir, "library.db");
        var connStr = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString();

        using (var conn = new SqliteConnection(connStr))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA user_version = 33; CREATE TABLE items (id INTEGER PRIMARY KEY);";
            cmd.ExecuteNonQuery();
            SqliteConnection.ClearPool(conn);
        }

        var backupDir = DatabaseSafetyBackup.BackupDirectoryFor(connStr);
        Directory.CreateDirectory(backupDir);

        var freshScrubTmp = Path.Combine(backupDir, "library.20261220T120000000Z.manual.db.active.scrub.tmp");
        var freshScrubWal = freshScrubTmp + "-wal";
        var staleScrubTmp = Path.Combine(backupDir, "library.20261220T110000000Z.manual.db.stale.scrub.tmp");

        File.WriteAllText(freshScrubTmp, "active-scrub");
        File.WriteAllText(freshScrubWal, "active-scrub-wal");
        File.WriteAllText(staleScrubTmp, "stale-scrub");

        var staleTime = DateTime.UtcNow.AddMinutes(-15);
        File.SetLastWriteTimeUtc(staleScrubTmp, staleTime);

        var createdBackup = DatabaseSafetyBackup.CreateVerifiedBackup(connStr, label: "auto", pruneOldBackups: true);

        Assert.True(File.Exists(createdBackup));
        Assert.True(File.Exists(freshScrubTmp), "Fresh active *.scrub.tmp must not be deleted by retention pruning.");
        Assert.True(File.Exists(freshScrubWal), "Fresh active *.scrub.tmp-wal must not be deleted by retention pruning.");
        Assert.False(File.Exists(staleScrubTmp), "Stale *.scrub.tmp older than 10 minutes must be cleaned up.");
    }

    [Fact]
    public async Task H11_DiskPosterCache_CallerACancel_DoesNotCancelCallerBSharedDownload()
    {
        var cacheDir = Path.Combine(_tempRoot, "h11_caller_a");
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int requestCount = 0;

        var handler = new DelegateHttpMessageHandler(async (_, ct) =>
        {
            Interlocked.Increment(ref requestCount);
            requestStarted.TrySetResult();
            await releaseResponse.Task.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(CreateValidJpegBytes())
            };
        });

        using var httpClient = new HttpClient(handler);
        using var cache = new DiskPosterCache(cacheDir, httpClient);
        using var ctsA = new CancellationTokenSource();
        using var ctsB = new CancellationTokenSource();

        var taskA = cache.EnsurePosterCachedAsync("TMDB", "/shared_poster.jpg", ctsA.Token);
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var taskB = cache.EnsurePosterCachedAsync("TMDB", "/shared_poster.jpg", ctsB.Token);

        ctsA.Cancel();
        var resultA = await taskA.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(resultA);

        releaseResponse.TrySetResult();
        var resultB = await taskB.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(resultB);
        Assert.True(File.Exists(resultB));
        Assert.Equal(1, requestCount);
    }

    [Fact]
    public async Task H11_DiskPosterCache_CallerBCancel_RespectsCallerBTokenWithoutCancellingCallerA()
    {
        var cacheDir = Path.Combine(_tempRoot, "h11_caller_b");
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int requestCount = 0;

        var handler = new DelegateHttpMessageHandler(async (_, ct) =>
        {
            Interlocked.Increment(ref requestCount);
            requestStarted.TrySetResult();
            await releaseResponse.Task.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(CreateValidJpegBytes())
            };
        });

        using var httpClient = new HttpClient(handler);
        using var cache = new DiskPosterCache(cacheDir, httpClient);
        using var ctsA = new CancellationTokenSource();
        using var ctsB = new CancellationTokenSource();

        var taskA = cache.EnsurePosterCachedAsync("TMDB", "/shared_poster_b.jpg", ctsA.Token);
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var taskB = cache.EnsurePosterCachedAsync("TMDB", "/shared_poster_b.jpg", ctsB.Token);

        ctsB.Cancel();
        var resultB = await taskB.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(resultB);

        Assert.False(taskA.IsCompleted, "Caller A should still be awaiting the in-flight download.");
        releaseResponse.TrySetResult();

        var resultA = await taskA.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(resultA);
        Assert.True(File.Exists(resultA));
        Assert.Equal(1, requestCount);
    }

    [Fact]
    public async Task H12_DiskPosterCache_StalledBodyRead_TimesOutCleanlyAndCleansTempFiles()
    {
        var cacheDir = Path.Combine(_tempRoot, "h12_poster_timeout");
        var handler = new DelegateHttpMessageHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new StallingStream())
            };
            return Task.FromResult(response);
        });

        using var httpClient = new HttpClient(handler);
        using var cache = new DiskPosterCache(cacheDir, httpClient);
        httpClient.Timeout = TimeSpan.FromMilliseconds(120);

        var result = await cache.EnsurePosterCachedAsync("TMDB", "/stalled.jpg").WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(result);
        Assert.Empty(Directory.GetFiles(cacheDir));
    }

    [Fact]
    public async Task H12_SubDlClient_StalledBodyRead_ThrowsSubtitleTimeout()
    {
        var handler = new DelegateHttpMessageHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new StallingStream())
            };
            return Task.FromResult(response);
        });

        using var httpClient = new HttpClient(handler);
        using var client = new SubDlClient(() => "test-api-key", httpClient);
        httpClient.Timeout = TimeSpan.FromMilliseconds(120);

        var searchEx = await Assert.ThrowsAsync<SubtitleServiceException>(() =>
            client.SearchAsync("tt0133093", "movie").WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(SubtitleFailureKind.Timeout, searchEx.Kind);

        var downloadEx = await Assert.ThrowsAsync<SubtitleServiceException>(() =>
            client.DownloadArchiveAsync("https://dl.subdl.com/subtitle/123.zip").WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(SubtitleFailureKind.Timeout, downloadEx.Kind);
    }

    [Fact]
    public async Task H12_TraktDataClient_StalledBodyAndTransportErrors_MapToTraktNetworkFailure()
    {
        var stallHandler = new DelegateHttpMessageHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new StallingStream())
            };
            return Task.FromResult(response);
        });

        using var stallHttpClient = new HttpClient(stallHandler) { Timeout = TimeSpan.FromMilliseconds(120) };
        using var stallClient = new TraktDataClient(
            stallHttpClient,
            options: new TraktDataClientOptions { MaxRateLimitRetries = 0 });

        var timeoutEx = await Assert.ThrowsAsync<TraktClientException>(() =>
            stallClient.GetAccountAsync("client-id", "token").WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(TraktFailureKind.Network, timeoutEx.FailureKind);

        var ioHandler = new DelegateHttpMessageHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new ThrowingStream(new IOException("Connection reset")))
            };
            return Task.FromResult(response);
        });

        using var ioHttpClient = new HttpClient(ioHandler);
        using var ioClient = new TraktDataClient(
            ioHttpClient,
            options: new TraktDataClientOptions { MaxRateLimitRetries = 0 });

        var ioEx = await Assert.ThrowsAsync<TraktClientException>(() =>
            ioClient.GetAccountAsync("client-id", "token"));
        Assert.Equal(TraktFailureKind.Network, ioEx.FailureKind);
        Assert.IsType<IOException>(ioEx.InnerException);
    }

    [Fact]
    public async Task H13_TmdbClient_NullAndMistypedJsonFields_DoNotThrowInvalidOperationException()
    {
        var handler = new DelegateHttpMessageHandler((req, _) =>
        {
            var path = req.RequestUri?.AbsolutePath ?? string.Empty;
            string json = path switch
            {
                "/3/movie/155" => """
                {
                    "id": 155,
                    "title": "The Dark Knight",
                    "original_title": 123,
                    "release_date": null,
                    "overview": "Batman raises the stakes.",
                    "genres": [null, "bad", { "name": 42 }, { "name": "Action" }],
                    "runtime": "152",
                    "vote_average": null,
                    "poster_path": null,
                    "backdrop_path": 999,
                    "tagline": null,
                    "belongs_to_collection": { "id": null, "name": 123 },
                    "translations": { "translations": [null, { "iso_639_1": "en", "data": null }] }
                }
                """,
                "/3/search/movie" => """
                {
                    "results": [
                        null,
                        { "id": 155, "title": "The Dark Knight", "vote_average": null, "popularity": "high", "release_date": 2008 }
                    ]
                }
                """,
                "/3/collection/263" => """
                {
                    "name": "Dark Knight Collection",
                    "poster_path": null,
                    "parts": [
                        null,
                        { "id": "bad", "title": "Invalid" },
                        { "id": 155, "title": "The Dark Knight", "vote_average": null, "release_date": "2008-07-18" }
                    ]
                }
                """,
                "/3/tv/1396" => """
                {
                    "id": 1396,
                    "name": "Breaking Bad",
                    "vote_average": "nine",
                    "genres": [null, { "name": "Drama" }],
                    "seasons": [null, { "season_number": null, "name": "Season 1", "id": 1 }]
                }
                """,
                "/3/tv/1396/season/1" => """
                {
                    "id": 3572,
                    "season_number": 1,
                    "name": "Season 1",
                    "episodes": [
                        null,
                        { "id": 62085, "episode_number": 1, "name": "Pilot", "vote_average": null, "runtime": "58" }
                    ]
                }
                """,
                _ => """{"results":[]}"""
            };

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        });

        using var httpClient = new HttpClient(handler);
        using var client = new TmdbClient(() => "valid-token", httpClient);

        var movie = await client.GetMovieAsync("155");
        Assert.NotNull(movie);
        Assert.Equal("The Dark Knight", movie!.Title);
        Assert.Null(movie.Rating);
        Assert.Null(movie.RuntimeMinutes);
        Assert.Null(movie.CollectionId);
        Assert.Equal(["Action"], movie.Genres.ToArray());

        var search = await client.SearchMoviesAsync(new MovieSearchQuery("Dark Knight"));
        Assert.Single(search);
        Assert.Equal("The Dark Knight", search[0].Title);
        Assert.Null(search[0].Rating);
        Assert.Null(search[0].Popularity);

        var collection = await client.GetMovieCollectionAsync(263);
        Assert.NotNull(collection);
        Assert.Single(collection!.Parts);
        Assert.Null(collection.Parts[0].Rating);

        var show = await client.GetTvShowAsync("1396");
        Assert.NotNull(show);
        Assert.Null(show!.Rating);
        Assert.Equal(["Drama"], show.Genres.ToArray());
        Assert.Single(show.Seasons);

        var season = await client.GetTvSeasonAsync("1396", 1);
        Assert.NotNull(season);
        Assert.Single(season!.Episodes);
        Assert.Null(season.Episodes[0].Rating);
        Assert.Null(season.Episodes[0].RuntimeMinutes);
    }

    [Fact]
    public async Task H13_TraktDataClient_NullAndMistypedJsonFields_HandledCleanly()
    {
        var responses = new Queue<string>(new[]
        {
            """{"user": null}""",
            """{"user": {"ids": {"uuid": 12345}}}""",
            """{"added": {"movies": null, "shows": "1", "episodes": 2}, "deleted": null, "existing": [], "not_found": "none"}"""
        });

        var handler = new DelegateHttpMessageHandler((_, _) =>
        {
            var payload = responses.Dequeue();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            });
        });

        using var httpClient = new HttpClient(handler);
        using var client = new TraktDataClient(
            httpClient,
            options: new TraktDataClientOptions { MaxRateLimitRetries = 0 });

        var ex1 = await Assert.ThrowsAsync<TraktClientException>(() => client.GetAccountAsync("cid", "tok"));
        Assert.Equal(TraktFailureKind.InvalidResponse, ex1.FailureKind);

        var ex2 = await Assert.ThrowsAsync<TraktClientException>(() => client.GetAccountAsync("cid", "tok"));
        Assert.Equal(TraktFailureKind.InvalidResponse, ex2.FailureKind);

        // Mistyped counts ("movies":null, "shows":"1", "deleted":null,
        // "existing":[]) are no longer silently skipped: the write accounts
        // for nothing recognizable and must report failure so the pending
        // action is kept instead of dropped as success.
        var favResult = await client.AddFavoriteAsync(155, TraktMediaKind.Movie, "tok", "cid");
        Assert.False(favResult.Success);
        Assert.Equal(0, favResult.AddedOrRemovedCount);
    }

    [Fact]
    public void C3_TmdbClient_SyncBridges_DoNotDeadlockUnderSingleThreadedSynchronizationContext()
    {
        var handler = new DelegateHttpMessageHandler(async (req, _) =>
        {
            await Task.Delay(20);
            var path = req.RequestUri?.AbsolutePath ?? string.Empty;
            var json = path.Contains("/search/movie", StringComparison.Ordinal)
                ? """{"results":[{"id":155,"title":"The Dark Knight","vote_average":8.5}]}"""
                : """{"id":155,"title":"The Dark Knight","vote_average":8.5}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        using var httpClient = new HttpClient(handler);
        using var client = new TmdbClient(() => "valid-token", httpClient);

        Exception? captured = null;
        IReadOnlyList<MovieCandidate>? searchResult = null;
        MovieMetadata? movieResult = null;

        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DeadlockingSynchronizationContext());
            try
            {
                searchResult = client.Search(new MovieSearchQuery("The Dark Knight"));
                movieResult = client.GetMovie("155");
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });
        thread.Start();

        Assert.True(thread.Join(TimeSpan.FromSeconds(5)), "Sync TmdbClient bridges deadlocked under a SynchronizationContext.");
        Assert.Null(captured);
        Assert.NotNull(searchResult);
        Assert.Single(searchResult!);
        Assert.NotNull(movieResult);
        Assert.Equal("The Dark Knight", movieResult!.Title);
    }

    private static byte[] CreateValidJpegBytes()
    {
        var bytes = new byte[150];
        bytes[0] = 0xFF;
        bytes[1] = 0xD8;
        bytes[2] = 0xFF;
        bytes[3] = 0xE0;
        return bytes;
    }

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    private sealed class StallingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ThrowingStream(Exception exception) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException<int>(exception);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => Task.FromException<int>(exception);

        public override int Read(byte[] buffer, int offset, int count) => throw exception;
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class DeadlockingSynchronizationContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            // Intentionally never invokes the callback, simulating a blocked UI thread
            // whose SynchronizationContext cannot pump while blocked in GetResult().
        }
    }
}
