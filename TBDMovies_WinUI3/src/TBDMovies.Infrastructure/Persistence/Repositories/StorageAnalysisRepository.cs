using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Dto;
using TBDMovies.Application.Services;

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

        var candidates = new List<(string Path, string Key)>();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in deletedCanonicalPaths)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            {
                continue;
            }

            var key = MediaFileRepository.PathKey(path);
            if (seenKeys.Add(key))
            {
                candidates.Add((path, key));
            }
        }

        if (candidates.Count == 0)
        {
            return 0;
        }

        // Audit 2026-12-27 S8: probe existence BEFORE entering the write
        // gate. File.Exists on a share that died between the caller's
        // delete and this cleanup can hang for the SMB timeout; doing that
        // inside the gate (the previous A-L1 recheck) stalled every DB
        // writer behind it. Network paths get a bounded probe and an
        // Unknown result keeps the row (retry next cleanup) instead of
        // deleting a catalog row whose file may still exist. Local paths
        // are re-probed inside the gate below (cheap, narrows the TOCTOU
        // window A-L1 guarded against).
        var missing = new List<(string Path, string Key, bool IsNetwork)>();
        var unknownShares = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, key) in candidates)
        {
            var isNetwork = IsNetworkPathSafe(path);
            if (isNetwork && unknownShares.Contains(SharePrefix(path)))
            {
                continue;
            }

            switch (ProbeExistence(path, isNetwork))
            {
                case Existence.Missing:
                    missing.Add((path, key, isNetwork));
                    break;
                case Existence.Unknown when isNetwork:
                    // One dead share must not cost a probe timeout per file.
                    unknownShares.Add(SharePrefix(path));
                    break;
            }
        }

        if (missing.Count == 0)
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
        foreach (var (path, key, isNetwork) in missing)
        {
            // A-L1 (local paths only, S8): re-check existence inside the
            // write gate, immediately before this row's DELETE. The caller
            // lists paths it deleted earlier; if a file exists at the path
            // again (re-downloaded / re-registered since the analysis), the
            // catalog row is live data again — deleting it would cascade
            // episode links and playback progress. Network paths were probed
            // before the gate and are not re-probed here (S8 hang).
            if (!isNetwork && File.Exists(path))
            {
                continue;
            }

            param.Value = key;
            totalDeleted += command.ExecuteNonQuery();
        }

        transaction.Commit();
        return totalDeleted;
    }

    internal enum Existence
    {
        Exists,
        Missing,
        Unknown,
    }

    private static readonly TimeSpan NetworkProbeTimeout = TimeSpan.FromSeconds(2);

    private static bool IsNetworkPathSafe(string path)
    {
        try
        {
            return NetworkPathClassifier.IsNetworkPath(path);
        }
        catch
        {
            // Cannot classify: treat as network so the probe stays bounded
            // and Unknown keeps the row.
            return true;
        }
    }

    /// <summary>
    /// Bounded existence probe. Local paths probe inline; network paths run
    /// on a pool thread with a timeout mirroring NetworkReadGuard semantics
    /// (the guard itself lives in the FileSystem project, which
    /// Infrastructure cannot reference): timeout/fault = Unknown = keep.
    /// </summary>
    internal static Existence ProbeExistence(
        string path,
        bool isNetwork,
        Func<string, bool>? fileExists = null,
        TimeSpan? networkTimeout = null)
    {
        var probe = fileExists ?? File.Exists;
        if (!isNetwork)
        {
            try
            {
                return probe(path) ? Existence.Exists : Existence.Missing;
            }
            catch
            {
                return Existence.Unknown;
            }
        }

        var task = Task.Run(() => probe(path));
        try
        {
            if (!task.Wait(networkTimeout ?? NetworkProbeTimeout))
            {
                // Abandoned probe keeps hanging on its pool thread until the
                // OS gives up; observe its eventual fault.
                _ = task.ContinueWith(
                    static t => _ = t.Exception,
                    TaskContinuationOptions.OnlyOnFaulted);
                return Existence.Unknown;
            }
        }
        catch
        {
            return Existence.Unknown;
        }

        return task.Result ? Existence.Exists : Existence.Missing;
    }

    internal static string SharePrefix(string path)
    {
        var normalized = path.Trim().Replace('/', '\\');
        if (NetworkPathClassifier.TryExtractDriveLetter(normalized, out var driveLetter))
        {
            return $@"{char.ToUpperInvariant(driveLetter)}:\";
        }

        // D-A13: extended-UNC spellings (\\?\UNC\server\share, \\.\UNC\...)
        // must group by their real server/share, mirroring
        // NetworkReadGuard.ShareKey (Infrastructure does not reference
        // FileSystem, so the normalization is copied). Without it every
        // extended-UNC path shared the prefix "\\?\UNC" and one Unknown
        // probe silently skipped every other share's candidates.
        if (normalized.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith(@"\\.\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            normalized = @"\\" + normalized[8..];
        }
        else if (normalized.StartsWith(@"\\?\", StringComparison.Ordinal)
                 || normalized.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            // Other device paths (e.g. \\?\GLOBALROOT\...) are not shares:
            // key by the full path so one Unknown probe never skips an
            // unrelated candidate.
            return normalized.ToUpperInvariant();
        }

        var parts = normalized.TrimStart('\\')
            .Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? $@"\\{parts[0]}\{parts[1]}".ToUpperInvariant() : normalized.ToUpperInvariant();
    }
}
