using System.Net;
using System.Net.Http;
using Microsoft.Data.Sqlite;
using TBDMovies.Domain.Configuration;
using TBDMovies.Domain.Metadata.Contracts;
using TBDMovies.Infrastructure.Metadata.Tmdb;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using TBDMovies.Tests.Infrastructure;
using Xunit;

namespace TBDMovies.Tests.Infrastructure;

public sealed class LocalizedMetadataTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _connectionString;

    public LocalizedMetadataTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"tbd_loc_meta_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "library.db");
        _connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString();
        new DatabaseMigrator(_connectionString).Migrate();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public void Repository_stores_bilingual_metadata_and_resolves_foreign_vs_arabic_titles_offline()
    {
        var repo = new LocalizedMetadataRepository(_connectionString);

        // Foreign movie: Inception (originalLanguage = "en")
        repo.UpsertBilingual(
            "movie",
            entityId: 10,
            originalLanguage: "en",
            english: new LocalizedMetadataEntry("Inception", "A thief steals secrets.", "Your mind is the scene of the crime"),
            arabic: new LocalizedMetadataEntry("استهلال", "لص يسرق الأسرار من الأحلام.", "عقلك مسرح الجريمة"));

        // Arabic movie: Blue Elephant (originalLanguage = "ar")
        repo.UpsertBilingual(
            "movie",
            entityId: 20,
            originalLanguage: "ar",
            english: new LocalizedMetadataEntry("The Blue Elephant", "A psychiatrist returns to work.", null),
            arabic: new LocalizedMetadataEntry("الفيل الأزرق", "طبيب نفسي يعود للعمل في مستشفى العباسية.", null));

        var arMap = repo.GetByType("movie", "ar");
        Assert.Equal(2, arMap.Count);

        // Foreign movie with KeepForeignTitlesInEnglish = true -> English title + Arabic overview
        Assert.Equal("Inception", arMap[10].ResolveTitle(keepForeignTitlesInEnglish: true, isArabicUi: true));
        Assert.Equal("لص يسرق الأسرار من الأحلام.", arMap[10].Overview);

        // Foreign movie with KeepForeignTitlesInEnglish = false -> Arabic title + Arabic overview
        Assert.Equal("استهلال", arMap[10].ResolveTitle(keepForeignTitlesInEnglish: false, isArabicUi: true));

        // Native Arabic movie keeps Arabic title even when KeepForeignTitlesInEnglish = true
        Assert.Equal("الفيل الأزرق", arMap[20].ResolveTitle(keepForeignTitlesInEnglish: true, isArabicUi: true));
        Assert.Equal("طبيب نفسي يعود للعمل في مستشفى العباسية.", arMap[20].Overview);

        // Switching back to English UI resolves English offline
        var enView = repo.GetOne("movie", 10, "en");
        Assert.NotNull(enView);
        Assert.Equal("Inception", enView!.ResolveTitle(keepForeignTitlesInEnglish: true, isArabicUi: false));
        Assert.Equal("A thief steals secrets.", enView.Overview);

        // Tracks which entities already have Arabic cached
        var arIds = repo.GetEntityIdsWithLanguage("movie", "ar");
        Assert.Contains(10, arIds);
        Assert.Contains(20, arIds);

        // Regression guard: entity with ONLY an 'en' row must not throw DBNull when querying "ar"
        repo.UpsertBilingual(
            "movie",
            entityId: 30,
            originalLanguage: "en",
            english: new LocalizedMetadataEntry("Dune", "A noble family becomes embroiled in a war.", null),
            arabic: null);
        var arMapWithFallback = repo.GetByType("movie", "ar");
        Assert.True(arMapWithFallback.TryGetValue(30, out var enOnlyView));
        Assert.Equal("Dune", enOnlyView!.ResolveTitle(keepForeignTitlesInEnglish: true, isArabicUi: true));
        Assert.Equal("A noble family becomes embroiled in a war.", enOnlyView.Overview);
    }

    [Fact]
    public async Task TmdbClient_extracts_both_english_and_arabic_from_single_translations_payload()
    {
        var calls = 0;
        var handler = new StubHandler(req =>
        {
            calls++;
            var json = """
            {
              "id": 27205,
              "original_language": "en",
              "title": "استهلال",
              "original_title": "Inception",
              "overview": "لص يسرق الأسرار.",
              "tagline": "عقلك مسرح الجريمة",
              "release_date": "2010-07-16",
              "genres": [{"id": 28, "name": "Action"}],
              "translations": {
                "translations": [
                  { "iso_639_1": "en", "data": { "title": "Inception", "overview": "A skilled thief.", "tagline": "Your mind is the scene of the crime" } },
                  { "iso_639_1": "ar", "data": { "title": "استهلال", "overview": "لص يسرق الأسرار.", "tagline": "عقلك مسرح الجريمة" } }
                ]
              }
            }
            """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            };
        });

        using var http = new HttpClient(handler);
        using var client = new TmdbClient(() => "test-key", http, languageProvider: () => "ar");
        var movie = await client.GetMovieAsync("27205");

        Assert.NotNull(movie);
        Assert.Equal(1, calls);
        Assert.Equal("en", movie!.OriginalLanguage);
        Assert.Equal("Inception", movie.EnglishText?.Title);
        Assert.Equal("A skilled thief.", movie.EnglishText?.Overview);
        Assert.Equal("استهلال", movie.ArabicText?.Title);
        Assert.Equal("لص يسرق الأسرار.", movie.ArabicText?.Overview);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
