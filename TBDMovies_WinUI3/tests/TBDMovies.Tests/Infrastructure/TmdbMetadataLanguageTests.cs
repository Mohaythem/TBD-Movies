using System.Net;
using System.Text;
using TBDMovies.Domain.Metadata.Contracts;
using TBDMovies.Infrastructure.Metadata.Tmdb;
using Xunit;

namespace TBDMovies.Tests.Infrastructure;

public sealed class TmdbMetadataLanguageTests
{
    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> RequestedUris { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri is not null)
            {
                RequestedUris.Add(request.RequestUri);
            }
            return Task.FromResult(respond(request));
        }
    }

    [Fact]
    public async Task GetMovieDetailsAsync_UsesArabicAndFallsBackToEnglishWhenOverviewIsEmpty()
    {
        var handler = new StubHttpHandler(req =>
        {
            var query = req.RequestUri?.Query ?? string.Empty;
            var json = query.Contains("language=ar", StringComparison.Ordinal)
                ? """{"id":550,"title":"نادي القتال","original_title":"Fight Club","release_date":"1999-10-15","overview":"","tagline":"","genres":[{"name":"دراما"}]}"""
                : """{"id":550,"title":"Fight Club","original_title":"Fight Club","release_date":"1999-10-15","overview":"An insomniac office worker...","tagline":"Mischief. Mayhem. Soap.","genres":[{"name":"Drama"}]}""";

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        using var client = new TmdbClient(() => "test-token", http, languageProvider: () => "ar");

        var details = await client.GetMovieAsync("550");

        Assert.NotNull(details);
        Assert.Equal("نادي القتال", details!.Title);
        Assert.Equal("An insomniac office worker...", details.Overview);
        Assert.Equal("Mischief. Mayhem. Soap.", details.Tagline);
        Assert.Equal(2, handler.RequestedUris.Count);
        Assert.Contains("language=ar", handler.RequestedUris[0].Query);
        Assert.Contains("language=en-US", handler.RequestedUris[1].Query);
    }

    [Fact]
    public async Task GetTvShowDetailsAsync_UsesArabicWithoutFallbackWhenOverviewExists()
    {
        var handler = new StubHttpHandler(_ =>
        {
            const string json = """{"id":1399,"name":"صراع العروش","original_name":"Game of Thrones","first_air_date":"2011-04-17","overview":"ملحمة درامية خيالية.","genres":[{"name":"دراما"}]}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        using var client = new TmdbClient(() => "test-token", http, languageProvider: () => "ar-SA");

        var details = await client.GetTvShowAsync("1399");

        Assert.NotNull(details);
        Assert.Equal("صراع العروش", details!.Title);
        Assert.Equal("ملحمة درامية خيالية.", details.Overview);
        Assert.Single(handler.RequestedUris);
        Assert.Contains("language=ar", handler.RequestedUris[0].Query);
    }

    [Fact]
    public async Task SearchMoviesAsync_SendsConfiguredLanguageParameter()
    {
        var handler = new StubHttpHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"results":[]}""", Encoding.UTF8, "application/json")
            });

        using var http = new HttpClient(handler);
        using var client = new TmdbClient(() => "test-token", http, languageProvider: () => "ar");

        await client.SearchMoviesAsync(new MovieSearchQuery("Inception", 2010));

        Assert.Single(handler.RequestedUris);
        Assert.Contains("language=ar", handler.RequestedUris[0].Query);
    }

    [Fact]
    public async Task GetMovieAsync_PreservesPrimaryArabicMetadataWhenFallbackFails()
    {
        var handler = new StubHttpHandler(req =>
        {
            var query = req.RequestUri?.Query ?? string.Empty;
            if (query.Contains("language=ar", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":550,"title":"نادي القتال","release_date":"1999-10-15","overview":""}""", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });

        using var http = new HttpClient(handler);
        using var client = new TmdbClient(() => "test-token", http, languageProvider: () => "ar");

        var details = await client.GetMovieAsync("550");

        Assert.NotNull(details);
        Assert.Equal("نادي القتال", details!.Title);
        Assert.Equal(2, handler.RequestedUris.Count);
    }

    [Fact]
    public async Task GetMovieAsync_EnglishProvider_DoesNotSendDuplicateFallbackRequest()
    {
        var handler = new StubHttpHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":550,"title":"Fight Club","release_date":"1999-10-15","overview":""}""", Encoding.UTF8, "application/json")
            });

        using var http = new HttpClient(handler);
        using var client = new TmdbClient(() => "test-token", http, languageProvider: () => "en-US");

        var details = await client.GetMovieAsync("550");

        Assert.NotNull(details);
        Assert.Single(handler.RequestedUris);
        Assert.Contains("language=en-US", handler.RequestedUris[0].Query);
    }
}
