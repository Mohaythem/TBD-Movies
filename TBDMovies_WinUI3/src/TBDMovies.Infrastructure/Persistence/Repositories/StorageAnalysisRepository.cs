using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Dto;

namespace TBDMovies.Infrastructure.Persistence.Repositories;

public sealed class StorageAnalysisRepository
{
    private readonly string _connectionString;

    public StorageAnalysisRepository(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connectionString = connectionString;
    }

    public IReadOnlyList<MediaFileStorageRow> ReadAllMediaFileRows()
    {
        using var connection = SqliteConnections.Open(_connectionString);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT f.id,
                   f.current_path,
                   f.path_key,
                   f.file_size,
                   f.resolution,
                   f.codec,
                   f.source,
                   f.status,
                   f.movie_id,
                   COALESCE(NULLIF(TRIM(m.custom_display_title), ''), m.title) AS movie_title,
                   m.provider,
                   m.external_id,
                   sh.id AS show_id,
                   COALESCE(NULLIF(TRIM(sh.custom_display_title), ''), sh.title) AS show_title,
                   se.season_number,
                   e.episode_number
              FROM media_files f
              LEFT JOIN movies m ON m.id = f.movie_id
              LEFT JOIN episode_media_files emf ON emf.media_file_id = f.id
              LEFT JOIN tv_episodes e ON e.id = emf.episode_id
              LEFT JOIN tv_seasons se ON se.id = e.season_id
              LEFT JOIN tv_shows sh ON sh.id = se.show_id
             ORDER BY f.id;
            """;

        var rows = new List<MediaFileStorageRow>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            rows.Add(new MediaFileStorageRow(
                MediaFileId: reader.GetInt32(0),
                FilePath: reader.GetString(1),
                PathKey: reader.GetString(2),
                FileSizeBytes: reader.GetInt64(3),
                Resolution: reader.IsDBNull(4) ? null : reader.GetString(4),
                Codec: reader.IsDBNull(5) ? null : reader.GetString(5),
                Source: reader.IsDBNull(6) ? null : reader.GetString(6),
                IsPresent: string.Equals(reader.GetString(7), "PRESENT", StringComparison.OrdinalIgnoreCase),
                MovieId: reader.IsDBNull(8) ? null : reader.GetInt32(8),
                MovieTitle: reader.IsDBNull(9) ? null : reader.GetString(9),
                MovieProvider: reader.IsDBNull(10) ? null : reader.GetString(10),
                MovieExternalId: reader.IsDBNull(11) ? null : reader.GetString(11),
                ShowId: reader.IsDBNull(12) ? null : reader.GetInt32(12),
                ShowTitle: reader.IsDBNull(13) ? null : reader.GetString(13),
                SeasonNumber: reader.IsDBNull(14) ? null : reader.GetInt32(14),
                EpisodeNumber: reader.IsDBNull(15) ? null : reader.GetInt32(15)));
        }

        return rows.ToArray();
    }

    public int RemoveDeletedMediaFiles(IReadOnlyList<string> deletedCanonicalPaths)
    {
        if (deletedCanonicalPaths is null || deletedCanonicalPaths.Count == 0)
        {
            return 0;
        }

        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in deletedCanonicalPaths)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            {
                continue;
            }

            // The caller lists paths it deleted earlier; if a file exists at the
            // path again (re-downloaded / re-registered since the analysis), the
            // catalog row is live data again — deleting it would cascade episode
            // links and playback progress for a file that is back on disk.
            if (File.Exists(path))
            {
                continue;
            }

            keys.Add(MediaFileRepository.PathKey(path));
        }

        if (keys.Count == 0)
        {
            return 0;
        }

        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var connection = SqliteConnections.Open(_connectionString);
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM media_files
             WHERE path_key = $pathKey
               AND NOT EXISTS (
                   SELECT 1
                     FROM file_operations fo
                    WHERE fo.media_file_id = media_files.id
                      AND fo.state IN ('PLANNED', 'VALIDATED', 'EXECUTING', 'FS_VERIFIED', 'RECOVERY_REQUIRED')
               );
            """;
        var param = command.CreateParameter();
        param.ParameterName = "$pathKey";
        command.Parameters.Add(param);

        var totalDeleted = 0;
        foreach (var key in keys)
        {
            param.Value = key;
            totalDeleted += command.ExecuteNonQuery();
        }

        transaction.Commit();
        return totalDeleted;
    }
}
