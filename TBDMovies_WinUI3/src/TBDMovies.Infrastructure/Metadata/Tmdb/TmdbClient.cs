using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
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
    private readonly Action<string, bool>? _authenticationResult;
    private readonly Func<string> _languageProvider;

    // Audit 2026-12-26 C-M4: bound concurrent sends (callers include CSV import
    // at up to 3 calls/row and unbounded import/refresh paths) and mirror the
    // Trakt 429 policy instead of retrying early inside Retry-After.
    private readonly SemaphoreSlim _sendGate = new(4, 4);
    private const int MaxRateLimitRetries = 2;
    private static readonly TimeSpan MaxRateLimitDelay = TimeSpan.FromSeconds(10);

    public string ProviderName => "TMDB";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_tokenProvider());

    public TmdbClient(
        Func<string?> tokenProvider,
        HttpClient? httpClient = null,
        string baseUrl = "https://api.themoviedb.org/",
        Action<string, bool>? authenticationResult = null,
        Func<string>? languageProvider = null)
    {
        _tokenProvider = tokenProvider ?? throw new ArgumentNullException(nameof(tokenProvider));
        // Audit 2026-12-30 L6: mirror SubDlClient — the TMDB credential
        // (Bearer token or api_key) must never travel to a cleartext or
        // userinfo-bearing base URL if a future caller/settings knob
        // supplies one. Null/blank keeps the default, as before.
        var candidateBase = string.IsNullOrWhiteSpace(baseUrl) ? "https://api.themoviedb.org/" : baseUrl.Trim();
        if (!Uri.TryCreate(candidateBase, UriKind.Absolute, out var baseUri) ||
            !string.Equals(baseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(baseUri.UserInfo) ||
            // Review S7: reject hostless (https:foo) and query/fragment
            // bases, which only fail later at request construction.
            string.IsNullOrEmpty(baseUri.Host) ||
            !string.IsNullOrEmpty(baseUri.Query) ||
            !string.IsNullOrEmpty(baseUri.Fragment))
        {
            throw new ArgumentException("TMDB base URL must be a valid HTTPS URL.", nameof(baseUrl));
        }

        _baseUrl = candidateBase;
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

            using var response = await SendWithRetryAsync(HttpMethod.Get, "3/authentication", cts.Token).ConfigureAwait(false);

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
            using var response = await SendWithRetryAsync(HttpMethod.Get, "3/authentication", cts.Token, candidate.Trim(), false).ConfigureAwait(false);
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

            using var response = await SendWithRetryAsync(HttpMethod.Get, path, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == HttpStatusCode.NotFound) return [];
                ThrowForStatus(response.StatusCode);
            }

            var json = await ReadBoundedStringAsync(response, cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!TryGetProperty(doc.RootElement, "results", out var resultsElem) || resultsElem.ValueKind != JsonValueKind.Array)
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
        var primary = await GetMovieDetailsCoreAsync(externalId, lang, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(lang, "en-US", StringComparison.OrdinalIgnoreCase) &&
            (primary is null || string.IsNullOrWhiteSpace(primary.Overview)))
        {
            MovieMetadata? fallback = null;
            try
            {
                fallback = await GetMovieDetailsCoreAsync(externalId, "en-US", cancellationToken).ConfigureAwait(false);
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
            using var response = await SendWithRetryAsync(HttpMethod.Get, path, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == HttpStatusCode.NotFound) return null;
                ThrowForStatus(response.StatusCode);
            }

            var json = await ReadBoundedStringAsync(response, cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var id = TryGetIdString(root, "id") ?? externalId;
            var title = TryGetString(root, "title");
            if (string.IsNullOrWhiteSpace(title))
            {
                return null;
            }

            var origTitle = TryGetString(root, "original_title");
            int? year = ParseReleaseYear(root, "release_date");
            var overview = TryGetString(root, "overview");

            var genresBuilder = ImmutableArray.CreateBuilder<string>();
            if (TryGetProperty(root, "genres", out var genresElem) && genresElem.ValueKind == JsonValueKind.Array)
            {
                foreach (var g in genresElem.EnumerateArray())
                {
                    var genreName = TryGetString(g, "name");
                    if (!string.IsNullOrWhiteSpace(genreName))
                    {
                        genresBuilder.Add(genreName.Trim());
                    }
                }
            }

            int? runtime = TryGetInt32(root, "runtime") is { } rt && rt > 0 ? rt : null;
            double? rating = TryGetDouble(root, "vote_average") is { } d ? Math.Round(d, 1) : null;

            var poster = TryGetString(root, "poster_path");
            var backdrop = TryGetString(root, "backdrop_path");
            var tagline = TryGetString(root, "tagline");

            int? collectionId = null;
            string? collectionName = null;
            if (TryGetProperty(root, "belongs_to_collection", out var colElem) && colElem.ValueKind == JsonValueKind.Object)
            {
                if (TryGetInt32(colElem, "id") is { } cid && cid > 0)
                {
                    collectionId = cid;
                }
                var cname = TryGetString(colElem, "name");
                if (!string.IsNullOrWhiteSpace(cname)) collectionName = cname.Trim();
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
        var primary = await GetMovieCollectionCoreAsync(collectionId, lang, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(lang, "en-US", StringComparison.OrdinalIgnoreCase) &&
            (primary is null || primary.Parts.IsEmpty || string.IsNullOrWhiteSpace(primary.PosterReference)))
        {
            MovieCollectionMetadata? fallback = null;
            try
            {
                fallback = await GetMovieCollectionCoreAsync(collectionId, "en-US", cancellationToken).ConfigureAwait(false);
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
            using var response = await SendWithRetryAsync(HttpMethod.Get, path, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == HttpStatusCode.NotFound) return null;
                ThrowForStatus(response.StatusCode);
            }

            var json = await ReadBoundedStringAsync(response, cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var name = TryGetString(root, "name");
            if (string.IsNullOrWhiteSpace(name)) return null;

            var poster = TryGetString(root, "poster_path");
            var parts = new List<MovieCollectionPart>();
            if (TryGetProperty(root, "parts", out var partsElem) && partsElem.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in partsElem.EnumerateArray())
                {
                    if (TryGetInt32(part, "id") is not { } pid || pid <= 0)
                        continue;
                    var pTitle = TryGetString(part, "title");
                    if (string.IsNullOrWhiteSpace(pTitle)) continue;

                    int? pYear = ParseReleaseYear(part, "release_date");
                    var pPoster = TryGetString(part, "poster_path");
                    double? pRating = TryGetDouble(part, "vote_average") is { } d ? Math.Round(d, 1) : null;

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

            using var response = await SendWithRetryAsync(HttpMethod.Get, path, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == HttpStatusCode.NotFound) return [];
                ThrowForStatus(response.StatusCode);
            }

            var json = await ReadBoundedStringAsync(response, cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!TryGetProperty(doc.RootElement, "results", out var resultsElem) || resultsElem.ValueKind != JsonValueKind.Array)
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
            using var response = await SendWithRetryAsync(HttpMethod.Get, path, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == HttpStatusCode.NotFound) return new ExternalIdLookupResult([], []);
                ThrowForStatus(response.StatusCode);
            }

            var json = await ReadBoundedStringAsync(response, cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);

            var movies = new List<MovieCandidate>();
            if (TryGetProperty(doc.RootElement, "movie_results", out var movieElem) && movieElem.ValueKind == JsonValueKind.Array)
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
            if (TryGetProperty(doc.RootElement, "tv_results", out var tvElem) && tvElem.ValueKind == JsonValueKind.Array)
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
        if (item.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var id = TryGetIdString(item, "id");
        var title = TryGetString(item, "title");
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var origTitle = TryGetString(item, "original_title");
        int? year = ParseReleaseYear(item, "release_date");
        var overview = TryGetString(item, "overview");
        double? popularity = TryGetDouble(item, "popularity");
        double? rating = TryGetDouble(item, "vote_average") is { } d ? Math.Round(d, 1) : null;
        var poster = TryGetString(item, "poster_path");
        var backdrop = TryGetString(item, "backdrop_path");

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
        if (item.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var id = TryGetIdString(item, "id");
        var name = TryGetString(item, "name");
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var origName = TryGetString(item, "original_name");
        int? firstAirYear = ParseReleaseYear(item, "first_air_date");
        var overview = TryGetString(item, "overview");
        double? rating = TryGetDouble(item, "vote_average") is { } d ? Math.Round(d, 1) : null;
        var poster = TryGetString(item, "poster_path");
        var backdrop = TryGetString(item, "backdrop_path");
        double? popularity = TryGetDouble(item, "popularity");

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
        var raw = TryGetString(item, propertyName);
        if (!string.IsNullOrWhiteSpace(raw) && raw.Length >= 4 && int.TryParse(raw[..4], out var y))
        {
            return y;
        }

        return null;
    }

    private static bool TryGetProperty(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(propertyName, out value))
        {
            return true;
        }

        value = default;
        return false;
    }

    private static string? TryGetString(JsonElement element, string propertyName)
    {
        return TryGetProperty(element, propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
    }

    private static int? TryGetInt32(JsonElement element, string propertyName)
    {
        return TryGetProperty(element, propertyName, out var prop) &&
               prop.ValueKind == JsonValueKind.Number &&
               prop.TryGetInt32(out var value)
            ? value
            : null;
    }

    private static double? TryGetDouble(JsonElement element, string propertyName)
    {
        return TryGetProperty(element, propertyName, out var prop) &&
               prop.ValueKind == JsonValueKind.Number &&
               prop.TryGetDouble(out var value)
            ? value
            : null;
    }

    private static string? TryGetIdString(JsonElement element, string propertyName)
    {
        if (!TryGetProperty(element, propertyName, out var prop))
        {
            return null;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.Number => prop.GetRawText(),
            JsonValueKind.String => prop.GetString(),
            _ => null
        };
    }

    public async Task<TvShowMetadata?> GetTvShowAsync(string externalId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(externalId))
        {
            return null;
        }
        if (!IsConfigured) throw new MetadataServiceException(MetadataFailureKind.NotConfigured);

        var lang = ResolveLanguageTag();
        var primary = await GetTvShowDetailsCoreAsync(externalId, lang, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(lang, "en-US", StringComparison.OrdinalIgnoreCase) &&
            (primary is null || string.IsNullOrWhiteSpace(primary.Overview)))
        {
            TvShowMetadata? fallback = null;
            try
            {
                fallback = await GetTvShowDetailsCoreAsync(externalId, "en-US", cancellationToken).ConfigureAwait(false);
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
            using var response = await SendWithRetryAsync(HttpMethod.Get, path, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == HttpStatusCode.NotFound) return null;
                ThrowForStatus(response.StatusCode);
            }

            var json = await ReadBoundedStringAsync(response, cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var id = TryGetIdString(root, "id") ?? externalId;
            var name = TryGetString(root, "name");
            if (string.IsNullOrWhiteSpace(name))
            {
                return null;
            }

            var origName = TryGetString(root, "original_name");
            int? firstAirYear = ParseReleaseYear(root, "first_air_date");
            var overview = TryGetString(root, "overview");

            var genresBuilder = ImmutableArray.CreateBuilder<string>();
            if (TryGetProperty(root, "genres", out var genresElem) && genresElem.ValueKind == JsonValueKind.Array)
            {
                foreach (var g in genresElem.EnumerateArray())
                {
                    var genreName = TryGetString(g, "name");
                    if (!string.IsNullOrWhiteSpace(genreName))
                    {
                        genresBuilder.Add(genreName.Trim());
                    }
                }
            }

            double? rating = TryGetDouble(root, "vote_average") is { } d ? Math.Round(d, 1) : null;

            var poster = TryGetString(root, "poster_path");
            var backdrop = TryGetString(root, "backdrop_path");
            var tagline = TryGetString(root, "tagline");

            var seasonsBuilder = ImmutableArray.CreateBuilder<TvSeasonMetadata>();
            if (TryGetProperty(root, "seasons", out var seasonsElem) && seasonsElem.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in seasonsElem.EnumerateArray())
                {
                    if (s.ValueKind != JsonValueKind.Object) continue;

                    int seasonNum = TryGetInt32(s, "season_number") ?? 0;
                    var sName = TryGetString(s, "name");
                    var sOverview = TryGetString(s, "overview");
                    var sPoster = TryGetString(s, "poster_path");
                    var sAirDate = TryGetString(s, "air_date");
                    var sId = TryGetIdString(s, "id");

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
        var primary = await GetTvSeasonCoreAsync(showExternalId, seasonNumber, lang, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(lang, "en-US", StringComparison.OrdinalIgnoreCase) &&
            (primary is null || string.IsNullOrWhiteSpace(primary.Overview) ||
             primary.Episodes.Any(e => string.IsNullOrWhiteSpace(e.Overview) || string.IsNullOrWhiteSpace(e.Title))))
        {
            TvSeasonMetadata? fallback = null;
            try
            {
                fallback = await GetTvSeasonCoreAsync(showExternalId, seasonNumber, "en-US", cancellationToken).ConfigureAwait(false);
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
            using var response = await SendWithRetryAsync(HttpMethod.Get, path, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode == HttpStatusCode.NotFound) return null;
                ThrowForStatus(response.StatusCode);
            }

            var json = await ReadBoundedStringAsync(response, cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var seasonNum = TryGetInt32(root, "season_number") ?? seasonNumber;
            var sName = TryGetString(root, "name");
            var sOverview = TryGetString(root, "overview");
            var sPoster = TryGetString(root, "poster_path");
            var sAirDate = TryGetString(root, "air_date");
            var sId = TryGetIdString(root, "id");

            var episodesBuilder = ImmutableArray.CreateBuilder<TvEpisodeMetadata>();
            if (TryGetProperty(root, "episodes", out var episodesElem) && episodesElem.ValueKind == JsonValueKind.Array)
            {
                foreach (var ep in episodesElem.EnumerateArray())
                {
                    if (ep.ValueKind != JsonValueKind.Object) continue;

                    int epNum = TryGetInt32(ep, "episode_number") ?? 0;
                    var epTitle = TryGetString(ep, "name");
                    var epOverview = TryGetString(ep, "overview");
                    int? runtime = TryGetInt32(ep, "runtime") is { } rtVal && rtVal > 0 ? rtVal : null;
                    var epAirDate = TryGetString(ep, "air_date");
                    double? epRating = TryGetDouble(ep, "vote_average") is { } dVal ? Math.Round(dVal, 1) : null;
                    var stillPath = TryGetString(ep, "still_path");
                    var epId = TryGetIdString(ep, "id");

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
        Task.Run(() => SearchMoviesAsync(query)).GetAwaiter().GetResult();

    public MovieMetadata? GetMovie(string externalId) =>
        Task.Run(() => GetMovieAsync(externalId)).GetAwaiter().GetResult();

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

    // Largest legitimate TMDB JSON payloads (TV details with translations/credits appended)
    // are a few MB; anything past this is a broken or hostile endpoint, not metadata.
    private const int MaxResponseBytes = 10 * 1024 * 1024;

    /// <summary>
    /// Reads a response body as a string with a hard byte cap. Sends use
    /// <see cref="HttpCompletionOption.ResponseHeadersRead" />, so without this the body
    /// would be buffered unbounded (HttpClient's default buffer limit is ~2 GB) and the
    /// 10 s timeout would bound duration, not bytes. Overflow is an invalid response.
    /// </summary>
    private async Task<string> ReadBoundedStringAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var declaredLength = response.Content.Headers.ContentLength;
        if (declaredLength is > MaxResponseBytes)
        {
            throw new MetadataServiceException(MetadataFailureKind.InvalidResponse);
        }

        // ResponseHeadersRead takes the body outside HttpClient.Timeout's buffering window,
        // so re-apply that timeout to the read itself; a slow drip must not hold the call
        // open past it. Callers map a non-caller cancellation to MetadataFailureKind.Timeout.
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (_httpClient.Timeout != Timeout.InfiniteTimeSpan)
        {
            timeoutCts.CancelAfter(_httpClient.Timeout);
        }

        using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk.AsMemory(), timeoutCts.Token).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes)
            {
                throw new MetadataServiceException(MetadataFailureKind.InvalidResponse);
            }

            buffer.Write(chunk, 0, read);
        }

        return DecodeResponseBody(buffer.ToArray(), response.Content.Headers.ContentType?.CharSet);
    }

    private static string DecodeResponseBody(byte[] bytes, string? charSet)
    {
        // Preserve ReadAsStringAsync semantics: honor the declared charset, else UTF-8
        // (with BOM detection). An unknown charset is an invalid response, not a guess.
        if (!string.IsNullOrWhiteSpace(charSet))
        {
            try
            {
                return Encoding.GetEncoding(charSet.Trim('"')).GetString(bytes);
            }
            catch (ArgumentException)
            {
                throw new MetadataServiceException(MetadataFailureKind.InvalidResponse);
            }
        }

        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private async Task<HttpResponseMessage> SendWithRetryAsync(HttpMethod method, string relativePath, CancellationToken cancellationToken, string? tokenOverride = null, bool reportAuthentication = true)
    {
        var token = tokenOverride ?? _tokenProvider()?.Trim();

        for (var attempt = 0; ; attempt++)
        {
            HttpResponseMessage response;
            await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                using var request = CreateRequest(method, relativePath, token);
                response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _sendGate.Release();
            }

            if (reportAuthentication && token is not null)
            {
                if ((int)response.StatusCode is 401 or 403) _authenticationResult?.Invoke(token, false);
                else if ((int)response.StatusCode is >= 200 and < 300) _authenticationResult?.Invoke(token, true);
            }

            if (response.StatusCode != HttpStatusCode.TooManyRequests || attempt >= MaxRateLimitRetries)
            {
                return response;
            }

            var delay = CalculateRetryDelay(response.Headers.RetryAfter, attempt);
            if (delay > MaxRateLimitDelay)
            {
                // Fail closed like Trakt (C-M4): never shorten the server's
                // Retry-After wait to retry early. Returning the 429 response
                // preserves the existing caller contract (mapped to
                // MetadataFailureKind.RateLimited by ThrowForStatus).
                return response;
            }

            response.Dispose();
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Mirrors TraktDataClient.CalculateRetryDelay: honor Retry-After (delta or
    /// date), exponential fallback (1s, 2s) when absent, plus jitter so
    /// concurrent callers do not retry in lockstep. Jitter never pushes an
    /// otherwise-allowed wait past the cap; a server wait above the cap is
    /// returned as-is so the caller fails instead of retrying early.
    /// </summary>
    private static TimeSpan CalculateRetryDelay(RetryConditionHeaderValue? retryAfter, int attempt)
    {
        TimeSpan delay;
        if (retryAfter?.Delta is { } delta)
        {
            delay = delta;
        }
        else if (retryAfter?.Date is { } date)
        {
            delay = date - DateTimeOffset.UtcNow;
        }
        else
        {
            delay = TimeSpan.FromSeconds(Math.Pow(2, attempt));
        }

        if (delay < TimeSpan.Zero)
        {
            delay = TimeSpan.Zero;
        }

        if (delay > MaxRateLimitDelay) return delay;
        var jitter = TimeSpan.FromMilliseconds(Random.Shared.Next(50, 250));
        var remaining = MaxRateLimitDelay - delay;
        return delay + (jitter < remaining ? jitter : remaining);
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

    /// <summary>
    /// Resolves the IMDb id for a TMDB id, or null when TMDB has none (404 / no imdb_id).
    /// Cancellation, a dead token, and transport failures are NOT "no id": they throw
    /// (<see cref="OperationCanceledException" /> / <see cref="MetadataServiceException" />)
    /// so callers do not proceed on wrong identity assumptions. Callers that prefer a
    /// fallback catch and substitute, as SubtitleDialog does.
    /// </summary>
    public async Task<string?> GetImdbIdAsync(string mediaType, string externalId, int? season = null, int? episode = null, CancellationToken cancellationToken = default)
    {
        if (season is < 0) throw new ArgumentOutOfRangeException(nameof(season), "season must be >= 0");
        if (episode is <= 0) throw new ArgumentOutOfRangeException(nameof(episode), "episode must be > 0");
        if (string.IsNullOrWhiteSpace(externalId)) return null;
        var trimmed = externalId.Trim();
        if (trimmed.StartsWith("tt", StringComparison.OrdinalIgnoreCase)) return trimmed;
        if (!IsConfigured) throw new MetadataServiceException(MetadataFailureKind.NotConfigured);

        try
        {
            string path;
            if (string.Equals(mediaType, "tv", StringComparison.OrdinalIgnoreCase))
            {
                if (season.HasValue && episode.HasValue)
                {
                    path = $"3/tv/{Uri.EscapeDataString(trimmed)}/season/{season.Value}/episode/{episode.Value}/external_ids";
                    using var epResp = await SendWithRetryAsync(HttpMethod.Get, path, cancellationToken).ConfigureAwait(false);
                    if (epResp.IsSuccessStatusCode)
                    {
                        var epJson = await ReadBoundedStringAsync(epResp, cancellationToken).ConfigureAwait(false);
                        using var epDoc = JsonDocument.Parse(epJson);
                        var val = TryGetString(epDoc.RootElement, "imdb_id");
                        if (!string.IsNullOrWhiteSpace(val)) return val.Trim();
                    }
                    else if (epResp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                    {
                        // Auth/rate-limit evidence: a show-level retry would fail the same
                        // way and must not be masked as "episode has no IMDb id".
                        ThrowForStatus(epResp.StatusCode);
                    }
                    // Other episode-level failures (e.g. 404) fall through to the show id.
                }
                path = $"3/tv/{Uri.EscapeDataString(trimmed)}/external_ids";
            }
            else
            {
                path = $"3/movie/{Uri.EscapeDataString(trimmed)}/external_ids";
            }

            using var response = await SendWithRetryAsync(HttpMethod.Get, path, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode) ThrowForStatus(response.StatusCode);

            var json = await ReadBoundedStringAsync(response, cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var imdbVal = TryGetString(doc.RootElement, "imdb_id");
            return string.IsNullOrWhiteSpace(imdbVal) ? null : imdbVal.Trim();
        }
        catch (OperationCanceledException) { if (cancellationToken.IsCancellationRequested) throw; throw new MetadataServiceException(MetadataFailureKind.Timeout); }
        catch (MetadataServiceException) { throw; }
        catch (HttpRequestException) { throw new MetadataServiceException(MetadataFailureKind.Network); }
        catch (JsonException) { throw new MetadataServiceException(MetadataFailureKind.InvalidResponse); }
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
        var originalLanguage = TryGetString(root, "original_language")?.Trim();

        LocalizedMetadataEntry? english = null;
        LocalizedMetadataEntry? arabic = null;
        var titleField = isMovie ? "title" : "name";

        if (TryGetProperty(root, "translations", out var translationsObj)
            && translationsObj.ValueKind == JsonValueKind.Object
            && TryGetProperty(translationsObj, "translations", out var items)
            && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                var iso = TryGetString(item, "iso_639_1");
                if (!string.Equals(iso, "en", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(iso, "ar", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!TryGetProperty(item, "data", out var data) || data.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var tTitle = TryGetString(data, titleField)?.Trim();
                var tOverview = TryGetString(data, "overview")?.Trim();
                var tTagline = TryGetString(data, "tagline")?.Trim();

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
        _sendGate.Dispose();
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
