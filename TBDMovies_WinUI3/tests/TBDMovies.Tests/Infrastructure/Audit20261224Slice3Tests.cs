using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TBDMovies.Application.External;
using TBDMovies.Application.Services;
using TBDMovies.Application.Trakt;
using TBDMovies.Domain.Library.Shows;
using TBDMovies.Infrastructure.Metadata.Tmdb;
using TBDMovies.Infrastructure.Trakt;
using Xunit;

namespace TBDMovies.Tests.Infrastructure;

/// <summary>
/// 2026-12-24 slice 3: EnsureCloudShow sort-title adoption policy, \\.\UNC\ classifier,
/// Trakt batch-write accounting, and TMDB GetImdbIdAsync failure surfacing.
/// </summary>
public sealed class Audit20261224Slice3Tests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

    private static TvShow Show(string? provider, string? externalId, int? year) =>
        new(7, new TvShowCatalogData(provider, externalId, "Same Title", year: year), Now, Now, Now);

    // ------------------------------------------------- CloudShowIdentityPolicy

    [Fact]
    public void Policy_NoSortTitleOwner_Creates()
    {
        Assert.Equal(
            CloudShowIdentityPolicy.SortTitleMatch.None,
            CloudShowIdentityPolicy.Classify(null, "1396", 2008));
    }

    [Fact]
    public void Policy_UnmatchedOwner_SameYear_Adopts()
    {
        Assert.Equal(
            CloudShowIdentityPolicy.SortTitleMatch.AdoptUnmatched,
            CloudShowIdentityPolicy.Classify(Show(null, null, 2008), "1396", 2008));
    }

    [Theory]
    [InlineData(2020, 2008)] // different year / remake
    [InlineData(null, 2008)] // owner year unknown (filename import)
    [InlineData(2008, null)] // cloud year unknown
    [InlineData(null, null)]
    public void Policy_UnmatchedOwner_WithoutYearEvidence_Rejects(int? ownerYear, int? cloudYear)
    {
        Assert.Equal(
            CloudShowIdentityPolicy.SortTitleMatch.Reject,
            CloudShowIdentityPolicy.Classify(Show(null, null, ownerYear), "1396", cloudYear));
    }

    [Fact]
    public void Policy_OwnerAlreadyHasRequestedIdentity_Returns()
    {
        Assert.Equal(
            CloudShowIdentityPolicy.SortTitleMatch.AlreadyIdentified,
            CloudShowIdentityPolicy.Classify(Show("TMDB", "1396", 2008), "1396", 2008));
        Assert.Equal(
            CloudShowIdentityPolicy.SortTitleMatch.AlreadyIdentified,
            CloudShowIdentityPolicy.Classify(Show("tmdb", "1396", null), "1396", null));
    }

    [Theory]
    [InlineData("TMDB", "9999")] // a different TMDB show owns the title
    [InlineData("TVDB", "1396")] // same id string, different provider
    public void Policy_OwnerHasDifferentIdentity_Rejects(string provider, string externalId)
    {
        Assert.Equal(
            CloudShowIdentityPolicy.SortTitleMatch.Reject,
            CloudShowIdentityPolicy.Classify(Show(provider, externalId, 2008), "1396", 2008));
    }

    // ------------------------------------------------- NetworkPathClassifier

    [Theory]
    [InlineData(@"\\.\UNC\nas\share\film.mkv")]
    [InlineData(@"\\.\unc\server\movies")]
    [InlineData("//./UNC/nas/share/film.mkv")]
    [InlineData("//./unc/server/movies")]
    [InlineData(@"\\?\GLOBALROOT\Device\Mup\nas\share\film.mkv")]
    [InlineData("//?/GLOBALROOT/Device/Mup/nas/share")]
    public void Classifier_DeviceNamespaceUnc_IsNetwork(string path)
    {
        Assert.True(NetworkPathClassifier.IsNetworkPath(path));
    }

    [Fact]
    public void Classifier_DeviceNamespaceDrive_StillUsesDriveType()
    {
        Assert.False(NetworkPathClassifier.IsNetworkPath(
            @"\\.\C:\Movies\film.mkv", _ => DriveType.Fixed));
        Assert.True(NetworkPathClassifier.IsNetworkPath(
            @"\\.\Z:\Movies\film.mkv", _ => DriveType.Network));
    }

    [Fact]
    public void Classifier_DeviceNamespaceNonUnc_IsNotNetwork()
    {
        Assert.False(NetworkPathClassifier.IsNetworkPath(@"\\.\pipe\somepipe"));
    }

    // ------------------------------------------------- Trakt batch-write accounting

    private sealed class QueueHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _responses = new();

        public void Enqueue(HttpStatusCode status, string body) =>
            _responses.Enqueue(() => new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_responses.Count == 0)
            {
                throw new InvalidOperationException("No queued HTTP response for test request.");
            }

            return Task.FromResult(_responses.Dequeue()());
        }
    }

    private static TraktDataClient DataClient(QueueHandler handler, out HttpClient http)
    {
        http = new HttpClient(handler);
        return new TraktDataClient(http);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"unexpected":{"movies":1}}""")]
    [InlineData("""{"added":{"movies":-1}}""")]
    [InlineData("""{"added":{"movies":"1"}}""")]
    [InlineData("""{"added":1}""")]
    [InlineData("""{"added":{"movies":0},"existing":{"movies":0},"not_found":{"movies":[],"shows":[]}}""")]
    public async Task BatchWrite_UnrecognizedOrEmptyBody_IsFailureNotSuccess(string body)
    {
        var handler = new QueueHandler();
        handler.Enqueue(HttpStatusCode.OK, body);
        using var client = DataClient(handler, out var http);
        using var _ = http;

        var result = await client.AddFavoriteAsync(550, TraktMediaKind.Movie, "token");

        Assert.False(result.Success);
        Assert.Equal(0, result.AddedOrRemovedCount);
    }

    [Fact]
    public async Task BatchWrite_AddedPlusExisting_CountsBothSections()
    {
        var handler = new QueueHandler();
        handler.Enqueue(HttpStatusCode.OK,
            """{"added":{"movies":1,"shows":0},"existing":{"movies":2,"shows":1},"not_found":{"movies":[],"shows":[]}}""");
        using var client = DataClient(handler, out var http);
        using var _ = http;

        var result = await client.AddWatchlistBatchAsync(new long[] { 1, 2, 3 }, new long[] { 4 }, "token");

        Assert.True(result.Success);
        Assert.Equal(4, result.AddedOrRemovedCount);
    }

    [Fact]
    public async Task BatchWrite_RemoveAlreadyAbsent_StaysSuccess()
    {
        var handler = new QueueHandler();
        handler.Enqueue(HttpStatusCode.OK,
            """{"deleted":{"movies":0},"not_found":{"movies":[{"ids":{"tmdb":550}}]}}""");
        using var client = DataClient(handler, out var http);
        using var _ = http;

        var result = await client.RemoveFavoriteAsync(550, TraktMediaKind.Movie, "token");

        Assert.True(result.Success);
        Assert.Equal(0, result.AddedOrRemovedCount);
    }

    [Fact]
    public async Task BatchWrite_NotFoundAdd_StillFailureWithIds()
    {
        var handler = new QueueHandler();
        handler.Enqueue(HttpStatusCode.OK,
            """{"added":{"movies":0},"not_found":{"movies":[{"ids":{"tmdb":999999}}]}}""");
        using var client = DataClient(handler, out var http);
        using var _ = http;

        var result = await client.AddFavoriteAsync(999999, TraktMediaKind.Movie, "token");

        Assert.False(result.Success);
        Assert.Equal(new long[] { 999999 }, result.UnprocessedMovieTmdbIds);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("")]
    [InlineData("""{"added":{"movies":-2}}""")]
    public async Task ListItemWrite_UnrecognizedBody_ThrowsInvalidResponse(string body)
    {
        var handler = new QueueHandler();
        handler.Enqueue(HttpStatusCode.Created, body);
        using var client = DataClient(handler, out var http);
        using var _ = http;

        var ex = await Assert.ThrowsAsync<TraktClientException>(
            () => client.AddMovieToListAsync(42, 550, "client-id", "token"));

        Assert.Equal(TraktFailureKind.InvalidResponse, ex.FailureKind);
    }

    [Fact]
    public async Task ListItemWrite_RecognizedBody_Passes()
    {
        var handler = new QueueHandler();
        handler.Enqueue(HttpStatusCode.Created,
            """{"added":{"movies":1},"existing":{"movies":0},"not_found":{"movies":[]}}""");
        using var client = DataClient(handler, out var http);
        using var _ = http;

        var result = await client.AddMovieToListAsync(42, 550, "client-id", "token");

        Assert.Equal(1, result.GetProperty("added").GetProperty("movies").GetInt32());
    }

    // ------------------------------------------------- TMDB GetImdbIdAsync

    private static TmdbClient Tmdb(QueueHandler handler, out HttpClient http, string? token = "token")
    {
        http = new HttpClient(handler);
        return new TmdbClient(() => token, http);
    }

    [Fact]
    public async Task GetImdbId_AuthFailure_ThrowsAuthenticationNotNull()
    {
        var handler = new QueueHandler();
        handler.Enqueue(HttpStatusCode.Unauthorized, """{"status_message":"Invalid API key"}""");
        using var client = Tmdb(handler, out var http);
        using var _ = http;

        var ex = await Assert.ThrowsAsync<MetadataServiceException>(
            () => client.GetImdbIdAsync("movie", "550"));

        Assert.Equal(MetadataFailureKind.Authentication, ex.Kind);
    }

    [Fact]
    public async Task GetImdbId_CallerCancellation_Propagates()
    {
        var handler = new QueueHandler();
        handler.Enqueue(HttpStatusCode.OK, """{"imdb_id":"tt0137523"}""");
        using var client = Tmdb(handler, out var http);
        using var _ = http;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.GetImdbIdAsync("movie", "550", cancellationToken: cts.Token));
    }

    [Fact]
    public async Task GetImdbId_NotFound_ReturnsNull()
    {
        var handler = new QueueHandler();
        handler.Enqueue(HttpStatusCode.NotFound, """{"status_message":"not found"}""");
        using var client = Tmdb(handler, out var http);
        using var _ = http;

        Assert.Null(await client.GetImdbIdAsync("movie", "550"));
    }

    [Fact]
    public async Task GetImdbId_NotConfigured_ThrowsNotConfigured()
    {
        var handler = new QueueHandler();
        using var client = Tmdb(handler, out var http, token: null);
        using var _ = http;

        var ex = await Assert.ThrowsAsync<MetadataServiceException>(
            () => client.GetImdbIdAsync("movie", "550"));

        Assert.Equal(MetadataFailureKind.NotConfigured, ex.Kind);
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(1, 0)]
    [InlineData(1, -3)]
    public async Task GetImdbId_InvalidSeasonEpisode_Throws(int season, int episode)
    {
        var handler = new QueueHandler();
        using var client = Tmdb(handler, out var http);
        using var _ = http;

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => client.GetImdbIdAsync("tv", "1396", season, episode));
    }
}
