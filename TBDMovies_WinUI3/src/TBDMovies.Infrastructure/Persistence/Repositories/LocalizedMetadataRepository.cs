using Microsoft.Data.Sqlite;
using TBDMovies.Application.Repositories;
using TBDMovies.Domain.Metadata.Contracts;

namespace TBDMovies.Infrastructure.Persistence.Repositories;

/// <summary>
/// Stores and reads per-entity bilingual metadata (English + Arabic) in SQLite <c>localized_metadata</c>
/// so language switching and "Keep foreign titles in English" resolve locally without network calls.
/// </summary>
public sealed class LocalizedMetadataRepository : ILocalizedMetadataStore
{
    private readonly string _connectionString;

    public LocalizedMetadataRepository(string connectionString)
    {
        _connectionString = connectionString ?? throw new ArgumentNullException(nameof(connectionString));
    }

    public void UpsertBilingual(
        string entityType,
        int entityId,
        string? originalLanguage,
        LocalizedMetadataEntry? english,
        LocalizedMetadataEntry? arabic)
    {
        if (entityId <= 0 || (english is null && arabic is null))
        {
            return;
        }

        var records = new List<LocalizedMetadataRecord>(2);
        if (english is not null)
        {
            records.Add(new LocalizedMetadataRecord(
                entityType, entityId, "en", originalLanguage,
                english.Title, english.Overview, english.Tagline, english.CollectionName));
        }

        if (arabic is not null)
        {
            records.Add(new LocalizedMetadataRecord(
                entityType, entityId, "ar", originalLanguage,
                arabic.Title, arabic.Overview, arabic.Tagline, arabic.CollectionName));
        }

        UpsertBatch(records);
    }

    public void UpsertBatch(IReadOnlyList<LocalizedMetadataRecord> records)
    {
        if (records.Count == 0)
        {
            return;
        }

        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var conn = SqliteConnections.Open(_connectionString);
        using var tx = conn.BeginTransaction(deferred: false);
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO localized_metadata (entity_type, entity_id, lang, original_language, title, overview, tagline, collection_name)
            VALUES ($type, $id, $lang, $orig, $title, $overview, $tagline, $collection)
            ON CONFLICT(entity_type, entity_id, lang) DO UPDATE SET
                original_language = COALESCE(excluded.original_language, localized_metadata.original_language),
                title = COALESCE(NULLIF(excluded.title, ''), localized_metadata.title),
                overview = COALESCE(NULLIF(excluded.overview, ''), localized_metadata.overview),
                tagline = COALESCE(NULLIF(excluded.tagline, ''), localized_metadata.tagline),
                collection_name = COALESCE(NULLIF(excluded.collection_name, ''), localized_metadata.collection_name);
            """;

        var pType = cmd.Parameters.Add("$type", SqliteType.Text);
        var pId = cmd.Parameters.Add("$id", SqliteType.Integer);
        var pLang = cmd.Parameters.Add("$lang", SqliteType.Text);
        var pOrig = cmd.Parameters.Add("$orig", SqliteType.Text);
        var pTitle = cmd.Parameters.Add("$title", SqliteType.Text);
        var pOverview = cmd.Parameters.Add("$overview", SqliteType.Text);
        var pTagline = cmd.Parameters.Add("$tagline", SqliteType.Text);
        var pCol = cmd.Parameters.Add("$collection", SqliteType.Text);

        foreach (var r in records)
        {
            // Audit 2026-12-29: skip records that would violate the CHECK
            // constraints instead of rolling back the whole batch (callers
            // catch and log, so one bad record silently lost every row).
            if (r.EntityId <= 0) continue;
            var entityType = r.EntityType?.Trim().ToLowerInvariant();
            var lang = r.Lang?.Trim().ToLowerInvariant();
            if (entityType is not ("movie" or "show" or "season" or "episode")) continue;
            if (lang is not ("en" or "ar")) continue;
            pType.Value = entityType;
            pId.Value = r.EntityId;
            pLang.Value = lang;
            pOrig.Value = (object?)NullIfBlank(r.OriginalLanguage) ?? DBNull.Value;
            pTitle.Value = (object?)NullIfBlank(r.Title) ?? DBNull.Value;
            pOverview.Value = (object?)NullIfBlank(r.Overview) ?? DBNull.Value;
            pTagline.Value = (object?)NullIfBlank(r.Tagline) ?? DBNull.Value;
            pCol.Value = (object?)NullIfBlank(r.CollectionName) ?? DBNull.Value;
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    public IReadOnlyDictionary<int, LocalizedMetadataView> GetByType(string entityType, string activeLanguage)
    {
        var result = new Dictionary<int, LocalizedMetadataView>();
        var lang = NormalizeLang(activeLanguage);

        using var conn = OpenReadOnly();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                ids.entity_id,
                COALESCE(a.original_language, en.original_language) AS orig_lang,
                COALESCE(NULLIF(a.title, ''), en.title) AS active_title,
                en.title AS en_title,
                COALESCE(NULLIF(a.overview, ''), en.overview) AS active_overview,
                COALESCE(NULLIF(a.tagline, ''), en.tagline) AS active_tagline,
                COALESCE(NULLIF(a.collection_name, ''), en.collection_name) AS active_collection
            FROM (SELECT DISTINCT entity_id FROM localized_metadata WHERE entity_type = $type) ids
            LEFT JOIN localized_metadata a ON a.entity_type = $type AND a.entity_id = ids.entity_id AND a.lang = $lang
            LEFT JOIN localized_metadata en ON en.entity_type = $type AND en.entity_id = ids.entity_id AND en.lang = 'en'
            WHERE a.entity_id IS NOT NULL OR en.entity_id IS NOT NULL;
            """;
        cmd.Parameters.AddWithValue("$type", entityType);
        cmd.Parameters.AddWithValue("$lang", lang);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var id = reader.GetInt32(0);
            result[id] = new LocalizedMetadataView(
                EntityId: id,
                OriginalLanguage: reader.IsDBNull(1) ? null : reader.GetString(1),
                ActiveTitle: reader.IsDBNull(2) ? null : reader.GetString(2),
                EnglishTitle: reader.IsDBNull(3) ? null : reader.GetString(3),
                Overview: reader.IsDBNull(4) ? null : reader.GetString(4),
                Tagline: reader.IsDBNull(5) ? null : reader.GetString(5),
                CollectionName: reader.IsDBNull(6) ? null : reader.GetString(6));
        }

