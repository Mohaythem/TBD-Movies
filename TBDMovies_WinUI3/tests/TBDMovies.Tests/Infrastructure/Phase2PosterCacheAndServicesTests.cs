using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using TBDMovies.Infrastructure.Metadata.Cache;
using Xunit;

namespace TBDMovies.Tests.Infrastructure;

public sealed class Phase2PosterCacheAndServicesTests : IDisposable
{
    private readonly string _tempDir;

    public Phase2PosterCacheAndServicesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"TBDMovies_Phase2PosterTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup
        }
    }

    [Fact]
    public async Task TryGetCachedPosterPathInMemory_DoesNotProbeDiskOnColdCache_AndReflectsWarmDownloadPruneAndClear()
    {
        var cacheDir = Path.Combine(_tempDir, "posters_lifecycle");
        Directory.CreateDirectory(cacheDir);

        var jpegBytes = CreateValidJpegBytes(1000);
        var posterA = Path.Combine(cacheDir, "tmdb_poster_a.jpg");
        var posterB = Path.Combine(cacheDir, "tmdb_poster_b.jpg");
        var emptyPoster = Path.Combine(cacheDir, "tmdb_empty.jpg");
        var dotTemp = Path.Combine(cacheDir, ".tmp_inprogress.tmp");

        await File.WriteAllBytesAsync(posterA, jpegBytes);
        await File.WriteAllBytesAsync(posterB, jpegBytes);
        await File.WriteAllBytesAsync(emptyPoster, Array.Empty<byte>());
        await File.WriteAllBytesAsync(dotTemp, jpegBytes);

        File.SetLastWriteTimeUtc(posterA, DateTime.UtcNow.AddMinutes(-40));
        File.SetLastAccessTimeUtc(posterA, DateTime.UtcNow.AddMinutes(-40));
        File.SetLastWriteTimeUtc(posterB, DateTime.UtcNow.AddMinutes(-10));
        File.SetLastAccessTimeUtc(posterB, DateTime.UtcNow.AddMinutes(-10));

        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(jpegBytes)
        });
        using var httpClient = new HttpClient(handler);
        using var cache = new DiskPosterCache(cacheDir, httpClient);

        // Cold cache: memory-only lookup must NOT touch disk, even when files already exist.
        Assert.Null(cache.TryGetCachedPosterPathInMemory("TMDB", "/poster_a.jpg"));
        Assert.Null(cache.TryGetCachedPosterPathInMemory("TMDB", "/poster_b.jpg"));
        Assert.Null(cache.TryGetCachedPosterPathInMemory("TMDB", "../../evil.jpg"));
        Assert.Null(cache.TryGetCachedPosterPathInMemory("TMDB", "   "));

        // Off-thread warm indexes valid non-empty files and skips 0-byte and dotfiles.
        var warmed = cache.WarmPathIndex();
        Assert.Equal(2, warmed);
        Assert.Equal(Path.GetFullPath(posterA), cache.TryGetCachedPosterPathInMemory("TMDB", "/poster_a.jpg"));
        Assert.Equal(Path.GetFullPath(posterB), cache.TryGetCachedPosterPathInMemory("TMDB", "/poster_b.jpg"));
        Assert.Null(cache.TryGetCachedPosterPathInMemory("TMDB", "/empty.jpg"));

        // Downloading a new poster populates the memory index immediately.
        var downloaded = await cache.EnsurePosterCachedAsync("TMDB", "/poster_c.jpg");
        Assert.NotNull(downloaded);
        Assert.Equal(downloaded, cache.TryGetCachedPosterPathInMemory("TMDB", "/poster_c.jpg"));

        // Prune oldest (posterA): 3000 bytes total, max 2400 -> 90% target 2160 -> evicts posterA (leaving 2000 <= 2160) and keeps posterB + posterC.
        var pruned = cache.PruneToSize(2400);
        Assert.Equal(1, pruned);
        Assert.Null(cache.TryGetCachedPosterPathInMemory("TMDB", "/poster_a.jpg"));
        Assert.Equal(Path.GetFullPath(posterB), cache.TryGetCachedPosterPathInMemory("TMDB", "/poster_b.jpg"));
        Assert.Equal(downloaded, cache.TryGetCachedPosterPathInMemory("TMDB", "/poster_c.jpg"));

        // Clear removes remaining files and clears the in-memory index.
        cache.Clear();
        Assert.Null(cache.TryGetCachedPosterPathInMemory("TMDB", "/poster_b.jpg"));
        Assert.Null(cache.TryGetCachedPosterPathInMemory("TMDB", "/poster_c.jpg"));
    }

    [Fact]
    public async Task TryGetCachedPosterPathInMemory_PopulatedByEnsurePosterCachedAsync_WithoutNetworkForExistingDiskFile()
    {
        var cacheDir = Path.Combine(_tempDir, "posters_existing");
        Directory.CreateDirectory(cacheDir);

        var existingFile = Path.Combine(cacheDir, "tmdb_existing_hit.jpg");
        await File.WriteAllBytesAsync(existingFile, CreateValidJpegBytes(512));

        var httpCalls = 0;
        var handler = new StubHttpMessageHandler(_ =>
        {
            Interlocked.Increment(ref httpCalls);
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });
        using var httpClient = new HttpClient(handler);
        using var cache = new DiskPosterCache(cacheDir, httpClient);

        Assert.Null(cache.TryGetCachedPosterPathInMemory("TMDB", "/existing_hit.jpg"));

        var resolved = await cache.EnsurePosterCachedAsync("TMDB", "/existing_hit.jpg");
        Assert.Equal(Path.GetFullPath(existingFile), resolved);
        Assert.Equal(0, httpCalls);
        Assert.Equal(Path.GetFullPath(existingFile), cache.TryGetCachedPosterPathInMemory("TMDB", "/existing_hit.jpg"));
    }

    [Fact]
    public void SourceInvariants_H27_H28_H30_HoldInUiLayer()
    {
        var uiRoot = ResolveUiRoot();
        var appServices = File.ReadAllText(Path.Combine(uiRoot, "Services", "AppServices.cs"));
        var movieModels = File.ReadAllText(Path.Combine(uiRoot, "Models", "MovieModels.cs"));
        var showModels = File.ReadAllText(Path.Combine(uiRoot, "Models", "ShowModels.cs"));

        // H27: Require<T> must take ref T? so fields are read AFTER Initialize().
        Assert.Contains("private static T Require<T>(ref T? service)", appServices, StringComparison.Ordinal);
        Assert.DoesNotContain("Require(_", appServices, StringComparison.Ordinal);

        // H28: TryRestoreTraktOnStartup must not fire TraktSyncCompleted inside lock(Gate).
        var restoreStart = appServices.IndexOf("private static bool TryRestoreTraktOnStartup(", StringComparison.Ordinal);
        Assert.True(restoreStart >= 0, "TryRestoreTraktOnStartup should return bool.");
        var restoreEnd = appServices.IndexOf("public static IReadOnlyList<TBDMovies.Domain.Core.Operations.StaleTempFileInfo> DetectStaleTempFiles", restoreStart, StringComparison.Ordinal);
        Assert.True(restoreEnd > restoreStart);
        var restoreBody = appServices[restoreStart..restoreEnd];
        // The SyncCompleted callback on syncService is async; direct invocation at end of restore must be gone.
        Assert.DoesNotContain("_traktProjection = new TraktProjectionService();\n            TraktSyncCompleted", restoreBody.Replace("\r\n", "\n"), StringComparison.Ordinal);
        Assert.Contains("if (shouldNotifyTrakt)", appServices, StringComparison.Ordinal);

        // H30: Card models must use memory-only poster lookup, never synchronous GetCachedPosterPath.
        Assert.DoesNotContain("GetCachedPosterPath(", movieModels, StringComparison.Ordinal);
        Assert.DoesNotContain("GetCachedPosterPath(", showModels, StringComparison.Ordinal);
        Assert.Contains("TryGetCachedPosterPathInMemory(", movieModels, StringComparison.Ordinal);
        Assert.Contains("TryGetCachedPosterPathInMemory(", showModels, StringComparison.Ordinal);
    }

    private static string ResolveUiRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "TBDMovies.UI");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate src/TBDMovies.UI from test base directory.");
    }

    private static byte[] CreateValidJpegBytes(int length)
    {
        var bytes = new byte[Math.Max(150, length)];
        bytes[0] = 0xFF;
        bytes[1] = 0xD8;
        bytes[2] = 0xFF;
        bytes[3] = 0xE0;
        return bytes;
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
