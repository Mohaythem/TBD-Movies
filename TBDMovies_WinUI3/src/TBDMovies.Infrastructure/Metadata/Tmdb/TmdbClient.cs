using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TBDMovies.Application.External;
using TBDMovies.Domain.Metadata.Contracts;

namespace TBDMovies.Infrastructure.Metadata.Tmdb;

public sealed class TmdbClient : IMetadataProvider, ITmdbCredentialValidator, IDisposable
{
    private readonly Func<string?> _tokenProvider;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _baseUrl;
    private readonly string _imageBaseUrl;
    private readonly Action<string, bool>? _authenticationResult;
    private readonly Func<string> _languageProvider;

    public string ProviderName => "TMDB";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_tokenProvider());

    public TmdbClient(
        Func<string?> tokenProvider,
        HttpClient? httpClient = null,
        string baseUrl = "https://api.themoviedb.org/",
        string imageBaseUrl = "https://image.tmdb.org/t/p/",
        Action<string, bool>? authenticationResult = null,
        Func<string>? languageProvider = null)
    {
        _tokenProvider = tokenProvider ?? throw new ArgumentNullException(nameof(tokenProvider));
        _baseUrl = baseUrl ?? "https://api.themoviedb.org/";
        _imageBaseUrl = imageBaseUrl ?? "https://image.tmdb.org/t/p/";
        _authenticationResult = authenticationResult;
        _languageProvider = languageProvider ?? (() => "en-US");

        if (httpClient is null)
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false
            };
            _httpClient = new HttpClient(handler, disposeHandler: true);
            _ownsHttpClient = true;
        }
        else
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }

        try
        {
            _httpClient.Timeout = TimeSpan.FromSeconds(10);
        }
        catch
        {
            // Ignore if timeout cannot be changed on shared client
        }
    }

    private string ResolveLanguageTag()
    {
        var raw = _languageProvider()?.Trim();
        if (string.IsNullOrWhiteSpace(raw)) return "en-US";
        return raw.StartsWith("ar", StringComparison.OrdinalIgnoreCase) ? "ar" : raw;
    }

    public Task<ConnectionTestResult> ValidateCredentialAsync(string credential, CancellationToken cancellationToken = default) =>
        TestConnectionAsync(credential, cancellationToken);

    public async Task<ConnectionTestResult> TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
        {
            return new ConnectionTestResult(false, "TMDB is not configured.", null, MetadataFailureKind.NotConfigured);
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(10));

            using var response = await SendWithRetryAsync(HttpMethod.Get, "3/authentication", cts.Token);

            int statusCode = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
            {
                return new ConnectionTestResult(true, "Successfully connected to TMDB.", 200);
            }

            return new ConnectionTestResult(false, "TMDB connection failed.", statusCode, FailureKindForStatus(response.StatusCode));
        }
        catch (HttpRequestException)
        {
            return new ConnectionTestResult(false, "Cannot reach TMDB.", null, MetadataFailureKind.Network);
        }
        catch (OperationCanceledException)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            return new ConnectionTestResult(false, "TMDB request timed out.", null, MetadataFailureKind.Timeout);
        }
        catch (MetadataServiceException ex)
        {
            return new ConnectionTestResult(false, "TMDB connection failed.", null, ex.Kind);
        }
    }

    private async Task<ConnectionTestResult> TestConnectionAsync(string candidate, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return new(false, "TMDB is not configured.", null, MetadataFailureKind.NotConfigured);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); cts.CancelAfter(TimeSpan.FromSeconds(10));
            using var response = await SendWithRetryAsync(HttpMethod.Get, "3/authentication", cts.Token, candidate.Trim(), false);
            return response.IsSuccessStatusCode ? new(true, "Successfully connected to TMDB.", 200) : new(false, "TMDB connection failed.", (int)response.StatusCode, FailureKindForStatus(response.StatusCode));
        }
        catch (HttpRequestException) { return new(false, "Cannot reach TMDB.", null, MetadataFailureKind.Network); }
        catch (OperationCanceledException) { if (cancellationToken.IsCancellationRequested) throw; return new(false, "TMDB request timed out.", null, MetadataFailureKind.Timeout); }
    }

    public async Task<IReadOnlyList<MovieCandidate>> SearchMoviesAsync(MovieSearchQuery query, CancellationToken cancellationToken = default)
    {
        if (query == null || string.IsNullOrWhiteSpace(query.Title))
        {
            return [];
        }
        if (!IsConfigured) throw new MetadataServiceException(MetadataFailureKind.NotConfigured);

        try
        {
            var path = $"3/search/movie?query={Uri.EscapeDataString(query.Title.Trim())}&include_adult=false&language={Uri.EscapeDataString(ResolveLanguageTag())}";
            if (query.Year.HasValue)
            {
                path += $"&year={query.Year.Value}";
            }

            using var response = await SendWithRetryAsync(HttpMethod.Get, path, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == HttpStatusCode.NotFound) return [];
                ThrowForStatus(response.StatusCode);
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("results", out var resultsElem) || resultsElem.ValueKind != JsonValueKind.Array)
            {
                throw new MetadataServiceException(MetadataFailureKind.InvalidResponse);
            }

            var list = new List<MovieCandidate>();
            foreach (var item in resultsElem.EnumerateArray())
            {
                if (TryParseMovieCandidate(item) is { } candidate)
                {
                    list.Add(candidate);
                }
            }

            return list;
        }
        catch (OperationCanceledException) { if (cancellationToken.IsCancellationRequested) throw; throw new MetadataServiceException(MetadataFailureKind.Timeout); }
        catch (MetadataServiceException) { throw; }
        catch (HttpRequestException)
        {
            throw new MetadataServiceException(MetadataFailureKind.Network);
        }
        catch (JsonException)
        {
            throw new MetadataServiceException(MetadataFailureKind.InvalidResponse);
        }
        catch
        {
            throw new MetadataServiceException(MetadataFailureKind.Api);
        }
    }

    public async Task<MovieMetadata?> GetMovieAsync(string externalId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(externalId))
        {
            return null;
        }
        if (!IsConfigured) throw new MetadataServiceException(MetadataFailureKind.NotConfigured);

        var lang = ResolveLanguageTag();
        var primary = await GetMovieDetailsCoreAsync(externalId, lang, cancellationToken);
        if (!string.Equals(lang, "en-US", StringComparison.OrdinalIgnoreCase) &&
            (primary is null || string.IsNullOrWhiteSpace(primary.Overview)))
        {
            MovieMetadata? fallback = null;
            try
            {
                fallback = await GetMovieDetailsCoreAsync(externalId, "en-US", cancellationToken);
            }
            catch (MetadataServiceException) when (primary is not null)
            {
                return primary;
            }
            if (primary is null) return fallback;
            if (fallback is not null)
            {
                return new MovieMetadata(
                    provider: primary.Provider,
                    externalId: primary.ExternalId,
                    title: primary.Title,
                    originalTitle: primary.OriginalTitle ?? fallback.OriginalTitle,
                    year: primary.Year ?? fallback.Year,
                    overview: string.IsNullOrWhiteSpace(primary.Overview) ? fallback.Overview : primary.Overview,
                    genres: primary.Genres.IsEmpty ? fallback.Genres : primary.Genres,
                    runtimeMinutes: primary.RuntimeMinutes ?? fallback.RuntimeMinutes,
                    rating: primary.Rating ?? fallback.Rating,
                    posterReference: primary.PosterReference ?? fallback.PosterReference,
                    backdropReference: primary.BackdropReference ?? fallback.BackdropReference,
                    tagline: string.IsNullOrWhiteSpace(primary.Tagline) ? fallback.Tagline : primary.Tagline,
                    collectionId: primary.CollectionId ?? fallback.CollectionId,
                    collectionName: string.IsNullOrWhiteSpace(primary.CollectionName) ? fallback.CollectionName : primary.CollectionName,
                    englishText: MergeLocalizedEntry(
                        primary.EnglishText ?? new LocalizedMetadataEntry(null, null),
                        fallback.EnglishText ?? new LocalizedMetadataEntry(fallback.Title, fallback.Overview, fallback.Tagline, fallback.CollectionName)),
                    arabicText: primary.ArabicText ?? new LocalizedMetadataEntry(primary.Title, primary.Overview, primary.Tagline, primary.CollectionName),
                    originalLanguage: primary.OriginalLanguage ?? fallback.OriginalLanguage);
            }
        }

        return primary;
    }

    private async Task<MovieMetadata?> GetMovieDetailsCoreAsync(string externalId, string languageTag, CancellationToken cancellationToken)
    {
        try
        {
            var path = $"3/movie/{Uri.EscapeDataString(externalId.Trim())}?language={Uri.EscapeDataString(languageTag)}&append_to_response=translations";
            using var response = await SendWithRetryAsync(HttpMethod.Get, path, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == HttpStatusCode.NotFound) return null;
                ThrowForStatus(response.StatusCode);
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var id = root.TryGetProperty("id", out var idProp) ? idProp.ToString() : externalId;
            var title = root.TryGetProperty("title", out var titleProp) ? titleProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(title))
            {
                return null;
            }

            var origTitle = root.TryGetProperty("original_title", out var origProp) ? origProp.GetString() : null;
            int? year = null;
            if (root.TryGetProperty("release_date", out var relProp) && relProp.ValueKind == JsonValueKind.String)
            {
                var relDate = relProp.GetString();
                if (!string.IsNullOrWhiteSpace(relDate) && relDate.Length >= 4 && int.TryParse(relDate[..4], out var y))
                {
                    year = y;
                }
            }

            var overview = root.TryGetProperty("overview", out var ovProp) ? ovProp.GetString() : null;

            var genresBuilder = ImmutableArray.CreateBuilder<string>();
            if (root.TryGetProperty("genres", out var genresElem) && genresElem.ValueKind == JsonValueKind.Array)
            {
                foreach (var g in genresElem.EnumerateArray())
                {
                    if (g.TryGetProperty("name", out var gName) && !string.IsNullOrWhiteSpace(gName.GetString()))
                    {
                        genresBuilder.Add(gName.GetString()!.Trim());
                    }
                }
            }

            int? runtime = null;
            if (root.TryGetProperty("runtime", out var rtProp) && rtProp.ValueKind == JsonValueKind.Number && rtProp.TryGetInt32(out var rt) && rt > 0)
            {
                runtime = rt;
            }

            double? rating = null;
            if (root.TryGetProperty("vote_average", out var voteProp) && voteProp.TryGetDouble(out var d))
            {
                rating = Math.Round(d, 1);
            }

            var poster = root.TryGetProperty("poster_path", out var pProp) ? pProp.GetString() : null;
            var backdrop = root.TryGetProperty("backdrop_path", out var bProp) ? bProp.GetString() : null;
            var tagline = root.TryGetProperty("tagline", out var tagProp) ? tagProp.GetString() : null;

            int? collectionId = null;
            string? collectionName = null;
            if (root.TryGetProperty("belongs_to_collection", out var colElem) && colElem.ValueKind == JsonValueKind.Object)
            {
                if (colElem.TryGetProperty("id", out var colIdProp) && colIdProp.TryGetInt32(out var cid) && cid > 0)
                {
                    collectionId = cid;
                }
                if (colElem.TryGetProperty("name", out var colNameProp))
                {
                    var cname = colNameProp.GetString();
                    if (!string.IsNullOrWhiteSpace(cname)) collectionName = cname.Trim();
                }
            }

            var (origLang, enText, arText) = ExtractBilingualTranslations(
                root,
                isMovie: true,
                requestLanguage: languageTag,
                primaryTitle: title,
                primaryOverview: overview,
                primaryTagline: string.IsNullOrWhiteSpace(tagline) ? null : tagline,
                collectionName: collectionName);

            return new MovieMetadata(
                provider: ProviderName,
                externalId: id,
                title: title,
                originalTitle: origTitle,
                year: year,
                overview: overview,
                genres: genresBuilder.ToImmutable(),
                runtimeMinutes: runtime,
                rating: rating,
                posterReference: poster,
                backdropReference: backdrop,
                tagline: string.IsNullOrWhiteSpace(tagline) ? null : tagline,
                collectionId: collectionId,
                collectionName: collectionName,
                englishText: enText,
                arabicText: arText,
                originalLanguage: origLang);
        }
        catch (OperationCanceledException) { if (cancellationToken.IsCancellationRequested) throw; throw new MetadataServiceException(MetadataFailureKind.Timeout); }
        catch (MetadataServiceException) { throw; }
        catch (HttpRequestException) { throw new MetadataServiceException(MetadataFailureKind.Network); }
        catch (JsonException) { throw new MetadataServiceException(MetadataFailureKind.InvalidResponse); }
        catch
        {
            throw new MetadataServiceException(MetadataFailureKind.Api);
        }
    }

    public async Task<MovieCollectionMetadata?> GetMovieCollectionAsync(int collectionId, CancellationToken cancellationToken = default)
    {
        if (collectionId <= 0) return null;
        if (!IsConfigured) throw new MetadataServiceException(MetadataFailureKind.NotConfigured);

        var lang = ResolveLanguageTag();
        var primary = await GetMovieCollectionCoreAsync(collectionId, lang, cancellationToken);
        if (!string.Equals(lang, "en-US", StringComparison.OrdinalIgnoreCase) &&
            (primary is null || primary.Parts.IsEmpty || string.IsNullOrWhiteSpace(primary.PosterReference)))
        {
            MovieCollectionMetadata? fallback = null;
            try
            {
                fallback = await GetMovieCollectionCoreAsync(collectionId, "en-US", cancellationToken);
            }
            catch (MetadataServiceException) when (primary is not null)
            {
                return primary;
            }
            if (primary is null) return fallback;
            if (fallback is not null)
            {
                return primary with
                {
                    Parts = primary.Parts.IsEmpty ? fallback.Parts : primary.Parts,
                    PosterReference = string.IsNullOrWhiteSpace(primary.PosterReference) ? fallback.PosterReference : primary.PosterReference
                };
            }
        }

        return primary;
    }

    private async Task<MovieCollectionMetadata?> GetMovieCollectionCoreAsync(int collectionId, string languageTag, CancellationToken cancellationToken)
    {
        try
        {
            var path = $"3/collection/{collectionId}?language={Uri.EscapeDataString(languageTag)}";
            using var response = await SendWithRetryAsync(HttpMethod.Get, path, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == HttpStatusCode.NotFound) return null;
                ThrowForStatus(response.StatusCode);
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var name = root.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(name)) return null;

            var poster = root.TryGetProperty("poster_path", out var pProp) ? pProp.GetString() : null;
            var parts = new List<MovieCollectionPart>();
            if (root.TryGetProperty("parts", out var partsElem) && partsElem.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in partsElem.EnumerateArray())
                {
                    if (!part.TryGetProperty("id", out var pidProp) || !pidProp.TryGetInt32(out var pid) || pid <= 0)
                        continue;
                    var pTitle = part.TryGetProperty("title", out var ptProp) ? ptProp.GetString() : null;
                    if (string.IsNullOrWhiteSpace(pTitle)) continue;

                    int? pYear = null;
                    if (part.TryGetProperty("release_date", out var relProp) && relProp.ValueKind == JsonValueKind.String)
                    {
                        var relDate = relProp.GetString();
                        if (!string.IsNullOrWhiteSpace(relDate) && relDate.Length >= 4 && int.TryParse(relDate[..4], out var y))
                            pYear = y;
                    }

                    var pPoster = part.TryGetProperty("poster_path", out var ppProp) ? ppProp.GetString() : null;
                    double? pRating = null;
                    if (part.TryGetProperty("vote_average", out var pvProp) && pvProp.TryGetDouble(out var d))
                        pRating = Math.Round(d, 1);

                    parts.Add(new MovieCollectionPart(pid, pTitle.Trim(), pYear, string.IsNullOrWhiteSpace(pPoster) ? null : pPoster, pRating));
                }
            }

            var orderedParts = parts
                .OrderBy(p => p.Year ?? int.MaxValue)
                .ThenBy(p => p.TmdbId)
                .ToImmutableArray();

            return new MovieCollectionMetadata(collectionId, name.Trim(), string.IsNullOrWhiteSpace(poster) ? null : poster, orderedParts);
        }
        catch (OperationCanceledException) { if (cancellationToken.IsCancellationRequested) throw; throw new MetadataServiceException(MetadataFailureKind.Timeout); }
        catch (MetadataServiceException) { throw; }
        catch (HttpRequestException) { throw new MetadataServiceException(MetadataFailureKind.Network); }
        catch (JsonException) { throw new MetadataServiceException(MetadataFailureKind.InvalidResponse); }
        catch
        {
            throw new MetadataServiceException(MetadataFailureKind.Api);
        }
    }

    public async Task<IReadOnlyList<TvCandidate>> SearchTvAsync(TvSearchQuery query, CancellationToken cancellationToken = default)
    {
        if (query == null || string.IsNullOrWhiteSpace(query.Title))
        {
            return [];
        }
        if (!IsConfigured) throw new MetadataServiceException(MetadataFailureKind.NotConfigured);

        try
        {
            var path = $"3/search/tv?query={Uri.EscapeDataString(query.Title.Trim())}&include_adult=false&language={Uri.EscapeDataString(ResolveLanguageTag())}";
            if (query.FirstAirYear.HasValue)
            {
                path += $"&first_air_date_year={query.FirstAirYear.Value}";
            }

            using var response = await SendWithRetryAsync(HttpMethod.Get, path, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == HttpStatusCode.NotFound) return [];
                ThrowForStatus(response.StatusCode);
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("results", out var resultsElem) || resultsElem.ValueKind != JsonValueKind.Array)
            {
                throw new MetadataServiceException(MetadataFailureKind.InvalidResponse);
            }

            var list = new List<TvCandidate>();
            foreach (var item in resultsElem.EnumerateArray())
            {
                if (TryParseTvCandidate(item) is { } candidate)
                {
                    list.Add(candidate);
                }
            }

            return list;
        }
        catch (OperationCanceledException) { if (cancellationToken.IsCancellationRequested) throw; throw new MetadataServiceException(MetadataFailureKind.Timeout); }
        catch (MetadataServiceException) { throw; }
        catch (HttpRequestException) { throw new MetadataServiceException(MetadataFailureKind.Network); }
        catch (JsonException) { throw new MetadataServiceException(MetadataFailureKind.InvalidResponse); }
        catch
        {
            throw new MetadataServiceException(MetadataFailureKind.Api);
        }
    }

    public async Task<ExternalIdLookupResult> FindByImdbIdAsync(string imdbId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(imdbId))
        {
            return new ExternalIdLookupResult([], []);
        }
        if (!IsConfigured) throw new MetadataServiceException(MetadataFailureKind.NotConfigured);

        try
        {
            var path = $"3/find/{Uri.EscapeDataString(imdbId.Trim())}?external_source=imdb_id&language={Uri.EscapeDataString(ResolveLanguageTag())}";
            using var response = await SendWithRetryAsync(HttpMethod.Get, path, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == HttpStatusCode.NotFound) return new ExternalIdLookupResult([], []);
                ThrowForStatus(response.StatusCode);
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(json);

            var movies = new List<MovieCandidate>();
            if (doc.RootElement.TryGetProperty("movie_results", out var movieElem) && movieElem.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in movieElem.EnumerateArray())
                {
                    if (TryParseMovieCandidate(item) is { } candidate)
                    {
                        movies.Add(candidate);
                    }
                }
            }

            var shows = new List<TvCandidate>();
            if (doc.RootElement.TryGetProperty("tv_results", out var tvElem) && tvElem.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in tvElem.EnumerateArray())
                {
                    if (TryParseTvCandidate(item) is { } candidate)
                    {
                        shows.Add(candidate);
                    }
                }
            }

            return new ExternalIdLookupResult(movies, shows);
        }
        catch (OperationCanceledException) { if (cancellationToken.IsCancellationRequested) throw; throw new MetadataServiceException(MetadataFailureKind.Timeout); }
        catch (MetadataServiceException) { throw; }
        catch (HttpRequestException) { throw new MetadataServiceException(MetadataFailureKind.Network); }
        catch (JsonException) { throw new MetadataServiceException(MetadataFailureKind.InvalidResponse); }
        catch
        {
            throw new MetadataServiceException(MetadataFailureKind.Api);
        }
    }

    private MovieCandidate? TryParseMovieCandidate(JsonElement item)
    {
        var id = item.TryGetProperty("id", out var idProp) ? idProp.ToString() : null;
        var title = item.TryGetProperty("title", out var titleProp) ? titleProp.GetString() : null;
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var origTitle = item.TryGetProperty("original_title", out var origProp) ? origProp.GetString() : null;
        int? year = ParseReleaseYear(item, "release_date");
        var overview = item.TryGetProperty("overview", out var ovProp) ? ovProp.GetString() : null;
        double? popularity = item.TryGetProperty("popularity", out var popularityProp) && popularityProp.TryGetDouble(out var popularityValue)
            ? popularityValue : null;
        double? rating = item.TryGetProperty("vote_average", out var voteProp) && voteProp.TryGetDouble(out var d)
            ? Math.Round(d, 1) : null;
        var poster = item.TryGetProperty("poster_path", out var pProp) ? pProp.GetString() : null;
        var backdrop = item.TryGetProperty("backdrop_path", out var bProp) ? bProp.GetString() : null;

        return new MovieCandidate(
            provider: ProviderName,
            externalId: id,
            title: title,
            originalTitle: origTitle,
            year: year,
            overview: overview,
            rating: rating,
            posterReference: poster,
            backdropReference: backdrop,
            popularity: popularity);
    }

    private TvCandidate? TryParseTvCandidate(JsonElement item)
    {
        var id = item.TryGetProperty("id", out var idProp) ? idProp.ToString() : null;
        var name = item.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var origName = item.TryGetProperty("original_name", out var origProp) ? origProp.GetString() : null;
        int? firstAirYear = ParseReleaseYear(item, "first_air_date");
        var overview = item.TryGetProperty("overview", out var ovProp) ? ovProp.GetString() : null;
        double? rating = item.TryGetProperty("vote_average", out var voteProp) && voteProp.TryGetDouble(out var d)
            ? Math.Round(d, 1) : null;
        var poster = item.TryGetProperty("poster_path", out var pProp) ? pProp.GetString() : null;
        var backdrop = item.TryGetProperty("backdrop_path", out var bProp) ? bProp.GetString() : null;
        double? popularity = item.TryGetProperty("popularity", out var popularityProp) && popularityProp.TryGetDouble(out var popularityValue)
            ? popularityValue : null;

        return new TvCandidate(
            Provider: ProviderName,
            ExternalId: id,
            Title: name,
            OriginalTitle: origName,
            FirstAirYear: firstAirYear,
            Overview: overview,
            Rating: rating,
            PosterReference: poster,
            BackdropReference: backdrop,
            Popularity: popularity);
    }

    private static int? ParseReleaseYear(JsonElement item, string propertyName)
    {
        if (item.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            var raw = prop.GetString();
            if (!string.IsNullOrWhiteSpace(raw) && raw.Length >= 4 && int.TryParse(raw[..4], out var y))
            {
                return y;
            }
        }
        return null;
    }

    public async Task<TvShowMetadata?> GetTvShowAsync(string externalId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(externalId))
        {
            return null;
        }
        if (!IsConfigured) throw new MetadataServiceException(MetadataFailureKind.NotConfigured);

        var lang = ResolveLanguageTag();
        var primary = await GetTvShowDetailsCoreAsync(externalId, lang, cancellationToken);
        if (!string.Equals(lang, "en-US", StringComparison.OrdinalIgnoreCase) &&
            (primary is null || string.IsNullOrWhiteSpace(primary.Overview)))
        {
            TvShowMetadata? fallback = null;
            try
            {
                fallback = await GetTvShowDetailsCoreAsync(externalId, "en-US", cancellationToken);
            }
            catch (MetadataServiceException) when (primary is not null)
            {
                return primary;
            }
            if (primary is null) return fallback;
            if (fallback is not null)
            {
                return new TvShowMetadata(
                    Provider: primary.Provider,
                    ExternalId: primary.ExternalId,
                    Title: primary.Title,
                    OriginalTitle: primary.OriginalTitle ?? fallback.OriginalTitle,
                    FirstAirYear: primary.FirstAirYear ?? fallback.FirstAirYear,
                    Overview: string.IsNullOrWhiteSpace(primary.Overview) ? fallback.Overview : primary.Overview,
                    Genres: primary.Genres.IsEmpty ? fallback.Genres : primary.Genres,
                    Rating: primary.Rating ?? fallback.Rating,
                    PosterReference: primary.PosterReference ?? fallback.PosterReference,
                    BackdropReference: primary.BackdropReference ?? fallback.BackdropReference,
                    Seasons: primary.Seasons.IsEmpty ? fallback.Seasons : primary.Seasons,
                    Tagline: string.IsNullOrWhiteSpace(primary.Tagline) ? fallback.Tagline : primary.Tagline,
                    EnglishText: MergeLocalizedEntry(
                        primary.EnglishText ?? new LocalizedMetadataEntry(null, null),
                        fallback.EnglishText ?? new LocalizedMetadataEntry(fallback.Title, fallback.Overview, fallback.Tagline)),
                    ArabicText: primary.ArabicText ?? new LocalizedMetadataEntry(primary.Title, primary.Overview, primary.Tagline),
                    OriginalLanguage: primary.OriginalLanguage ?? fallback.OriginalLanguage);
            }
        }

        return primary;
    }

    private async Task<TvShowMetadata?> GetTvShowDetailsCoreAsync(string externalId, string languageTag, CancellationToken cancellationToken)
    {
        try
        {
            var path = $"3/tv/{Uri.EscapeDataString(externalId.Trim())}?language={Uri.EscapeDataString(languageTag)}&append_to_response=translations";
            using var response = await SendWithRetryAsync(HttpMethod.Get, path, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == HttpStatusCode.NotFound) return null;
                ThrowForStatus(response.StatusCode);
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var id = root.TryGetProperty("id", out var idProp) ? idProp.ToString() : externalId;
            var name = root.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(name))
            {
                return null;
            }

            var origName = root.TryGetProperty("original_name", out var origProp) ? origProp.GetString() : null;
            int? firstAirYear = null;
            if (root.TryGetProperty("first_air_date", out var airProp) && airProp.ValueKind == JsonValueKind.String)
            {
                var airDate = airProp.GetString();
                if (!string.IsNullOrWhiteSpace(airDate) && airDate.Length >= 4 && int.TryParse(airDate[..4], out var y))
                {
                    firstAirYear = y;
                }
            }

            var overview = root.TryGetProperty("overview", out var ovProp) ? ovProp.GetString() : null;

            var genresBuilder = ImmutableArray.CreateBuilder<string>();
            if (root.TryGetProperty("genres", out var genresElem) && genresElem.ValueKind == JsonValueKind.Array)
            {
                foreach (var g in genresElem.EnumerateArray())
                {
                    if (g.TryGetProperty("name", out var gName) && !string.IsNullOrWhiteSpace(gName.GetString()))
                    {
                        genresBuilder.Add(gName.GetString()!.Trim());
                    }
                }
            }

            double? rating = null;
            if (root.TryGetProperty("vote_average", out var voteProp) && voteProp.TryGetDouble(out var d))
            {
                rating = Math.Round(d, 1);
            }

            var poster = root.TryGetProperty("poster_path", out var pProp) ? pProp.GetString() : null;
            var backdrop = root.TryGetProperty("backdrop_path", out var bProp) ? bProp.GetString() : null;
            var tagline = root.TryGetProperty("tagline", out var tagProp) ? tagProp.GetString() : null;

            var seasonsBuilder = ImmutableArray.CreateBuilder<TvSeasonMetadata>();
            if (root.TryGetProperty("seasons", out var seasonsElem) && seasonsElem.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in seasonsElem.EnumerateArray())
                {
                    int seasonNum = s.TryGetProperty("season_number", out var snProp) &&
                        snProp.ValueKind == JsonValueKind.Number &&
                        snProp.TryGetInt32(out var snVal)
                        ? snVal
                        : 0;
                    var sName = s.TryGetProperty("name", out var snmProp) ? snmProp.GetString() : null;
                    var sOverview = s.TryGetProperty("overview", out var soProp) ? soProp.GetString() : null;
                    var sPoster = s.TryGetProperty("poster_path", out var spProp) ? spProp.GetString() : null;
                    var sAirDate = s.TryGetProperty("air_date", out var saProp) ? saProp.GetString() : null;
                    var sId = s.TryGetProperty("id", out var sidProp) ? sidProp.ToString() : null;

                    seasonsBuilder.Add(new TvSeasonMetadata(
                        SeasonNumber: seasonNum,
                        Title: sName,
                        Overview: sOverview,
                        PosterReference: sPoster,
                        AirDate: sAirDate,
                        Episodes: ImmutableArray<TvEpisodeMetadata>.Empty,
                        ExternalId: sId));
                }
            }

            var (origLang, enText, arText) = ExtractBilingualTranslations(
                root,
                isMovie: false,
                requestLanguage: languageTag,
                primaryTitle: name,
                primaryOverview: overview,
                primaryTagline: string.IsNullOrWhiteSpace(tagline) ? null : tagline,
                collectionName: null);

            return new TvShowMetadata(
                Provider: ProviderName,
                ExternalId: id,
                Title: name,
                OriginalTitle: origName,
                FirstAirYear: firstAirYear,
                Overview: overview,
                Genres: genresBuilder.ToImmutable(),
                Rating: rating,
                PosterReference: poster,
                BackdropReference: backdrop,
                Seasons: seasonsBuilder.ToImmutable(),
                Tagline: string.IsNullOrWhiteSpace(tagline) ? null : tagline,
                EnglishText: enText,
                ArabicText: arText,
                OriginalLanguage: origLang);
        }
        catch (OperationCanceledException) { if (cancellationToken.IsCancellationRequested) throw; throw new MetadataServiceException(MetadataFailureKind.Timeout); }
        catch (MetadataServiceException) { throw; }
        catch (HttpRequestException) { throw new MetadataServiceException(MetadataFailureKind.Network); }
        catch (JsonException) { throw new MetadataServiceException(MetadataFailureKind.InvalidResponse); }
        catch
        {
            throw new MetadataServiceException(MetadataFailureKind.Api);
        }
    }

    public async Task<TvSeasonMetadata?> GetTvSeasonAsync(string showExternalId, int seasonNumber, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(showExternalId))
        {
            return null;
        }
        if (!IsConfigured) throw new MetadataServiceException(MetadataFailureKind.NotConfigured);

        var lang = ResolveLanguageTag();
        var primary = await GetTvSeasonCoreAsync(showExternalId, seasonNumber, lang, cancellationToken);
        if (!string.Equals(lang, "en-US", StringComparison.OrdinalIgnoreCase) &&
            (primary is null || string.IsNullOrWhiteSpace(primary.Overview) ||
             primary.Episodes.Any(e => string.IsNullOrWhiteSpace(e.Overview) || string.IsNullOrWhiteSpace(e.Title))))
        {
            TvSeasonMetadata? fallback = null;
            try
            {
                fallback = await GetTvSeasonCoreAsync(showExternalId, seasonNumber, "en-US", cancellationToken);
            }
            catch (MetadataServiceException) when (primary is not null)
            {
                return primary;
            }
            if (primary is null) return fallback;
            if (fallback is not null)
            {
                var fallbackByEp = new Dictionary<int, TvEpisodeMetadata>();
                foreach (var ep in fallback.Episodes)
                {
                    fallbackByEp.TryAdd(ep.EpisodeNumber, ep);
                }

                var mergedEpisodes = primary.Episodes.Select(ep =>
                {
                    fallbackByEp.TryGetValue(ep.EpisodeNumber, out var fb);
                    var arEp = new LocalizedMetadataEntry(ep.Title, ep.Overview);
                    var enEp = fb is not null ? new LocalizedMetadataEntry(fb.Title, fb.Overview) : null;
                    return ep with
                    {
                        Title = string.IsNullOrWhiteSpace(ep.Title) ? fb?.Title : ep.Title,
                        Overview = string.IsNullOrWhiteSpace(ep.Overview) ? fb?.Overview : ep.Overview,
                        ArabicText = arEp,
                        EnglishText = enEp
                    };
                }).ToImmutableArray();

                return primary with
                {
                    Title = string.IsNullOrWhiteSpace(primary.Title) ? fallback.Title : primary.Title,
                    Overview = string.IsNullOrWhiteSpace(primary.Overview) ? fallback.Overview : primary.Overview,
                    Episodes = mergedEpisodes.IsEmpty ? fallback.Episodes : mergedEpisodes,
                    ArabicText = new LocalizedMetadataEntry(primary.Title, primary.Overview),
                    EnglishText = new LocalizedMetadataEntry(fallback.Title, fallback.Overview)
                };
            }
        }

        return primary;
    }

    private async Task<TvSeasonMetadata?> GetTvSeasonCoreAsync(string showExternalId, int seasonNumber, string languageTag, CancellationToken cancellationToken)
    {
        try
        {
            var path = $"3/tv/{Uri.EscapeDataString(showExternalId.Trim())}/season/{seasonNumber}?language={Uri.EscapeDataString(languageTag)}";
            using var response = await SendWithRetryAsync(HttpMethod.Get, path, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == HttpStatusCode.NotFound) return null;
                ThrowForStatus(response.StatusCode);
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var seasonNum = root.TryGetProperty("season_number", out var snProp) &&
                snProp.ValueKind == JsonValueKind.Number &&
                snProp.TryGetInt32(out var snVal)
                ? snVal
                : seasonNumber;
            var sName = root.TryGetProperty("name", out var snmProp) ? snmProp.GetString() : null;
            var sOverview = root.TryGetProperty("overview", out var soProp) ? soProp.GetString() : null;
            var sPoster = root.TryGetProperty("poster_path", out var spProp) ? spProp.GetString() : null;
            var sAirDate = root.TryGetProperty("air_date", out var saProp) ? saProp.GetString() : null;
            var sId = root.TryGetProperty("id", out var sidProp) ? sidProp.ToString() : null;

            var episodesBuilder = ImmutableArray.CreateBuilder<TvEpisodeMetadata>();
            if (root.TryGetProperty("episodes", out var episodesElem) && episodesElem.ValueKind == JsonValueKind.Array)
            {
                foreach (var ep in episodesElem.EnumerateArray())
                {
                    int epNum = ep.TryGetProperty("episode_number", out var epnProp) &&
                        epnProp.ValueKind == JsonValueKind.Number &&
                        epnProp.TryGetInt32(out var epnVal)
                        ? epnVal
                        : 0;
                    var epTitle = ep.TryGetProperty("name", out var eptProp) ? eptProp.GetString() : null;
                    var epOverview = ep.TryGetProperty("overview", out var epoProp) ? epoProp.GetString() : null;
                    int? runtime = null;
                    if (ep.TryGetProperty("runtime", out var eprProp) && eprProp.ValueKind == JsonValueKind.Number && eprProp.TryGetInt32(out var rtVal) && rtVal > 0)
                    {
                        runtime = rtVal;
                    }
                    var epAirDate = ep.TryGetProperty("air_date", out var epaProp) ? epaProp.GetString() : null;
                    double? epRating = null;
                    if (ep.TryGetProperty("vote_average", out var epvProp) && epvProp.TryGetDouble(out var dVal))
                    {
                        epRating = Math.Round(dVal, 1);
                    }
                    var stillPath = ep.TryGetProperty("still_path", out var epsProp) ? epsProp.GetString() : null;
                    var epId = ep.TryGetProperty("id", out var epidProp) ? epidProp.ToString() : null;

                    var epEntry = new LocalizedMetadataEntry(epTitle, epOverview);
                    var isEpArabic = languageTag.StartsWith("ar", StringComparison.OrdinalIgnoreCase);

                    episodesBuilder.Add(new TvEpisodeMetadata(
                        EpisodeNumber: epNum,
                        Title: epTitle,
                        Overview: epOverview,
                        RuntimeMinutes: runtime,
                        AirDate: epAirDate,
                        Rating: epRating,
                        StillReference: stillPath,
                        ExternalId: epId,
                        EnglishText: isEpArabic ? null : epEntry,
                        ArabicText: isEpArabic ? epEntry : null));
                }
            }

            var seasonEntry = new LocalizedMetadataEntry(sName, sOverview);
            var isSeasonArabic = languageTag.StartsWith("ar", StringComparison.OrdinalIgnoreCase);

            return new TvSeasonMetadata(
                SeasonNumber: seasonNum,
                Title: sName,
                Overview: sOverview,
                PosterReference: sPoster,
                AirDate: sAirDate,
                Episodes: episodesBuilder.ToImmutable(),
                ExternalId: sId,
                EnglishText: isSeasonArabic ? null : seasonEntry,
                ArabicText: isSeasonArabic ? seasonEntry : null);
        }
        catch (OperationCanceledException) { if (cancellationToken.IsCancellationRequested) throw; throw new MetadataServiceException(MetadataFailureKind.Timeout); }
        catch (MetadataServiceException) { throw; }
        catch (HttpRequestException) { throw new MetadataServiceException(MetadataFailureKind.Network); }
        catch (JsonException) { throw new MetadataServiceException(MetadataFailureKind.InvalidResponse); }
        catch
        {
            throw new MetadataServiceException(MetadataFailureKind.Api);
        }
    }

    public IReadOnlyList<MovieCandidate> Search(MovieSearchQuery query) =>
        SearchMoviesAsync(query).ConfigureAwait(false).GetAwaiter().GetResult();

    public MovieMetadata? GetMovie(string externalId) =>
        GetMovieAsync(externalId).ConfigureAwait(false).GetAwaiter().GetResult();

    private static void ThrowForStatus(HttpStatusCode statusCode)
    {
        var kind = FailureKindForStatus(statusCode);
        throw new MetadataServiceException(kind);
    }

    private static MetadataFailureKind FailureKindForStatus(HttpStatusCode statusCode) => statusCode switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => MetadataFailureKind.Authentication,
        HttpStatusCode.TooManyRequests => MetadataFailureKind.RateLimited,
        HttpStatusCode.NotFound => MetadataFailureKind.NotFound,
        _ => MetadataFailureKind.Api
    };

    private async Task<HttpResponseMessage> SendWithRetryAsync(HttpMethod method, string relativePath, CancellationToken cancellationToken, string? tokenOverride = null, bool reportAuthentication = true)
    {
        var token = tokenOverride ?? _tokenProvider()?.Trim();
        using var request = CreateRequest(method, relativePath, token);
        var response = await _httpClient.SendAsync(request, cancellationToken);
        if (reportAuthentication && token is not null)
        {
            if ((int)response.StatusCode is 401 or 403) _authenticationResult?.Invoke(token, false);
            else if ((int)response.StatusCode is >= 200 and < 300) _authenticationResult?.Invoke(token, true);
        }

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var delay = TimeSpan.FromSeconds(1);
            if (response.Headers.RetryAfter?.Delta is { } delta)
            {
                delay = delta;
            }
            else if (response.Headers.RetryAfter?.Date is { } date)
            {
                var diff = date - DateTimeOffset.UtcNow;
                delay = diff > TimeSpan.Zero ? diff : TimeSpan.Zero;
            }

            if (delay > TimeSpan.FromSeconds(2))
            {
                delay = TimeSpan.FromSeconds(2);
            }
            else if (delay < TimeSpan.Zero)
            {
                delay = TimeSpan.Zero;
            }

            response.Dispose();
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, cancellationToken);
            }

            using var retryRequest = CreateRequest(method, relativePath, token);
            response = await _httpClient.SendAsync(retryRequest, cancellationToken);
            if (reportAuthentication && token is not null)
            {
                if ((int)response.StatusCode is 401 or 403) _authenticationResult?.Invoke(token, false);
                else if ((int)response.StatusCode is >= 200 and < 300) _authenticationResult?.Invoke(token, true);
            }
        }

        return response;
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string relativePath, string? token = null)
    {
        token = token?.Trim();
        var baseUri = new Uri(_baseUrl.TrimEnd('/') + "/");
        var cleanPath = relativePath.TrimStart('/');

        bool is32Hex = Is32CharHex(token);

        string requestPath;
        if (is32Hex)
        {
            var sep = cleanPath.Contains('?') ? "&" : "?";
            requestPath = $"{cleanPath}{sep}api_key={Uri.EscapeDataString(token!)}";
        }
        else
        {
            requestPath = cleanPath;
        }

        var fullUri = new Uri(baseUri, requestPath);
        var request = new HttpRequestMessage(method, fullUri);

        if (!string.IsNullOrEmpty(token) && !is32Hex)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    private static bool Is32CharHex(string? token) =>
        !string.IsNullOrEmpty(token) &&
        token.Length == 32 &&
        token.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'));

    public async Task<string?> GetImdbIdAsync(string mediaType, string externalId, int? season = null, int? episode = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(externalId)) return null;
        var trimmed = externalId.Trim();
        if (trimmed.StartsWith("tt", StringComparison.OrdinalIgnoreCase)) return trimmed;
        if (!IsConfigured) return null;

        try
        {
            string path;
            if (string.Equals(mediaType, "tv", StringComparison.OrdinalIgnoreCase))
            {
                if (season.HasValue && episode.HasValue)
                {
                    path = $"3/tv/{Uri.EscapeDataString(trimmed)}/season/{season.Value}/episode/{episode.Value}/external_ids";
                    using var epResp = await SendWithRetryAsync(HttpMethod.Get, path, cancellationToken);
                    if (epResp.IsSuccessStatusCode)
                    {
                        var epJson = await epResp.Content.ReadAsStringAsync(cancellationToken);
                        using var epDoc = JsonDocument.Parse(epJson);
                        if (epDoc.RootElement.TryGetProperty("imdb_id", out var epImdb) && epImdb.ValueKind == JsonValueKind.String)
                        {
                            var val = epImdb.GetString();
                            if (!string.IsNullOrWhiteSpace(val)) return val.Trim();
                        }
                    }
                }
                path = $"3/tv/{Uri.EscapeDataString(trimmed)}/external_ids";
            }
            else
            {
                path = $"3/movie/{Uri.EscapeDataString(trimmed)}/external_ids";
            }

            using var response = await SendWithRetryAsync(HttpMethod.Get, path, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("imdb_id", out var imdbProp) && imdbProp.ValueKind == JsonValueKind.String)
            {
                var val = imdbProp.GetString();
                return string.IsNullOrWhiteSpace(val) ? null : val.Trim();
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static (string? OriginalLanguage, LocalizedMetadataEntry? English, LocalizedMetadataEntry? Arabic)
        ExtractBilingualTranslations(
            JsonElement root,
            bool isMovie,
            string requestLanguage,
            string? primaryTitle,
            string? primaryOverview,
            string? primaryTagline,
            string? collectionName)
    {
        var originalLanguage = root.TryGetProperty("original_language", out var origLangProp) && origLangProp.ValueKind == JsonValueKind.String
            ? origLangProp.GetString()?.Trim()
            : null;

        LocalizedMetadataEntry? english = null;
        LocalizedMetadataEntry? arabic = null;
        var titleField = isMovie ? "title" : "name";

        if (root.TryGetProperty("translations", out var translationsObj)
            && translationsObj.ValueKind == JsonValueKind.Object
            && translationsObj.TryGetProperty("translations", out var items)
            && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                if (!item.TryGetProperty("iso_639_1", out var isoProp) || isoProp.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var iso = isoProp.GetString();
                if (!string.Equals(iso, "en", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(iso, "ar", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!item.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var tTitle = data.TryGetProperty(titleField, out var tp) && tp.ValueKind == JsonValueKind.String ? tp.GetString()?.Trim() : null;
                var tOverview = data.TryGetProperty("overview", out var op) && op.ValueKind == JsonValueKind.String ? op.GetString()?.Trim() : null;
                var tTagline = data.TryGetProperty("tagline", out var tgp) && tgp.ValueKind == JsonValueKind.String ? tgp.GetString()?.Trim() : null;

                if (string.IsNullOrWhiteSpace(tTitle) && string.IsNullOrWhiteSpace(tOverview) && string.IsNullOrWhiteSpace(tTagline))
                {
                    continue;
                }

                var entry = new LocalizedMetadataEntry(
                    string.IsNullOrWhiteSpace(tTitle) ? null : tTitle,
                    string.IsNullOrWhiteSpace(tOverview) ? null : tOverview,
                    string.IsNullOrWhiteSpace(tTagline) ? null : tTagline,
                    null);

                if (string.Equals(iso, "en", StringComparison.OrdinalIgnoreCase))
                {
                    english ??= entry;
                }
                else
                {
                    arabic ??= entry;
                }
            }
        }

        var isArabicRequest = requestLanguage.StartsWith("ar", StringComparison.OrdinalIgnoreCase);
        var primaryEntry = new LocalizedMetadataEntry(primaryTitle, primaryOverview, primaryTagline, collectionName);
        if (isArabicRequest)
        {
            arabic = MergeLocalizedEntry(primaryEntry, arabic);
        }
        else
        {
            english = MergeLocalizedEntry(primaryEntry, english);
        }

        // TMDB's translations array frequently leaves data.title/name blank for original_language == "en"
        // because the English title lives in original_title/original_name.
        if (string.Equals(originalLanguage, "en", StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrWhiteSpace(english?.Title))
        {
            var origTitleField = isMovie ? "original_title" : "original_name";
            var origTitle = root.TryGetProperty(origTitleField, out var origTitleProp) && origTitleProp.ValueKind == JsonValueKind.String
                ? origTitleProp.GetString()?.Trim()
                : null;
            if (!string.IsNullOrWhiteSpace(origTitle))
            {
                english = MergeLocalizedEntry(
                    english ?? new LocalizedMetadataEntry(origTitle, null),
                    new LocalizedMetadataEntry(origTitle, null));
            }
        }

        return (originalLanguage, english, arabic);
    }

    private static LocalizedMetadataEntry MergeLocalizedEntry(LocalizedMetadataEntry preferred, LocalizedMetadataEntry? secondary)
    {
        if (secondary is null) return preferred;
        return new LocalizedMetadataEntry(
            string.IsNullOrWhiteSpace(preferred.Title) ? secondary.Title : preferred.Title,
            string.IsNullOrWhiteSpace(preferred.Overview) ? secondary.Overview : preferred.Overview,
            string.IsNullOrWhiteSpace(preferred.Tagline) ? secondary.Tagline : preferred.Tagline,
            string.IsNullOrWhiteSpace(preferred.CollectionName) ? secondary.CollectionName : preferred.CollectionName);
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
