using TBDMovies.Application.Repositories;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Library.Shows;
using Microsoft.Data.Sqlite;

namespace TBDMovies.Infrastructure.Persistence.Repositories;

/// <summary>
/// Episodes and the files registered against them. (season_id, episode_number) is unique, and a media
/// file can belong to at most one episode - <c>episode_media_files</c> has the file as its primary key -
/// while an episode can carry several files.
/// </summary>
public sealed class TvEpisodeRepository(SqliteConnection connection, SqliteTransaction? transaction = null)
    : ITvEpisodeRepository
{
    private const string Columns =
        "id, season_id, episode_number, title, overview, runtime_minutes, air_date, created_at, updated_at, still_path, rating, external_id";

    private const string PrefixedColumns =
        "e.id, e.season_id, e.episode_number, e.title, e.overview, e.runtime_minutes, e.air_date, e.created_at, e.updated_at, e.still_path, e.rating, e.external_id";

    public TvEpisode? GetById(int id)
    {
        using var command = Command($"SELECT {Columns} FROM tv_episodes WHERE id = $id;");
        command.Parameters.AddWithValue("$id", id);
        return ReadOne(command);
    }

    public TvEpisode? GetByNumber(int seasonId, int episodeNumber)
    {
        using var command = Command(
            $"SELECT {Columns} FROM tv_episodes WHERE season_id = $seasonId AND episode_number = $number;");
        command.Parameters.AddWithValue("$seasonId", seasonId);
        command.Parameters.AddWithValue("$number", episodeNumber);
        return ReadOne(command);
    }

    public IReadOnlyList<TvEpisode> ListBySeason(int seasonId)
    {
        using var command = Command(
            $"SELECT {Columns} FROM tv_episodes WHERE season_id = $seasonId ORDER BY episode_number;");
        command.Parameters.AddWithValue("$seasonId", seasonId);
        return ReadMany(command);
    }

    public IReadOnlyList<TvEpisode> ListByShow(int showId)
    {
        using var command = Command($"""
            SELECT {PrefixedColumns}
              FROM tv_episodes e
              JOIN tv_seasons s ON s.id = e.season_id
             WHERE s.show_id = $showId
             ORDER BY s.season_number, e.episode_number;
            """);
        command.Parameters.AddWithValue("$showId", showId);
        return ReadMany(command);
    }

    public IReadOnlyList<UpcomingEpisodeInfo> ListUpcoming(DateTimeOffset fromUtcDate, DateTimeOffset toUtcDate, int limit = 30)
    {
        var cappedLimit = Math.Clamp(limit, 1, 200);
        var fromStr = fromUtcDate.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var toStr = toUtcDate.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

        using var command = Command("""
            SELECT e.id, s.id, s.title, s.year, s.poster_path, s.backdrop_path,
                   se.season_number, e.episode_number, e.title, e.air_date, e.still_path
              FROM tv_episodes e
              JOIN tv_seasons se ON se.id = e.season_id
              JOIN tv_shows s ON s.id = se.show_id
             WHERE se.season_number > 0
               -- A-L5: cloud-only shows are not in the local library.
               AND COALESCE(s.is_cloud_only, 0) = 0
               AND e.air_date IS NOT NULL
               AND TRIM(e.air_date) != ''
               AND substr(e.air_date, 1, 10) >= $fromDate
               AND substr(e.air_date, 1, 10) <= $toDate
             ORDER BY substr(e.air_date, 1, 10) ASC, s.title ASC, se.season_number ASC, e.episode_number ASC;
            """);
        command.Parameters.AddWithValue("$fromDate", fromStr);
        command.Parameters.AddWithValue("$toDate", toStr);

        var result = new List<UpcomingEpisodeInfo>();
        using var reader = command.ExecuteReader();
        while (reader.Read() && result.Count < cappedLimit)
        {
            // A-L5: no SQL LIMIT — unparseable air_dates must not consume the
            // limit budget before being skipped here.
            var airDate = ParseEpisodeAirDate(reader.IsDBNull(9) ? null : reader.GetString(9));
            if (airDate is null) continue;
            var airDay = airDate.Value.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            if (string.CompareOrdinal(airDay, fromStr) < 0 || string.CompareOrdinal(airDay, toStr) > 0) continue;
            result.Add(new UpcomingEpisodeInfo(
                EpisodeId: reader.GetInt32(0),
                ShowId: reader.GetInt32(1),
                ShowTitle: reader.GetString(2),
                ShowYear: reader.IsDBNull(3) ? null : reader.GetInt32(3),
                ShowPosterReference: reader.IsDBNull(4) ? null : reader.GetString(4),
                ShowBackdropReference: reader.IsDBNull(5) ? null : reader.GetString(5),
                SeasonNumber: reader.GetInt32(6),
                EpisodeNumber: reader.GetInt32(7),
                EpisodeTitle: reader.IsDBNull(8) ? null : reader.GetString(8),
                AirDate: airDate.Value,
                StillReference: reader.IsDBNull(10) ? null : reader.GetString(10)));
        }
        return result;
    }

    public TvEpisode Create(
        int seasonId,
        int episodeNumber,
        string? title,
        string? overview,
        int? runtimeMinutes,
        DateTimeOffset? airDate,
        DateTimeOffset now)
    {
        TvEpisode.ValidateEpisodeNumber(episodeNumber);

        using var command = Command($"""
            INSERT INTO tv_episodes (
                season_id, episode_number, title, overview, runtime_minutes, air_date, created_at, updated_at
            )
            VALUES ($seasonId, $number, $title, $overview, $runtime, $airDate, $now, $now)
            RETURNING {Columns};
            """);
        command.Parameters.AddWithValue("$seasonId", seasonId);
        command.Parameters.AddWithValue("$number", episodeNumber);
        command.Parameters.AddWithValue("$title", title ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$overview", overview ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$runtime", runtimeMinutes ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$airDate", airDate?.ToString("O") ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        return ReadOne(command) ?? throw new InvalidOperationException("Inserting an episode returned no row.");
    }

    public TvEpisode UpdateMetadata(
        int id,
        string? title,
        string? overview,
        int? runtimeMinutes,
        string? airDate,
        double? rating,
        string? stillPath,
        string? externalId,
        DateTimeOffset now)
    {
        using var command = Command($"""
            UPDATE tv_episodes
               SET title = $title,
                   overview = $overview,
                   runtime_minutes = $runtime,
                   air_date = $airDate,
                   still_path = $stillPath,
                   rating = $rating,
                   external_id = $externalId,
                   updated_at = $now
             WHERE id = $id
            RETURNING {Columns};
            """);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$title", title ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$overview", overview ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$runtime", runtimeMinutes ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$airDate", airDate ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$stillPath", stillPath ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$rating", rating ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$externalId", externalId ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        return ReadOne(command) ?? throw new KeyNotFoundException($"TV episode {id} was not found.");
    }

    public void Delete(int id)
    {
        // C-M1: see PolymorphicEntityCleanup.
        PolymorphicEntityCleanup.DeleteForEpisode(connection, transaction, id);
        using var command = Command("DELETE FROM tv_episodes WHERE id = $id;");
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    public void LinkMediaFile(int episodeId, int mediaFileId, DateTimeOffset now)
    {
        var owner = GetEpisodeIdForMediaFile(mediaFileId);

        if (owner == episodeId)
        {
            return;
        }

        if (owner is not null)
        {
            throw new InvalidOperationException(
                $"Media file {mediaFileId} is already registered against episode {owner}.");
        }

        using var command = Command("""
            INSERT INTO episode_media_files (media_file_id, episode_id, linked_at)
            VALUES ($mediaFileId, $episodeId, $now);
            """);
        command.Parameters.AddWithValue("$mediaFileId", mediaFileId);
        command.Parameters.AddWithValue("$episodeId", episodeId);
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        command.ExecuteNonQuery();
    }

    public void UnlinkMediaFile(int mediaFileId)
    {
        using var command = Command("DELETE FROM episode_media_files WHERE media_file_id = $mediaFileId;");
        command.Parameters.AddWithValue("$mediaFileId", mediaFileId);
        command.ExecuteNonQuery();
    }

    public int? GetEpisodeIdForMediaFile(int mediaFileId)
    {
        using var command = Command(
            "SELECT episode_id FROM episode_media_files WHERE media_file_id = $mediaFileId;");
        command.Parameters.AddWithValue("$mediaFileId", mediaFileId);
        var value = command.ExecuteScalar();
        return value is null or DBNull ? null : Convert.ToInt32(value);
    }

    public IReadOnlyList<MediaFile> ListMediaFiles(int episodeId)
    {
        using var command = Command($"""
            SELECT {MediaFileColumns}
              FROM media_files f
              JOIN episode_media_files l ON l.media_file_id = f.id
             WHERE l.episode_id = $episodeId
             ORDER BY f.id;
            """);
        command.Parameters.AddWithValue("$episodeId", episodeId);

        var result = new List<MediaFile>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(MediaFileRepository.Map(reader));
        }

        return result;
    }

    public IReadOnlyDictionary<int, IReadOnlyList<MediaFile>> ListMediaFilesByShow(int showId)
    {
        using var command = Command($"""
            SELECT l.episode_id, {MediaFileColumns}
              FROM media_files f
              JOIN episode_media_files l ON l.media_file_id = f.id
              JOIN tv_episodes e ON e.id = l.episode_id
              JOIN tv_seasons s ON s.id = e.season_id
             WHERE s.show_id = $showId
             ORDER BY l.episode_id, f.id;
            """);
        command.Parameters.AddWithValue("$showId", showId);

        var result = new Dictionary<int, List<MediaFile>>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var episodeId = reader.GetInt32(0);

            if (!result.TryGetValue(episodeId, out var files))
            {
                files = [];
                result[episodeId] = files;
            }

            files.Add(MediaFileRepository.MapOffset(reader, 1));
        }

        return result.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<MediaFile>)pair.Value);
    }

    public IReadOnlyDictionary<int, IReadOnlyList<string>> ListMediaFilePathsByShow()
    {
        using var command = Command("""
            SELECT s.show_id, f.current_path
              FROM media_files f
              JOIN episode_media_files l ON l.media_file_id = f.id
              JOIN tv_episodes e ON e.id = l.episode_id
              JOIN tv_seasons s ON s.id = e.season_id
             WHERE f.current_path IS NOT NULL AND length(trim(f.current_path)) > 0
             ORDER BY s.show_id, f.id;
            """);

        var result = new Dictionary<int, List<string>>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var showId = reader.GetInt32(0);
            var path = reader.GetString(1);
            if (!result.TryGetValue(showId, out var paths))
            {
                paths = [];
                result[showId] = paths;
            }

            paths.Add(path);
        }

        return result.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyList<string>)pair.Value.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    public IReadOnlyList<DuplicateEpisodeFileGroup> ListDuplicateEpisodeFiles()
    {
        using var command = Command("""
            SELECT e.id,
                   sh.id,
                   COALESCE(NULLIF(TRIM(sh.custom_display_title), ''), sh.title) AS show_title,
                   se.season_number,
                   e.episode_number,
                   f.current_path
              FROM episode_media_files l
              JOIN media_files f ON f.id = l.media_file_id
              JOIN tv_episodes e ON e.id = l.episode_id
              JOIN tv_seasons se ON se.id = e.season_id
              JOIN tv_shows sh ON sh.id = se.show_id
             WHERE l.episode_id IN (
                   SELECT l2.episode_id
                     FROM episode_media_files l2
                     JOIN media_files f2 ON f2.id = l2.media_file_id
                    WHERE f2.current_path IS NOT NULL
                      AND length(trim(f2.current_path)) > 0
                      -- A-L5: MISSING files are not duplicates the user can act on.
                      AND f2.status = 'PRESENT'
                    GROUP BY l2.episode_id
                   HAVING COUNT(*) > 1
             )
               AND f.current_path IS NOT NULL
               AND length(trim(f.current_path)) > 0
               AND f.status = 'PRESENT'
             ORDER BY show_title COLLATE NOCASE, sh.id, se.season_number, e.episode_number, f.id;
            """);

        var groups = new List<DuplicateEpisodeFileGroup>();
        int? currentEpisodeId = null;
        var currentShowId = 0;
        var currentShowTitle = string.Empty;
        var currentSeasonNumber = 0;
        var currentEpisodeNumber = 0;
        var currentPaths = new List<string>();

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var episodeId = reader.GetInt32(0);
            if (currentEpisodeId.HasValue && currentEpisodeId.Value != episodeId)
            {
                groups.Add(new DuplicateEpisodeFileGroup(
                    currentShowId,
                    currentShowTitle,
                    currentSeasonNumber,
                    currentEpisodeNumber,
                    currentPaths.ToArray()));
                currentPaths.Clear();
            }

            if (!currentEpisodeId.HasValue || currentEpisodeId.Value != episodeId)
            {
                currentEpisodeId = episodeId;
                currentShowId = reader.GetInt32(1);
                currentShowTitle = reader.GetString(2);
                currentSeasonNumber = reader.GetInt32(3);
                currentEpisodeNumber = reader.GetInt32(4);
            }

            currentPaths.Add(reader.GetString(5));
        }

        if (currentEpisodeId.HasValue && currentPaths.Count > 0)
        {
            groups.Add(new DuplicateEpisodeFileGroup(
                currentShowId,
                currentShowTitle,
                currentSeasonNumber,
                currentEpisodeNumber,
                currentPaths.ToArray()));
        }

        return groups.Count == 0
            ? Array.Empty<DuplicateEpisodeFileGroup>()
            : groups.ToArray();
    }

    public IReadOnlyList<LocalEpisodeNumberRow> ListPresentLocalEpisodeNumbers()
    {
        using var command = Command("""
            SELECT DISTINCT sh.id,
                   COALESCE(NULLIF(TRIM(sh.custom_display_title), ''), sh.title) AS show_title,
                   se.season_number,
                   e.episode_number
              FROM episode_media_files l
              JOIN media_files f ON f.id = l.media_file_id
              JOIN tv_episodes e ON e.id = l.episode_id
              JOIN tv_seasons se ON se.id = e.season_id
              JOIN tv_shows sh ON sh.id = se.show_id
             WHERE f.status = 'PRESENT'
               AND se.season_number > 0
               AND e.episode_number > 0
             ORDER BY show_title COLLATE NOCASE, sh.id, se.season_number, e.episode_number;
            """);

        var rows = new List<LocalEpisodeNumberRow>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            rows.Add(new LocalEpisodeNumberRow(
                ShowId: reader.GetInt32(0),
                ShowTitle: reader.GetString(1),
                SeasonNumber: reader.GetInt32(2),
                EpisodeNumber: reader.GetInt32(3)));
        }

        return rows.Count == 0
            ? Array.Empty<LocalEpisodeNumberRow>()
            : rows.ToArray();
    }

    /// <summary>The media-file columns in the order <see cref="MediaFileRepository.Map" /> expects.</summary>
    private const string MediaFileColumns =
        "f.id, f.movie_id, f.current_path, f.file_size, f.extension, f.resolution, f.codec, f.source, "
        + "f.status, f.discovered_at, f.last_seen_at";

    private SqliteCommand Command(string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        return command;
    }

    private static TvEpisode? ReadOne(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        return reader.Read() ? Map(reader) : null;
    }

    private static IReadOnlyList<TvEpisode> ReadMany(SqliteCommand command)
    {
        var result = new List<TvEpisode>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(Map(reader));
        }

        return result;
    }

    private static DateTimeOffset? ParseEpisodeAirDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var parsed))
            return parsed;
        if (DateTimeOffset.TryParse(value, null, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var parsedFallback))
            return parsedFallback;
        return null;
    }

    internal static TvEpisode Map(SqliteDataReader reader) => new(
        reader.GetInt32(0),
        reader.GetInt32(1),
        reader.GetInt32(2),
        reader.IsDBNull(3) ? null : reader.GetString(3),
        reader.IsDBNull(4) ? null : reader.GetString(4),
        reader.IsDBNull(5) ? null : reader.GetInt32(5),
        reader.IsDBNull(6) ? null : ParseEpisodeAirDate(reader.GetString(6)),
        MovieRepository.ParseTimestampOrMinValue(reader, 7),
        MovieRepository.ParseTimestampOrMinValue(reader, 8),
        stillReference: reader.IsDBNull(9) ? null : reader.GetString(9),
        rating: reader.IsDBNull(10) ? null : reader.GetDouble(10),
        externalId: reader.IsDBNull(11) ? null : reader.GetString(11));
}
