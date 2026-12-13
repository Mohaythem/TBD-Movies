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
        using var tx = conn.BeginTransaction();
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
            if (r.EntityId <= 0) continue;
            pType.Value = r.EntityType;
            pId.Value = r.EntityId;
            pLang.Value = r.Lang;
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
            WHERE entity_type = $type AND lang = $lang;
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

    private SqliteConnection OpenReadOnly() => SqliteConnections.Open(_connectionString);

    private static string NormalizeLang(string lang) =>
        string.Equals(lang, "ar", StringComparison.OrdinalIgnoreCase) ? "ar" : "en";

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
