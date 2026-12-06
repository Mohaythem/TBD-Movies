using System.Net;
using System.Net.Http;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.External;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Configuration;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Shows;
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

    [Fact]
    public async Task MetadataMatchingService_with_real_uow_and_localized_store_refreshes_without_deadlock()
    {
        var uowFactory = new CatalogUnitOfWorkFactory(_connectionString);
        var localizedRepo = new LocalizedMetadataRepository(_connectionString);
        var provider = new BilingualStubMetadataProvider();
        var matching = new MetadataMatchingService(uowFactory, provider, localizedStore: localizedRepo);

        int movieId;
        int showId;
        using (var uow = uowFactory.Begin())
        {
            var movie = uow.Movies.Create(
                new MovieCatalogData("TMDB", "27205", "Inception", null, 2010, null, [], null, null, null, MetadataStatus.Ready),
                DateTimeOffset.UtcNow);
            movieId = movie.Id;

            var show = uow.TvShows.Create(
                new TvShowCatalogData("TMDB", "1396", "Breaking Bad"),
                DateTimeOffset.UtcNow);
            showId = show.Id;
            uow.TvSeasons.Create(showId, 1, "Season 1", null, DateTimeOffset.UtcNow);
            uow.Commit();
        }

        await matching.RefreshMovieMetadataAsync(movieId);
        await matching.RefreshTvShowMetadataAsync(showId, fetchEpisodes: true);

        var arMovie = localizedRepo.GetOne("movie", movieId, "ar");
        var enMovie = localizedRepo.GetOne("movie", movieId, "en");
        Assert.NotNull(arMovie);
        Assert.NotNull(enMovie);
        Assert.Equal("استهلال", arMovie!.ResolveTitle(keepForeignTitlesInEnglish: false, isArabicUi: true));
        Assert.Equal("Inception", enMovie!.ResolveTitle(keepForeignTitlesInEnglish: true, isArabicUi: false));

        var arShow = localizedRepo.GetOne("show", showId, "ar");
        var enShow = localizedRepo.GetOne("show", showId, "en");
        Assert.NotNull(arShow);
        Assert.NotNull(enShow);
        Assert.Equal("اختلال ضال", arShow!.ResolveTitle(keepForeignTitlesInEnglish: false, isArabicUi: true));
        Assert.Equal("Breaking Bad", enShow!.ResolveTitle(keepForeignTitlesInEnglish: true, isArabicUi: false));
    }

    [Fact]
    public void LibraryService_ListMoviesIncludingCloud_returns_local_and_cloud_movies()
    {
        var uowFactory = new CatalogUnitOfWorkFactory(_connectionString);
        int localId;
        int cloudId;
        using (var uow = uowFactory.Begin())
        {
            var local = uow.Movies.Create(
                new MovieCatalogData("TMDB", "27205", "Inception", null, 2010, null, [], null, null, null, MetadataStatus.Ready),
                DateTimeOffset.UtcNow);
            localId = local.Id;

            var cloud = uow.Movies.Create(
                new MovieCatalogData("TMDB", "157336", "Interstellar", null, 2014, null, [], null, null, null, MetadataStatus.Ready),
                DateTimeOffset.UtcNow);
            uow.Movies.SetCloudOnly(cloud.Id, true);
            cloudId = cloud.Id;
            uow.Commit();
        }

        var moviesAdapter = new UnitOfWorkMovieRepository(uowFactory);
        var filesAdapter = new UnitOfWorkMediaFileRepository(uowFactory);
        var personalAdapter = new PersonalLibraryRepository(_connectionString);
        var library = new LibraryService(moviesAdapter, filesAdapter, personalAdapter);

        var localOnly = library.ListMovies();
        Assert.Contains(localOnly, m => m.Id == localId);
        Assert.DoesNotContain(localOnly, m => m.Id == cloudId);

        var all = library.ListMoviesIncludingCloud();
        Assert.Contains(all, m => m.Id == localId);
        Assert.Contains(all, m => m.Id == cloudId);
    }

    [Fact]
    public async Task TmdbClient_fills_missing_english_title_from_original_title_when_translation_title_is_blank()
    {
        var handler = new StubHandler(_ =>
        {
            var json = """
            {
              "id": 27205,
              "original_language": "en",
              "title": "استهلال",
              "original_title": "Inception",
              "overview": "لص يسرق الأسرار.",
              "translations": {
                "translations": [
                  { "iso_639_1": "en", "data": { "title": "", "overview": "A skilled thief." } },
                  { "iso_639_1": "ar", "data": { "title": "استهلال", "overview": "لص يسرق الأسرار." } }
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
        Assert.Equal("Inception", movie!.EnglishText?.Title);
        Assert.Equal("استهلال", movie.ArabicText?.Title);

        var viewWithBlankEn = new LocalizedMetadataView(1, "en", "استهلال", null, "لص يسرق الأسرار.", null, null);
        Assert.Equal("Inception", viewWithBlankEn.ResolveTitle(keepForeignTitlesInEnglish: true, isArabicUi: true, fallbackEnglishTitle: "Inception"));

        var nativeArabicView = new LocalizedMetadataView(2, "ar", "الفيل الأزرق", null, "طبيب نفسي.", null, null);
        Assert.Equal("الفيل الأزرق", nativeArabicView.ResolveTitle(keepForeignTitlesInEnglish: true, isArabicUi: true, fallbackEnglishTitle: "The Blue Elephant"));
    }

    private sealed class BilingualStubMetadataProvider : IMetadataProvider
    {
        public string ProviderName => "TMDB";
        public bool IsConfigured => true;

        public Task<ConnectionTestResult> TestConnectionAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ConnectionTestResult(true, "Connected", 200));

        public IReadOnlyList<MovieCandidate> Search(MovieSearchQuery query) => [];
        public Task<IReadOnlyList<MovieCandidate>> SearchMoviesAsync(MovieSearchQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MovieCandidate>>([]);

        public MovieMetadata? GetMovie(string externalId) => GetMovieAsync(externalId).GetAwaiter().GetResult();

        public Task<MovieMetadata?> GetMovieAsync(string externalId, CancellationToken cancellationToken = default) =>
            Task.FromResult<MovieMetadata?>(new MovieMetadata(
                "TMDB",
                externalId,
                "Inception",
                "Inception",
                2010,
                "لص يسرق الأسرار.",
                ["Action"],
                null,
                null,
                null,
                originalLanguage: "en",
                englishText: new LocalizedMetadataEntry("Inception", "A skilled thief.", null),
                arabicText: new LocalizedMetadataEntry("استهلال", "لص يسرق الأسرار.", null)));

        public Task<IReadOnlyList<TvCandidate>> SearchTvAsync(TvSearchQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<TvCandidate>>([]);

        public Task<TvShowMetadata?> GetTvShowAsync(string externalId, CancellationToken cancellationToken = default) =>
            Task.FromResult<TvShowMetadata?>(new TvShowMetadata(
                "TMDB",
                externalId,
                "Breaking Bad",
                "Breaking Bad",
                2008,
                "مدرس كيمياء يتحول لتصنيع الممنوعات.",
                ["Drama"],
                null,
                null,
                null,
                [],
                OriginalLanguage: "en",
                EnglishText: new LocalizedMetadataEntry("Breaking Bad", "A chemistry teacher turns to crime.", null),
                ArabicText: new LocalizedMetadataEntry("اختلال ضال", "مدرس كيمياء يتحول لتصنيع الممنوعات.", null)));

        public Task<TvSeasonMetadata?> GetTvSeasonAsync(string showExternalId, int seasonNumber, CancellationToken cancellationToken = default) =>
            Task.FromResult<TvSeasonMetadata?>(new TvSeasonMetadata(
                seasonNumber,
                "الموسم 1",
                "ملخص الموسم الأول.",
                null,
                null,
                []));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
