using System;
using System.Collections.Generic;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Shows;

namespace TBDMovies.Application.Dto;

/// <summary>A show as the library grid needs it: identity, title and how much of it is on disk.</summary>
public record TvShowListItem(
    int Id,
    string Title,
    int? Year,
    string? PosterReference,
    int SeasonCount,
    int EpisodeCount,
    int EpisodesWithLocalFile,
    int MissingEpisodeCount,
    DateTimeOffset DateAdded = default,
    DateTimeOffset? LastOpenedAt = null,
    MetadataStatus MetadataStatus = MetadataStatus.Pending,
    string? BackdropReference = null,
    string? CustomDisplayTitle = null,
    string? CanonicalTitle = null,
    int WatchedEpisodeCount = 0,
    string? ExternalId = null,
    double? Rating = null,
    IReadOnlyList<string>? Genres = null)
{
    public virtual bool Equals(TvShowListItem? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null) return false;
        return Id == other.Id
            && string.Equals(Title, other.Title, StringComparison.Ordinal)
            && Year == other.Year
            && string.Equals(PosterReference, other.PosterReference, StringComparison.Ordinal)
            && SeasonCount == other.SeasonCount
            && EpisodeCount == other.EpisodeCount
            && EpisodesWithLocalFile == other.EpisodesWithLocalFile
            && MissingEpisodeCount == other.MissingEpisodeCount
            && DateAdded == other.DateAdded
            && LastOpenedAt == other.LastOpenedAt
            && MetadataStatus == other.MetadataStatus
            && string.Equals(BackdropReference, other.BackdropReference, StringComparison.Ordinal)
            && string.Equals(CustomDisplayTitle, other.CustomDisplayTitle, StringComparison.Ordinal)
            && string.Equals(CanonicalTitle, other.CanonicalTitle, StringComparison.Ordinal)
            && WatchedEpisodeCount == other.WatchedEpisodeCount
            && string.Equals(ExternalId, other.ExternalId, StringComparison.Ordinal)
            && Nullable.Equals(Rating, other.Rating)
            && GenresSequenceEqual(Genres, other.Genres);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Id);
        hash.Add(Title);
        hash.Add(Year);
        hash.Add(PosterReference);
        hash.Add(SeasonCount);
        hash.Add(EpisodeCount);
        hash.Add(EpisodesWithLocalFile);
        hash.Add(MissingEpisodeCount);
        hash.Add(DateAdded);
        hash.Add(LastOpenedAt);
        hash.Add(MetadataStatus);
        hash.Add(BackdropReference);
        hash.Add(CustomDisplayTitle);
        hash.Add(CanonicalTitle);
        hash.Add(WatchedEpisodeCount);
        hash.Add(ExternalId);
        hash.Add(Rating);
        if (Genres is not null)
        {
            foreach (var genre in Genres) hash.Add(genre);
        }
        return hash.ToHashCode();
    }

    private static bool GenresSequenceEqual(IReadOnlyList<string>? left, IReadOnlyList<string>? right) =>
        ReferenceEquals(left, right) ||
        (left is not null && right is not null && System.Linq.Enumerable.SequenceEqual(left, right, StringComparer.Ordinal));
}

/// <summary>The whole hierarchy of one show, read in one call.</summary>
public record TvShowDetails(
    int Id,
    string Title,
    string? OriginalTitle,
    int? Year,
    string? Overview,
    IReadOnlyList<string> Genres,
    string? PosterReference,
    IReadOnlyList<TvSeasonDetails> Seasons,
    string? ExternalId = null,
    MetadataStatus MetadataStatus = MetadataStatus.Pending,
    string? CustomDisplayTitle = null,
    string? CanonicalTitle = null,
    double? Rating = null,
    string? BackdropReference = null,
    string? Tagline = null);

public record TvSeasonDetails(
    int Id,
    int Number,
    string? Title,
    IReadOnlyList<TvEpisodeDetails> Episodes,
    string? PosterReference = null);

/// <summary>
/// One episode plus the registered files behind it. <see cref="Availability" /> is derived from those
/// files only: an episode whose file has disappeared reports Missing and stays registered.
/// </summary>
public record TvEpisodeDetails(
    int Id,
    int Number,
    string? Title,
    int? RuntimeMinutes,
    EpisodeAvailability Availability,
    IReadOnlyList<MediaFile> MediaFiles,
    bool Watched = false,
    string? StillReference = null,
    string? Overview = null,
    string? AirDate = null);

/// <summary>
/// The outcome of registering one episode file. Show, season and episode are the rows the file was
/// registered into - created if they did not exist, reused if they did.
/// </summary>
public record EpisodeFileIngestionResult(
    TvShow Show,
    TvSeason Season,
    TvEpisode Episode,
    MediaFile MediaFile,
    bool AlreadyRegistered);

/// <summary>
/// A request to register one local episode file. The parsed media has to carry a show title and both
/// numbers; anything less is refused by <see cref="Contracts.IImportUiActions.RegisterEpisodeImport" />
/// rather than guessed at.
/// </summary>
public record ConfirmEpisodeImportCommand(
    string FilePath,
    long FileSize,
    TBDMovies.Domain.Media.Parser.ParsedMedia ParsedMedia,
    System.DateTimeOffset ObservedAt,
    int? ExistingShowId = null,
    string? OriginalLocalTitle = null,
    TBDMovies.Domain.Metadata.Contracts.TvCandidate? SelectedCandidate = null);

/// <summary>Why an episode file could not be registered. Reported to the user as-is, never worked around.</summary>
public enum EpisodeRegistrationRefusal
{
    /// <summary>The file name carries no season / episode marker the parser recognizes.</summary>
    NoEpisodeMarker,

    /// <summary>Nothing was left to name the show once the marker and the release tags were removed.</summary>
    NoShowTitle,

    /// <summary>The claimed season or episode number is outside the range the catalog accepts.</summary>
    NumbersOutOfRange,

    /// <summary>The file is already registered as a movie's media file.</summary>
    AlreadyAMovieFile,

    /// <summary>The file is already registered against a different episode.</summary>
    OwnedByAnotherEpisode,
}

/// <summary>Thrown when an episode file cannot be registered; carries the reason for the UI to show.</summary>
public sealed class EpisodeRegistrationException(EpisodeRegistrationRefusal refusal, string message)
    : System.InvalidOperationException(message)
{
    public EpisodeRegistrationRefusal Refusal { get; } = refusal;
}

/// <summary>Resolved show and episode context for a missing episode media file in Check Library.</summary>
public sealed record MissingEpisodeRelinkContext(
    int MediaFileId,
    int EpisodeId,
    int ShowId,
    string ShowTitle,
    int SeasonNumber,
    int EpisodeNumber,
    string? EpisodeTitle);
