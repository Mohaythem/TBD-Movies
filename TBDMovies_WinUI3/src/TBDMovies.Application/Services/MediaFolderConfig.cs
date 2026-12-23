using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TBDMovies.Application.Services;

/// <summary>
/// Content classification for a configured media root folder.
/// </summary>
public enum MediaFolderKind
{
    Auto,
    Movies,
    Tv,
    Mixed
}

/// <summary>
/// Represents a single configured media folder entry.
/// </summary>
public sealed record MediaFolderEntry(string Path, MediaFolderKind Kind, bool Enabled);

/// <summary>
/// Parses and serializes <c>ui_media_folders</c> configuration with backwards compatibility
/// for legacy JSON string arrays and newline-separated folder lists.
/// </summary>
public static class MediaFolderConfigCodec
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    /// <summary>
    /// Parses a raw <c>ui_media_folders</c> setting value into deduplicated <see cref="MediaFolderEntry"/> items.
    /// </summary>
    public static List<MediaFolderEntry> Parse(string? raw, Action<Exception>? onError = null)
    {
        var result = new List<MediaFolderEntry>();
        if (string.IsNullOrWhiteSpace(raw))
            return result;

        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var trimmed = raw.Trim();

        if (trimmed.StartsWith('[') || trimmed.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var element in doc.RootElement.EnumerateArray())
                    {
                        ParseJsonElement(element, result, seen);
                    }
                }
                else if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    ParseJsonElement(doc.RootElement, result, seen);
                }
            }
            catch (JsonException ex)
            {
                onError?.Invoke(ex);
            }

            return result;
        }

        foreach (var line in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            TryAddEntry(result, seen, line, MediaFolderKind.Auto, enabled: true);
        }

        return result;
    }

    /// <summary>
    /// Serializes media folder entries to camelCase JSON, or returns <see cref="string.Empty"/> when empty.
    /// </summary>
    public static string Serialize(IReadOnlyList<MediaFolderEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
            return string.Empty;

        var normalized = new List<MediaFolderEntry>(entries.Count);
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            if (entry is null)
                continue;

            TryAddEntry(normalized, seen, entry.Path, entry.Kind, entry.Enabled);
        }

        if (normalized.Count == 0)
            return string.Empty;

        return JsonSerializer.Serialize(normalized, SerializerOptions);
    }

    private static void ParseJsonElement(
        JsonElement element,
        List<MediaFolderEntry> result,
        Dictionary<string, int> seen)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            TryAddEntry(result, seen, element.GetString(), MediaFolderKind.Auto, enabled: true);
            return;
        }

        if (element.ValueKind != JsonValueKind.Object)
            return;

        string? path = null;
        var kind = MediaFolderKind.Auto;
        var enabled = true;

        foreach (var prop in element.EnumerateObject())
        {
            if (prop.Name.Equals("path", StringComparison.OrdinalIgnoreCase)
                && prop.Value.ValueKind == JsonValueKind.String)
            {
                path = prop.Value.GetString();
            }
            else if (prop.Name.Equals("kind", StringComparison.OrdinalIgnoreCase)
                     && prop.Value.ValueKind == JsonValueKind.String)
            {
                kind = ParseKind(prop.Value.GetString());
            }
            else if (prop.Name.Equals("enabled", StringComparison.OrdinalIgnoreCase))
            {
                // Accept a real bool and the string form a hand-edited config may carry.
                // Any other shape fails CLOSED (disabled): a folder the user meant to turn
                // off must never silently stay an enabled approved root.
                enabled = prop.Value.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.String when bool.TryParse(prop.Value.GetString(), out var parsed) => parsed,
                    _ => false
                };
            }
        }

        TryAddEntry(result, seen, path, kind, enabled);
    }

    private static MediaFolderKind ParseKind(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "movies" => MediaFolderKind.Movies,
            "tv" => MediaFolderKind.Tv,
            "mixed" => MediaFolderKind.Mixed,
            _ => MediaFolderKind.Auto
        };

    private static void TryAddEntry(
        List<MediaFolderEntry> result,
        Dictionary<string, int> seen,
        string? rawPath,
        MediaFolderKind kind,
        bool enabled)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return;

        var trimmedPath = rawPath.Trim();
        var key = NormalizePathKey(trimmedPath);
        if (seen.TryGetValue(key, out var existingIndex))
        {
            // Same folder spelled differently (trailing separator / slash direction):
            // merge instead of double-scanning, failing closed (disabled wins) so a
            // folder the user disabled never stays an enabled approved root.
            var existing = result[existingIndex];
            result[existingIndex] = existing with
            {
                Enabled = existing.Enabled && enabled,
                Kind = existing.Kind == MediaFolderKind.Auto ? kind : existing.Kind
            };
            return;
        }

        seen[key] = result.Count;
        result.Add(new MediaFolderEntry(trimmedPath, kind, enabled));
    }

    private static string NormalizePathKey(string path)
    {
        // Lexical only (no filesystem access, Windows paths stay intact on any host):
        // unify separator direction and drop trailing separators, keeping a bare root.
        var unified = path.Replace('/', '\\');
        var trimmed = unified.TrimEnd('\\');
        // Keep a bare root ("D:\", "\\") distinct from a drive-relative "D:".
        return trimmed.Length == 0 || trimmed.EndsWith(':') ? unified : trimmed;
    }
}
