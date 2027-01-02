using System;
using System.Collections.Immutable;

namespace TBDMovies.Domain.Metadata.Contracts;

public record MovieSearchQuery(string Title, int? Year = null, string? OriginalTitle = null, string? Provider = null);

public record MovieCandidate
{
    public string Provider { get; }
    public string ExternalId { get; }
    public string Title { get; }
    public string? OriginalTitle { get; }
    public int? Year { get; }
    public string? Overview { get; }
    public double? Rating { get; }
    public string? PosterReference { get; }
    public string? BackdropReference { get; }
    public string? Tagline { get; }
    /// <summary>Provider popularity, used only as a deterministic secondary ranking signal.</summary>
    public double? Popularity { get; }

    public MovieCandidate(
        string provider,
        string externalId,
        string title,
        string? originalTitle,
        int? year,
        string? overview,
        double? rating,
        string? posterReference,
        string? backdropReference = null,
        string? tagline = null,
        double? popularity = null)
    {
        Provider = provider;
        ExternalId = externalId;
        Title = title;
        OriginalTitle = originalTitle;
        Year = year;
        Overview = overview;
        Rating = rating;
        PosterReference = posterReference;
        BackdropReference = backdropReference;
        Tagline = tagline;
        Popularity = popularity;
    }
}

public sealed record LocalizedMetadataEntry(
    string? Title,
    string? Overview,
    string? Tagline = null,
    string? CollectionName = null);

public record MovieMetadata
{
    public string Provider { get; }
    public string ExternalId { get; }
    public string Title { get; }
    public string? OriginalTitle { get; }
    public int? Year { get; }
    public string? Overview { get; }
    public ImmutableArray<string> Genres { get; }
    public int? RuntimeMinutes { get; }
    public double? Rating { get; }
    public string? PosterReference { get; }
    public string? BackdropReference { get; }
    public string? Tagline { get; }
    public int? CollectionId { get; }
    public string? CollectionName { get; }
    public LocalizedMetadataEntry? EnglishText { get; }
    public LocalizedMetadataEntry? ArabicText { get; }
    public string? OriginalLanguage { get; }

    public MovieMetadata(
        string provider,
        string externalId,
        string title,
        string? originalTitle,
        int? year,
        string? overview,
        ImmutableArray<string> genres,
        int? runtimeMinutes,
        double? rating,
        string? posterReference,
        string? backdropReference = null,
        string? tagline = null,
        int? collectionId = null,
        string? collectionName = null,
        LocalizedMetadataEntry? englishText = null,
        LocalizedMetadataEntry? arabicText = null,
        string? originalLanguage = null)
    {
        Provider = provider;
        ExternalId = externalId;
        Title = title;
        OriginalTitle = originalTitle;
        Year = year;
        Overview = overview;
        // Audit 2026-12-29 D: a default ImmutableArray throws on enumeration;
        // normalize at the boundary like CandidateScore already does, so a
        // provider/fake that passes default cannot crash import later.
        Genres = genres.IsDefault ? ImmutableArray<string>.Empty : genres;
        RuntimeMinutes = runtimeMinutes;
        Rating = rating;
        PosterReference = posterReference;
        BackdropReference = backdropReference;
        Tagline = tagline;
        CollectionId = collectionId;
        CollectionName = collectionName;
        EnglishText = englishText;
        ArabicText = arabicText;
        OriginalLanguage = originalLanguage;
    }
}

public sealed record MovieCollectionPart(
    int TmdbId,
    string Title,
    int? Year,
    string? PosterReference,
    double? Rating);

public sealed record MovieCollectionMetadata(
    int CollectionId,
    string Name,
    string? PosterReference,
    ImmutableArray<MovieCollectionPart> Parts)
{
    // Default ImmutableArray throws on enumeration; normalize (see MovieMetadata).
    public ImmutableArray<MovieCollectionPart> Parts { get; init; } =
        Parts.IsDefault ? ImmutableArray<MovieCollectionPart>.Empty : Parts;
}

public record TvSearchQuery(string Title, int? FirstAirYear = null, string? OriginalTitle = null, string? Provider = null);

public record TvCandidate(
    string Provider,
    string ExternalId,
    string Title,
    string? OriginalTitle,
    int? FirstAirYear,
    string? Overview,
    double? Rating,
    string? PosterReference,
    string? BackdropReference = null,
    double? Popularity = null);

public record TvShowMetadata(
    string Provider,
    string ExternalId,
    string Title,
    string? OriginalTitle,
    int? FirstAirYear,
    string? Overview,
    ImmutableArray<string> Genres,
    double? Rating,
    string? PosterReference,
    string? BackdropReference,
    ImmutableArray<TvSeasonMetadata> Seasons,
    string? Tagline = null,
    LocalizedMetadataEntry? EnglishText = null,
    LocalizedMetadataEntry? ArabicText = null,
    string? OriginalLanguage = null)
{
    // Default ImmutableArray throws on enumeration; normalize (see MovieMetadata).
    public ImmutableArray<string> Genres { get; init; } =
        Genres.IsDefault ? ImmutableArray<string>.Empty : Genres;

    public ImmutableArray<TvSeasonMetadata> Seasons { get; init; } =
        Seasons.IsDefault ? ImmutableArray<TvSeasonMetadata>.Empty : Seasons;
}

public record TvSeasonMetadata(
    int SeasonNumber,
    string? Title,
    string? Overview,
    string? PosterReference,
    string? AirDate,
    ImmutableArray<TvEpisodeMetadata> Episodes,
    string? ExternalId = null,
    LocalizedMetadataEntry? EnglishText = null,
    LocalizedMetadataEntry? ArabicText = null)
{
    // Default ImmutableArray throws on enumeration; normalize (see MovieMetadata).
    public ImmutableArray<TvEpisodeMetadata> Episodes { get; init; } =
        Episodes.IsDefault ? ImmutableArray<TvEpisodeMetadata>.Empty : Episodes;
}

public record TvEpisodeMetadata(
    int EpisodeNumber,
    string? Title,
    string? Overview,
    int? RuntimeMinutes,
    string? AirDate,
    double? Rating,
    string? StillReference,
    string? ExternalId = null,
    LocalizedMetadataEntry? EnglishText = null,
    LocalizedMetadataEntry? ArabicText = null);