        return result;
    }

    public LocalizedMetadataView? GetOne(string entityType, int entityId, string activeLanguage)
    {
        if (entityId <= 0) return null;
        var lang = NormalizeLang(activeLanguage);

        using var conn = OpenReadOnly();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                COALESCE(a.original_language, en.original_language) AS orig_lang,
                COALESCE(NULLIF(a.title, ''), en.title) AS active_title,
                en.title AS en_title,
                COALESCE(NULLIF(a.overview, ''), en.overview) AS active_overview,
                COALESCE(NULLIF(a.tagline, ''), en.tagline) AS active_tagline,
                COALESCE(NULLIF(a.collection_name, ''), en.collection_name) AS active_collection
            FROM (SELECT 1) dummy
            LEFT JOIN localized_metadata a ON a.entity_type = $type AND a.entity_id = $id AND a.lang = $lang
            LEFT JOIN localized_metadata en ON en.entity_type = $type AND en.entity_id = $id AND en.lang = 'en'
            WHERE a.entity_id IS NOT NULL OR en.entity_id IS NOT NULL;
            """;
        cmd.Parameters.AddWithValue("$type", entityType);
        cmd.Parameters.AddWithValue("$id", entityId);
        cmd.Parameters.AddWithValue("$lang", lang);

        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;

        return new LocalizedMetadataView(
            EntityId: entityId,
            OriginalLanguage: reader.IsDBNull(0) ? null : reader.GetString(0),
            ActiveTitle: reader.IsDBNull(1) ? null : reader.GetString(1),
            EnglishTitle: reader.IsDBNull(2) ? null : reader.GetString(2),
            Overview: reader.IsDBNull(3) ? null : reader.GetString(3),
            Tagline: reader.IsDBNull(4) ? null : reader.GetString(4),
            CollectionName: reader.IsDBNull(5) ? null : reader.GetString(5));
    }

    public IReadOnlyDictionary<int, LocalizedMetadataView> GetByEntityIds(
        string entityType,
        IReadOnlyCollection<int> entityIds,
        string activeLanguage)
    {
        var result = new Dictionary<int, LocalizedMetadataView>();
        if (entityIds is null || entityIds.Count == 0)
        {
            return result;
        }

        var distinctIds = new List<int>(entityIds.Count);
        var seen = new HashSet<int>();
        foreach (var id in entityIds)
        {
            if (id > 0 && seen.Add(id))
            {
                distinctIds.Add(id);
            }
        }

        if (distinctIds.Count == 0)
        {
            return result;
        }

        var lang = NormalizeLang(activeLanguage);
        const int chunkSize = 500;

        using var conn = OpenReadOnly();
        for (var offset = 0; offset < distinctIds.Count; offset += chunkSize)
        {
            var count = Math.Min(chunkSize, distinctIds.Count - offset);
            var placeholders = new string[count];
            using var cmd = conn.CreateCommand();
            cmd.Parameters.AddWithValue("$type", entityType);
            cmd.Parameters.AddWithValue("$lang", lang);

            for (var i = 0; i < count; i++)
            {
                var paramName = $"$id{i}";
                placeholders[i] = paramName;
                cmd.Parameters.AddWithValue(paramName, distinctIds[offset + i]);
            }

            var inClause = string.Join(", ", placeholders);
            cmd.CommandText = $"""
                SELECT
                    ids.entity_id,
                    COALESCE(a.original_language, en.original_language) AS orig_lang,
                    COALESCE(NULLIF(a.title, ''), en.title) AS active_title,
                    en.title AS en_title,
                    COALESCE(NULLIF(a.overview, ''), en.overview) AS active_overview,
                    COALESCE(NULLIF(a.tagline, ''), en.tagline) AS active_tagline,
                    COALESCE(NULLIF(a.collection_name, ''), en.collection_name) AS active_collection
                FROM (SELECT DISTINCT entity_id FROM localized_metadata WHERE entity_type = $type AND entity_id IN ({inClause})) ids
                LEFT JOIN localized_metadata a ON a.entity_type = $type AND a.entity_id = ids.entity_id AND a.lang = $lang
                LEFT JOIN localized_metadata en ON en.entity_type = $type AND en.entity_id = ids.entity_id AND en.lang = 'en'
                WHERE a.entity_id IS NOT NULL OR en.entity_id IS NOT NULL;
                """;

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.GetInt32(0);
                result[id] = new LocalizedMetadataView(
                    EntityId: id,
                    OriginalLanguage: reader.IsDBNull(1) ? null : reader.GetString(1),
                    ActiveTitle: reader.IsDBNull(2) ? null : reader.GetString(2),
                    EnglishTitle: reader.IsDBNull(3) ? null : reader.GetString(3),
                    Overview: reader.IsDBNull(4) ? null : reader.GetString(4),
                    Tagline: reader.IsDBNull(5) ? null : reader.GetString(5),
                    CollectionName: reader.IsDBNull(6) ? null : reader.GetString(6));
            }
        }

        return result;
    }

    public IReadOnlySet<int> GetEntityIdsWithLanguage(string entityType, string language)
    {
        var ids = new HashSet<int>();
        var lang = NormalizeLang(language);

        using var conn = OpenReadOnly();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT entity_id
            FROM localized_metadata
            WHERE entity_type = $type AND lang = $lang
              -- A-L2: a blank-title row is not cached metadata; reporting it
              -- would make callers believe the language is present and never refetch.
              AND title IS NOT NULL AND TRIM(title) <> '';
            """;
        cmd.Parameters.AddWithValue("$type", entityType);
        cmd.Parameters.AddWithValue("$lang", lang);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ids.Add(reader.GetInt32(0));
        }

        return ids;
    }

    // Audit 2026-12-29 (M1): the upsert coalesces blanks with stored text, so
    // without an explicit clear a rematch to a different identity kept the
    // previous match's Arabic title/overview indefinitely.
    public void ClearForEntity(string entityType, int entityId)
    {
        if (entityId <= 0 || string.IsNullOrWhiteSpace(entityType)) return;
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var conn = SqliteConnections.Open(_connectionString);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM localized_metadata WHERE entity_type = $type AND entity_id = $id;";
        cmd.Parameters.AddWithValue("$type", entityType.Trim().ToLowerInvariant());
        cmd.Parameters.AddWithValue("$id", entityId);
        cmd.ExecuteNonQuery();
    }

    public void ClearForShow(int showId)
    {
        if (showId <= 0) return;
        using var gate = DatabaseWriteGate.Enter(_connectionString);
        using var conn = SqliteConnections.Open(_connectionString);
        using var tx = conn.BeginTransaction(deferred: false);
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            DELETE FROM localized_metadata
             WHERE (entity_type = 'show' AND entity_id = $show)
                OR (entity_type = 'season' AND entity_id IN
                    (SELECT id FROM tv_seasons WHERE show_id = $show))
                OR (entity_type = 'episode' AND entity_id IN
                    (SELECT e.id FROM tv_episodes e
                       JOIN tv_seasons s ON s.id = e.season_id
                      WHERE s.show_id = $show));
            """;
        cmd.Parameters.AddWithValue("$show", showId);
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    private SqliteConnection OpenReadOnly()
    {
        // Actually read-only (audit 2026-12-29): reads must not create the
        // database/WAL or take write locks. In-memory keeps its mode, like
        // CatalogUnitOfWork.ReadOnlyConnectionString.
        var builder = new SqliteConnectionStringBuilder(_connectionString);
        if (builder.Mode == SqliteOpenMode.Memory
            || string.Equals(builder.DataSource, ":memory:", StringComparison.OrdinalIgnoreCase))
        {
            return SqliteConnections.Open(_connectionString);
        }

        builder.Mode = SqliteOpenMode.ReadOnly;
        return SqliteConnections.Open(builder.ToString());
    }

    private static string NormalizeLang(string? lang)
    {
        // A-L2: regional tags (ar-EG, ar_EG) are Arabic, not English.
        if (string.IsNullOrWhiteSpace(lang))
            return "en";
        var primary = lang.Trim().Split('-', '_')[0];
        return string.Equals(primary, "ar", StringComparison.OrdinalIgnoreCase) ? "ar" : "en";
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
