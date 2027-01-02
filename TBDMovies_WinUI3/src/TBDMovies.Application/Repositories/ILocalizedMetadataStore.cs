using TBDMovies.Domain.Metadata.Contracts;

namespace TBDMovies.Application.Repositories;

public sealed record LocalizedMetadataRecord(
    string EntityType,
    int EntityId,
    string Lang,
    string? OriginalLanguage,
    string? Title,
    string? Overview,
    string? Tagline = null,
    string? CollectionName = null);

public sealed record LocalizedMetadataView(
    int EntityId,
    string? OriginalLanguage,
    string? ActiveTitle,
    string? EnglishTitle,
    string? Overview,
    string? Tagline,
    string? CollectionName)
{
    public string? ResolveTitle(bool keepForeignTitlesInEnglish, bool isArabicUi, string? fallbackEnglishTitle = null)
    {
        if (isArabicUi
            && keepForeignTitlesInEnglish
            && !string.Equals(OriginalLanguage, "ar", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(EnglishTitle))
            {
                return EnglishTitle;
            }

            if (!string.IsNullOrWhiteSpace(fallbackEnglishTitle))
            {
                return fallbackEnglishTitle;
            }
        }

        return ActiveTitle;
    }
}

public interface ILocalizedMetadataStore
{
    void UpsertBilingual(
        string entityType,
        int entityId,
        string? originalLanguage,
        LocalizedMetadataEntry? english,
        LocalizedMetadataEntry? arabic);

    void UpsertBatch(IReadOnlyList<LocalizedMetadataRecord> records);

    IReadOnlyDictionary<int, LocalizedMetadataView> GetByType(string entityType, string activeLanguage);

    LocalizedMetadataView? GetOne(string entityType, int entityId, string activeLanguage);

    IReadOnlySet<int> GetEntityIdsWithLanguage(string entityType, string language);

    /// <summary>
    /// Deletes every localized row for one entity. Called on identity change
    /// (rematch) so the previous match's text cannot survive via the upsert
    /// coalesce. Default no-op for test doubles.
    /// </summary>
    void ClearForEntity(string entityType, int entityId) { }

    /// <summary>
    /// Deletes localized rows for a show and all its seasons/episodes.
    /// Called on show identity change. Default no-op for test doubles.
    /// </summary>
    void ClearForShow(int showId) { }
}
