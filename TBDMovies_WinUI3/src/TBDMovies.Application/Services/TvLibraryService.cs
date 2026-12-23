using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TBDMovies.Application.Contracts;
using TBDMovies.Application.Dto;
using TBDMovies.Application.External;
using TBDMovies.Application.Repositories;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Shows;
using TBDMovies.Domain.Metadata.Contracts;

namespace TBDMovies.Application.Services;

/// <summary>
/// The read side of the TV catalog.
/// <para>
/// A show's hierarchy is loaded with four reads - the show, its seasons, its episodes and the media
/// files of those episodes - and assembled in memory, so opening a show is not one query per episode.
/// Availability is computed from the registered files alone: no file means NoFile, at least one file
/// present means Present, and every file missing means Missing. Nothing here deletes catalog state
/// because a file disappeared.
/// </para>
/// </summary>
public sealed class TvLibraryService(
    ITvShowRepository shows,
    ITvSeasonRepository seasons,
    ITvEpisodeRepository episodes,
    IWatchHistoryRepository? history = null,
    IMetadataProvider? metadataProvider = null,
    Func<DateTimeOffset>? clock = null) : ITvLibraryUiActions
{
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);

    public DateTimeOffset RecordShowOpened(int showId)
    {
        var openedAt = _clock().ToUniversalTime();
        shows.RecordOpened(showId, openedAt);
        return openedAt;
    }
    public IReadOnlyList<TvShowListItem> ListShows() => ListShowsCore(includeCloudOnly: false);

    public IReadOnlyList<TvShowListItem> ListShowsIncludingCloud() => ListShowsCore(includeCloudOnly: true);

    public IReadOnlyDictionary<int, IReadOnlyList<string>> ListShowFilePaths() =>
        episodes.ListMediaFilePathsByShow();

    public IReadOnlyList<DuplicateEpisodeFileGroup> ListDuplicateEpisodeFiles() =>
        episodes.ListDuplicateEpisodeFiles();

    public IReadOnlyList<SeasonEpisodeGap> ListMissingEpisodeGaps() =>
        TvEpisodeGapDetector.FindGapsFromLocalEpisodes(episodes.ListPresentLocalEpisodeNumbers());

    private IReadOnlyList<TvShowListItem> ListShowsCore(bool includeCloudOnly)
    {
        var watchedCounts = history?.GetWatchedEpisodeCountsByShow() ?? (IReadOnlyDictionary<int, int>)ImmutableDictionary<int, int>.Empty;
        if (shows is ITvShowSummaryReader summaries)
        {
            var rows = includeCloudOnly ? summaries.ListAllSummaries() : summaries.ListSummaries();
            return rows.Select(summary => new TvShowListItem(
                summary.Show.Id, summary.Show.DisplayTitle, summary.Show.Year, summary.Show.PosterReference,
                summary.Seasons, summary.Episodes, summary.LocalEpisodes, summary.MissingEpisodes,
                summary.Show.DateAdded, summary.Show.LastOpenedAt, summary.Show.MetadataStatus,
                summary.Show.BackdropReference, summary.Show.CustomDisplayTitle, summary.Show.Title,
                WatchedEpisodeCount: watchedCounts.GetValueOrDefault(summary.Show.Id, 0),
                ExternalId: summary.Show.Data.ExternalId,
                Rating: summary.Show.Data.Rating,
                Genres: summary.Show.Data.Genres)).ToArray();
        }

        var result = new List<TvShowListItem>();

        foreach (var show in shows.ListAll())
        {
            var showSeasons = seasons.ListByShow(show.Id);
            var showEpisodes = episodes.ListByShow(show.Id);
            var files = episodes.ListMediaFilesByShow(show.Id);

            var withLocalFile = 0;
            var missing = 0;

            foreach (var episode in showEpisodes)
            {
                switch (Availability(files, episode.Id))
                {
                    case EpisodeAvailability.Present:
                        withLocalFile++;
                        break;
                    case EpisodeAvailability.Missing:
                        missing++;
                        break;
                }
            }

            result.Add(new TvShowListItem(
                show.Id,
                show.DisplayTitle,
                show.Year,
                show.PosterReference,
                showSeasons.Count,
                showEpisodes.Count,
                withLocalFile,
                missing,
                show.DateAdded,
                show.LastOpenedAt,
                show.MetadataStatus,
                show.BackdropReference,
                show.CustomDisplayTitle,
                show.Title,
                WatchedEpisodeCount: watchedCounts.GetValueOrDefault(show.Id, 0),
                ExternalId: show.Data.ExternalId,
                Rating: show.Data.Rating,
                Genres: show.Data.Genres));
        }

        return result;
    }

    public void SetCustomDisplayTitle(int showId, string? customDisplayTitle)
    {
        shows.SetCustomDisplayTitle(showId, customDisplayTitle);
    }

    /// <summary>
    /// The show's hierarchy from local catalog state only - no network, no provider, deterministic and fast.
    /// Missing-episode gaps are inferred from the known local episode numbers. Provider-confirmed enrichment
    /// is a separate, asynchronous step (<see cref="GetShowDetailsEnrichedAsync" />); opening a show never
    /// waits on it.
    /// </summary>
    public TvShowDetails GetShowDetails(int showId)
    {
        var graph = ReadShowGraph(showId);
        var seasonDetails = new List<TvSeasonDetails>();

        foreach (var season in graph.Seasons)
        {
            var seasonEpisodes = graph.EpisodesBySeason.TryGetValue(season.Id, out var found) ? found : [];
            var displayEpisodes = BuildLocalSeasonEpisodes(season.Number, seasonEpisodes, graph.Files, graph.Watched);
            seasonDetails.Add(new TvSeasonDetails(season.Id, season.Number, season.Title, displayEpisodes, season.PosterReference));
        }

        return ComposeDetails(graph.Show, seasonDetails);
    }

    /// <summary>The show, its files, the watched set, episodes-by-season and seasons - the local reads.</summary>
    private ShowGraph ReadShowGraph(int showId)
    {
        var show = shows.GetById(showId)
            ?? throw new KeyNotFoundException($"TV show {showId} was not found.");
        var files = episodes.ListMediaFilesByShow(showId);
        var watched = history?.GetWatchedEpisodeIds(showId) ?? new HashSet<int>();
        var episodesBySeason = episodes.ListByShow(showId)
            .GroupBy(episode => episode.SeasonId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<TvEpisode>)[.. group.OrderBy(episode => episode.Number)]);
        return new ShowGraph(show, files, watched, episodesBySeason, seasons.ListByShow(showId));
    }

    private static TvShowDetails ComposeDetails(TvShow show, IReadOnlyList<TvSeasonDetails> seasonDetails) =>
        new(show.Id, show.DisplayTitle, show.Data.OriginalTitle, show.Year, show.Overview, show.Genres,
            show.PosterReference, seasonDetails, show.ExternalId, show.MetadataStatus,
            show.CustomDisplayTitle, show.Title, show.Rating, show.Data.BackdropReference, show.Data.Tagline);

    private readonly record struct ShowGraph(
        TvShow Show,
        IReadOnlyDictionary<int, IReadOnlyList<MediaFile>> Files,
        IReadOnlySet<int> Watched,
        IReadOnlyDictionary<int, IReadOnlyList<TvEpisode>> EpisodesBySeason,
        IReadOnlyList<TvSeason> Seasons);

    public IReadOnlyList<MediaFile> ListEpisodeFiles(int episodeId) => episodes.ListMediaFiles(episodeId);

    public int? FindEpisodeForMediaFile(int mediaFileId) => episodes.GetEpisodeIdForMediaFile(mediaFileId);

    public int? FindShowForMediaFile(int mediaFileId)
    {
        var episodeId = episodes.GetEpisodeIdForMediaFile(mediaFileId);
        if (episodeId is null) return null;
        var episode = episodes.GetById(episodeId.Value);
        if (episode is null) return null;
        var season = seasons.GetById(episode.SeasonId);
        return season?.ShowId;
    }

    public IReadOnlyDictionary<int, MissingEpisodeRelinkContext> GetMissingEpisodeRelinkContexts(IEnumerable<int> mediaFileIds)
    {
        ArgumentNullException.ThrowIfNull(mediaFileIds);

        var result = new Dictionary<int, MissingEpisodeRelinkContext>();
        var seasonCache = new Dictionary<int, TvSeason?>();
        var showCache = new Dictionary<int, TvShow?>();

        foreach (var mediaFileId in mediaFileIds.Distinct())
        {
            var episodeId = episodes.GetEpisodeIdForMediaFile(mediaFileId);
            if (episodeId is null)
            {
                continue;
            }

            var episode = episodes.GetById(episodeId.Value);
            if (episode is null)
            {
                continue;
            }

            if (!seasonCache.TryGetValue(episode.SeasonId, out var season))
            {
                season = seasons.GetById(episode.SeasonId);
                seasonCache[episode.SeasonId] = season;
            }

            if (season is null)
            {
                continue;
            }

            if (!showCache.TryGetValue(season.ShowId, out var show))
            {
                show = shows.GetById(season.ShowId);
                showCache[season.ShowId] = show;
            }

            if (show is null)
            {
                continue;
            }

            result[mediaFileId] = new MissingEpisodeRelinkContext(
                mediaFileId,
                episode.Id,
                show.Id,
                show.DisplayTitle,
                season.Number,
                episode.Number,
                episode.Title);
        }

        return result;
    }

    /// <summary>
    /// Provider-confirmed enrichment, awaited off the UI load path: re-reads the local hierarchy, then asks
    /// the provider for each season's episode list. A confirmed season gets provider-confirmed gaps; an
    /// unanswered season keeps local inference. Returns null when the show is unmatched, no provider exists,
    /// or nothing was confirmed, so the caller keeps the rendered local result. Never writes catalog state,
    /// never changes local ownership, never invents a media file.
    /// </summary>
    public async Task<TvShowDetails?> GetShowDetailsEnrichedAsync(int showId, CancellationToken cancellationToken = default)
    {
        if (metadataProvider is null)
        {
            return null;
        }

        var graph = ReadShowGraph(showId);
        if (string.IsNullOrWhiteSpace(graph.Show.ExternalId) || graph.Show.MetadataStatus != MetadataStatus.Ready)
        {
            return null;
        }

        var seasonDetails = new List<TvSeasonDetails>();
        var enrichedAny = false;

        foreach (var season in graph.Seasons)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var seasonEpisodes = graph.EpisodesBySeason.TryGetValue(season.Id, out var found) ? found : [];

            TvSeasonMetadata? providerSeason = null;
            try
            {
                providerSeason = await metadataProvider
                    .GetTvSeasonAsync(graph.Show.ExternalId!, season.Number, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                providerSeason = null;
            }
            IReadOnlyList<TvEpisodeDetails> displayEpisodes;
            if (providerSeason != null && !providerSeason.Episodes.IsDefaultOrEmpty)
            {
                displayEpisodes = BuildProviderConfirmedEpisodes(seasonEpisodes, providerSeason.Episodes, graph.Files, graph.Watched);
                enrichedAny = true;
            }
            else
            {
                displayEpisodes = BuildLocalSeasonEpisodes(season.Number, seasonEpisodes, graph.Files, graph.Watched);
            }

            var posterRef = !string.IsNullOrWhiteSpace(season.PosterReference)
                ? season.PosterReference.Trim()
                : (!string.IsNullOrWhiteSpace(providerSeason?.PosterReference) ? providerSeason.PosterReference.Trim() : null);
            seasonDetails.Add(new TvSeasonDetails(season.Id, season.Number, season.Title, displayEpisodes, posterRef));
        }

        return enrichedAny ? ComposeDetails(graph.Show, seasonDetails) : null;
    }

    private static IReadOnlyList<TvEpisodeDetails> BuildProviderConfirmedEpisodes(
        IReadOnlyList<TvEpisode> dbEpisodes,
        ImmutableArray<TvEpisodeMetadata> providerEpisodes,
        IReadOnlyDictionary<int, IReadOnlyList<MediaFile>> files,
        IReadOnlySet<int> watched)
    {
        var dbByNumber = FirstEpisodeByNumber(dbEpisodes);
        var result = new List<TvEpisodeDetails>();
        var seenNumbers = new HashSet<int>();

        foreach (var providerEp in providerEpisodes.OrderBy(e => e.EpisodeNumber))
        {
            if (!seenNumbers.Add(providerEp.EpisodeNumber))
            {
                continue; // duplicate provider episode number: first entry wins
            }
            if (dbByNumber.TryGetValue(providerEp.EpisodeNumber, out var dbEp))
            {
                result.Add(new TvEpisodeDetails(
                    dbEp.Id,
                    dbEp.Number,
                    dbEp.Title ?? providerEp.Title,
                    dbEp.RuntimeMinutes ?? providerEp.RuntimeMinutes,
                    Availability(files, dbEp.Id),
                    files.TryGetValue(dbEp.Id, out var episodeFiles) ? episodeFiles : [],
                    watched.Contains(dbEp.Id),
                    StillReference: dbEp.StillReference ?? providerEp.StillReference,
                    Overview: dbEp.Overview ?? providerEp.Overview,
                    AirDate: dbEp.AirDate?.ToString("yyyy-MM-dd") ?? providerEp.AirDate));
            }
            else
            {
                result.Add(new TvEpisodeDetails(
                    0,
                    providerEp.EpisodeNumber,
                    providerEp.Title,
                    providerEp.RuntimeMinutes,
                    EpisodeAvailability.NoFile,
                    [],
                    false,
                    StillReference: providerEp.StillReference,
                    Overview: providerEp.Overview,
                    AirDate: providerEp.AirDate));
            }
        }

        foreach (var dbEp in dbEpisodes)
        {
            if (!seenNumbers.Contains(dbEp.Number))
            {
                result.Add(new TvEpisodeDetails(
                    dbEp.Id,
                    dbEp.Number,
                    dbEp.Title,
                    dbEp.RuntimeMinutes,
                    Availability(files, dbEp.Id),
                    files.TryGetValue(dbEp.Id, out var episodeFiles) ? episodeFiles : [],
                    watched.Contains(dbEp.Id),
                    StillReference: dbEp.StillReference,
                    Overview: dbEp.Overview,
                    AirDate: dbEp.AirDate?.ToString("yyyy-MM-dd")));
            }
        }

        return [.. result.OrderBy(e => e.Number)];
    }

    private static IReadOnlyList<TvEpisodeDetails> BuildLocalSeasonEpisodes(
        int seasonNumber,
        IReadOnlyList<TvEpisode> dbEpisodes,
        IReadOnlyDictionary<int, IReadOnlyList<MediaFile>> files,
        IReadOnlySet<int> watched)
    {
        if (dbEpisodes.Count == 0)
        {
            return [];
        }

        var dbByNumber = FirstEpisodeByNumber(dbEpisodes);

        // Specials / Season 0: Do not infer numeric gaps unless provider metadata defines them.
        if (seasonNumber == 0)
        {
            return [.. dbEpisodes.OrderBy(e => e.Number).Select(dbEp => new TvEpisodeDetails(
                dbEp.Id,
                dbEp.Number,
                dbEp.Title,
                dbEp.RuntimeMinutes,
                Availability(files, dbEp.Id),
                files.TryGetValue(dbEp.Id, out var episodeFiles) ? episodeFiles : [],
                watched.Contains(dbEp.Id),
                StillReference: dbEp.StillReference,
                Overview: dbEp.Overview,
                AirDate: dbEp.AirDate?.ToString("yyyy-MM-dd")))];
        }

        var min = dbEpisodes.Min(e => e.Number);
        var max = dbEpisodes.Max(e => e.Number);
        if ((long)max - min + 1 > TvEpisodeGapDetector.MaxInferredEpisodeNumber)
        {
            // Corrupt/huge episode number: show the real episodes only, never allocate a
            // placeholder per inferred gap (hang/OOM on opening the show page).
            return [.. dbEpisodes.OrderBy(e => e.Number).Select(dbEp => new TvEpisodeDetails(
                dbEp.Id,
                dbEp.Number,
                dbEp.Title,
                dbEp.RuntimeMinutes,
                Availability(files, dbEp.Id),
                files.TryGetValue(dbEp.Id, out var episodeFiles) ? episodeFiles : [],
                watched.Contains(dbEp.Id),
                StillReference: dbEp.StillReference,
                Overview: dbEp.Overview,
                AirDate: dbEp.AirDate?.ToString("yyyy-MM-dd")))];
        }

        var result = new List<TvEpisodeDetails>(max - min + 1);

        for (var num = min; num <= max; num++)
        {
            if (dbByNumber.TryGetValue(num, out var dbEp))
            {
                result.Add(new TvEpisodeDetails(
                    dbEp.Id,
                    dbEp.Number,
                    dbEp.Title,
                    dbEp.RuntimeMinutes,
                    Availability(files, dbEp.Id),
                    files.TryGetValue(dbEp.Id, out var episodeFiles) ? episodeFiles : [],
                    watched.Contains(dbEp.Id),
                    StillReference: dbEp.StillReference,
                    Overview: dbEp.Overview,
                    AirDate: dbEp.AirDate?.ToString("yyyy-MM-dd")));
            }
            else
            {
                result.Add(new TvEpisodeDetails(
                    0,
                    num,
                    null,
                    null,
                    EpisodeAvailability.NoFile,
                    [],
                    false));
            }
        }

        return result;
    }

    // Duplicate episode numbers in one season (bad import/manual correction) must not
    // crash show details via ToDictionary; the lowest-id row wins deterministically.
    private static Dictionary<int, TvEpisode> FirstEpisodeByNumber(IReadOnlyList<TvEpisode> dbEpisodes)
    {
        var byNumber = new Dictionary<int, TvEpisode>();
        foreach (var episode in dbEpisodes.OrderBy(e => e.Id))
        {
            byNumber.TryAdd(episode.Number, episode);
        }

        return byNumber;
    }

    /// <summary>
    /// An episode is Present when any registered file is on disk, Missing when it has files and none of
    /// them are, and NoFile when nothing has been registered for it yet.
    /// </summary>
    private static EpisodeAvailability Availability(
        IReadOnlyDictionary<int, IReadOnlyList<MediaFile>> files,
        int episodeId)
    {
        if (!files.TryGetValue(episodeId, out var episodeFiles) || episodeFiles.Count == 0)
        {
            return EpisodeAvailability.NoFile;
        }

        return episodeFiles.Any(file => file.Status == MediaFileStatus.Present)
            ? EpisodeAvailability.Present
            : EpisodeAvailability.Missing;
    }
}
