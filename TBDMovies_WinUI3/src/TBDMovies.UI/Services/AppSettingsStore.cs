using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TBDMovies.Application.Diagnostics;
using TBDMovies.Application.Services;

namespace TBDMovies.UI.Services;

/// <summary>
/// The UI's own non-secret configuration, stored in the same settings table as the application's keys.
/// <para>
/// Secrets (such as TMDB tokens, Trakt OAuth tokens, and SubDL API keys) are NEVER stored here;
/// they live exclusively in OS-protected credential storage via <see cref="AppServices.Settings" />.
/// </para>
/// </summary>
internal static class AppSettingsStore
{
    private const string MediaFoldersKey = "ui_media_folders";
    private const string MovieFolderKey = "ui_movie_folder"; // legacy, imported once
    private const string ShowFolderKey = "ui_show_folder";   // legacy, imported once
    private const string LibraryViewModeKey = "ui_library_view_mode";
    private const string LibraryStateKey = "ui_library_state";
    private const string WindowBoundsKey = "ui_window_bounds";
    private const string WideNavigationPaneOpenKey = "ui_navigation_wide_pane_open";
    private const string KeepForeignTitlesInEnglishKey = "ui_keep_foreign_titles_english";
    private const string InboundFolderKey = "ui_inbound_folder";
    private const string InboundAutoScanEnabledKey = "ui_inbound_autoscan_enabled";
    private const string InboundIgnoredPathsKey = "ui_inbound_ignored_paths";
    private const string CloudPosterRefsKey = "ui_cloud_poster_refs";
    private static readonly object CloudPosterGate = new();
    // Audit 2026-12-28 M8: serializes ignored-paths read-modify-write.
    private static readonly object InboundIgnoredPathsGate = new();
    private static Dictionary<string, string>? _cloudPosterRefs;

    public static bool IsSubDlConfigured() =>
        AppServices.IsAvailable && AppServices.Settings.IsSubDlConfigured();

    public static bool SaveSubDlApiKey(string? apiKey) =>
        AppServices.IsAvailable && AppServices.Settings.SaveSubDlApiKey(apiKey);

    public static bool RemoveSubDlApiKey() =>
        AppServices.IsAvailable && AppServices.Settings.RemoveSubDlApiKey();

    public static bool ReadWideNavigationPaneOpen() =>
        NavigationPaneState.ParseWidePreference(Read(WideNavigationPaneOpenKey));

    public static bool WriteWideNavigationPaneOpen(bool isOpen) =>
        Write(WideNavigationPaneOpenKey, isOpen ? "true" : "false");

    public static bool KeepForeignTitlesInEnglish
    {
        get
        {
            var raw = Read(KeepForeignTitlesInEnglishKey);
            return string.IsNullOrWhiteSpace(raw) || !bool.TryParse(raw, out var value) || value;
        }
    }

    public static bool SetKeepForeignTitlesInEnglish(bool keepEnglish) =>
        Write(KeepForeignTitlesInEnglishKey, keepEnglish ? "true" : "false");

    public static LibraryViewMode ReadLibraryViewMode() =>
        LibraryViewModePreference.Parse(Read(LibraryViewModeKey));

    public static bool WriteLibraryViewMode(LibraryViewMode mode) =>
        Write(LibraryViewModeKey, LibraryViewModePreference.Serialize(mode));

    public static bool WriteWindowBounds(WindowBoundsState state) =>
        Write(WindowBoundsKey, WindowBoundsPreference.Serialize(state));

    public static LibraryStateSnapshot ReadLibraryState() =>
        LibraryStatePreference.Parse(Read(LibraryStateKey));

    public static bool WriteLibraryState(LibraryStateSnapshot state) =>
        Write(LibraryStateKey, LibraryStatePreference.Serialize(state));

    /// <summary>
    /// User-configured inbound folder for automatic scanning on Add Media, or null when unset.
    /// There is intentionally no default folder so the user opts in explicitly.
    /// </summary>
    public static string? InboundFolder
    {
        get
        {
            var raw = Read(InboundFolderKey);
            return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
        }
    }

    public static bool SetInboundFolder(string? path)
    {
        var normalized = string.IsNullOrWhiteSpace(path) ? null : path.Trim();
        return Write(InboundFolderKey, normalized);
    }

    /// <summary>Opt-in flag for automatic inbound and configured media folder scanning. Defaults to false.</summary>
    public static bool IsInboundAutoScanEnabled =>
        bool.TryParse(Read(InboundAutoScanEnabledKey), out var enabled) && enabled;

    public static bool SetInboundAutoScanEnabled(bool enabled) =>
        Write(InboundAutoScanEnabledKey, enabled ? "true" : "false");

    /// <summary>
    /// Fail-closed variant for the inbound auto-import path (audit 2026-12-31,
    /// 28-S7): a settings-read failure must abort the scan, never degrade to
    /// "nothing ignored" and auto-import an excluded file.
    /// </summary>
    public static IReadOnlySet<string> GetInboundIgnoredPathsOrThrow() =>
        ParseInboundIgnoredPaths(ReadOrThrow(InboundIgnoredPathsKey));

    public static IReadOnlySet<string> GetInboundIgnoredPaths() =>
        ParseInboundIgnoredPaths(Read(InboundIgnoredPathsKey));

    private static IReadOnlySet<string> ParseInboundIgnoredPaths(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        return raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(NormalizeInboundPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public static bool AddInboundIgnoredPaths(IEnumerable<string> paths)
    {
        // Audit 2026-12-28 M8: the Get->Add->Write cycle was unsynchronized;
        // concurrent adds (Add Media exclude + details-page ignore) could
        // lose one update, making the lost path auto-import-eligible again.
        // Entries are deliberately not pruned for missing files: a temporarily
        // offline drive must not resurrect an excluded path.
        lock (InboundIgnoredPathsGate)
        {
            // Review 2026-12-31: read via the fail-closed variant. The
            // swallowing read degraded a settings failure to an empty
            // set, and the write below then overwrote the whole ignored
            // set — resurrecting every excluded path. On read failure,
            // refuse the write and return false (the existing bool
            // contract: Add Media traces it; the details pages already
            // ignore the result, as they did for a failed write) instead
            // of throwing into callers whose main operation has already
            // committed.
            HashSet<string> existing;
            try
            {
                existing = new HashSet<string>(GetInboundIgnoredPathsOrThrow(), StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                SecurityDiagnostics.Record(
                    "AppSettingsStore",
                    $"Refusing to overwrite inbound ignored paths after a failed read: {ex.GetType().Name}: {ex.Message}",
                    AppServices.DataFolder);
                return false;
            }
            var added = false;
            foreach (var path in paths)
            {
                if (string.IsNullOrWhiteSpace(path)) continue;
                if (existing.Add(NormalizeInboundPath(path)))
                {
                    added = true;
                }
            }

            if (!added)
            {
                return true;
            }

            return Write(InboundIgnoredPathsKey, string.Join("\n", existing.OrderBy(p => p, StringComparer.OrdinalIgnoreCase)));
        }
    }

    public static bool AddInboundIgnoredPathsIfUnderInbound(IEnumerable<string> paths)
    {
        // Same fail-closed read as AddInboundIgnoredPaths: the swallowing
        // InboundFolder read degraded a settings failure to "no inbound
        // folder" and reported success without ignoring anything, so a
        // removed file under the inbound folder could be auto-imported
        // again. A failed read returns false; nothing is written.
        string? inboundRoot;
        try
        {
            var raw = ReadOrThrow(InboundFolderKey);
            inboundRoot = string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
        }
        catch (Exception ex)
        {
            SecurityDiagnostics.Record(
                "AppSettingsStore",
                $"Refusing inbound ignore write after a failed inbound-folder read: {ex.GetType().Name}: {ex.Message}",
                AppServices.DataFolder);
            return false;
        }

        if (string.IsNullOrWhiteSpace(inboundRoot))
        {
            return true;
        }

        var matching = paths.Where(path => IsUnderFolder(path, inboundRoot)).ToArray();
        return matching.Length == 0 || AddInboundIgnoredPaths(matching);
    }

    public static bool ClearInboundIgnoredPaths()
    {
        lock (InboundIgnoredPathsGate)
        {
            return Write(InboundIgnoredPathsKey, null);
        }
    }

    public static string? GetCloudPosterReference(bool isShow, int tmdbId)
    {
        if (tmdbId <= 0)
        {
            return null;
        }

        var key = CloudPosterKey(isShow, tmdbId);
        lock (CloudPosterGate)
        {
            var map = EnsureCloudPosterMapLocked();
            return map.TryGetValue(key, out var posterRef) && !string.IsNullOrWhiteSpace(posterRef)
                ? posterRef
                : null;
        }
    }

    public static void SaveCloudPosterReferences(IReadOnlyDictionary<(bool IsShow, int TmdbId), string> updates)
    {
        if (updates.Count == 0)
        {
            return;
        }

        lock (CloudPosterGate)
        {
            var map = EnsureCloudPosterMapLocked();
            var changed = false;
            foreach (var ((isShow, tmdbId), posterRef) in updates)
            {
                if (tmdbId <= 0 || string.IsNullOrWhiteSpace(posterRef))
                {
                    continue;
                }

                var key = CloudPosterKey(isShow, tmdbId);
                if (!map.TryGetValue(key, out var existing) || !string.Equals(existing, posterRef, StringComparison.Ordinal))
                {
                    map[key] = posterRef;
                    changed = true;
                }
            }

            if (changed && !Write(CloudPosterRefsKey, System.Text.Json.JsonSerializer.Serialize(map)))
            {
                // Audit 2026-12-28 M7: a failed persist must not leave memory
                // and DB diverged for the session; drop the cache so the
                // next read reloads what is actually stored.
                _cloudPosterRefs = null;
            }
        }
    }

    /// <summary>
    /// Audit 2026-12-28 M7: called after Clear Library Data / Restore Backup
    /// so the process-lifetime cache cannot serialize pre-clear/pre-restore
    /// poster references back into the new database.
    /// </summary>
    public static void InvalidateCloudPosterCache()
    {
        lock (CloudPosterGate)
        {
            _cloudPosterRefs = null;
        }
    }

    private static string CloudPosterKey(bool isShow, int tmdbId) =>
        $"{(isShow ? "tv" : "movie")}:{tmdbId.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    private static Dictionary<string, string> EnsureCloudPosterMapLocked()
    {
        if (_cloudPosterRefs is not null)
        {
            return _cloudPosterRefs;
        }

        var raw = Read(CloudPosterRefsKey);
        if (!string.IsNullOrWhiteSpace(raw))
        {
            try
            {
                var parsed = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(raw);
                if (parsed is not null)
                {
                    _cloudPosterRefs = new Dictionary<string, string>(parsed, StringComparer.OrdinalIgnoreCase);
                    return _cloudPosterRefs;
                }
            }
            catch
            {
                // Corrupt cache falls back cleanly to empty map.
            }
        }

        _cloudPosterRefs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        return _cloudPosterRefs;
    }

    private static bool IsUnderFolder(string? candidatePath, string folderPath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(folderPath))
        {
            return false;
        }

        try
        {
            var fullCandidate = NormalizeInboundPath(candidatePath);
            var fullFolder = NormalizeInboundPath(folderPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            return fullCandidate.StartsWith(fullFolder, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string NormalizeInboundPath(string path)
    {
        var trimmed = path.Trim();
        try
        {
            return Path.IsPathFullyQualified(trimmed) ? Path.GetFullPath(trimmed) : trimmed;
        }
        catch
        {
            return trimmed;
        }
    }

    /// <summary>The primary media root: the default Add Media scan target and the Organize destination.</summary>
    public static string? MovieFolder => ConfiguredMediaFolders.FirstOrDefault();

    /// <summary>The second configured root, kept only as an Add Media prefill fallback.</summary>
    public static string? ShowFolder => ConfiguredMediaFolders.Skip(1).FirstOrDefault();

    /// <summary>All configured media roots in order; the first enabled entry is primary.</summary>
    public static IReadOnlyList<MediaFolderEntry> ConfiguredMediaFolderEntries => LoadFolderEntries();

    /// <summary>All enabled media roots in order; the first is primary.</summary>
    public static IReadOnlyList<string> ConfiguredMediaFolders =>
        ConfiguredMediaFolderEntries
            .Where(entry => entry.Enabled)
            .Select(entry => entry.Path)
            .ToArray();

    /// <summary>Adds a root. Returns false when the path is blank or already configured (case-insensitive).</summary>
    public static bool AddMediaFolder(string path, MediaFolderKind kind = MediaFolderKind.Auto, bool enabled = true)
    {
        var normalized = path?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return false;
        }

        var entries = LoadFolderEntriesOrThrow();
        if (entries.Any(entry => string.Equals(entry.Path, normalized, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        entries.Add(new MediaFolderEntry(normalized, kind, enabled));
        SaveFolderEntriesOrThrow(entries);
        return true;
    }

    /// <summary>Updates the kind and enabled state of an existing configured root.</summary>
    public static bool UpdateMediaFolder(string path, MediaFolderKind kind, bool enabled)
    {
        var normalized = path?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return false;
        }

        var entries = LoadFolderEntriesOrThrow();
        var index = entries.FindIndex(entry => string.Equals(entry.Path, normalized, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            return false;
        }

        entries[index] = entries[index] with { Kind = kind, Enabled = enabled };
        SaveFolderEntriesOrThrow(entries);
        return true;
    }

    /// <summary>
    /// Replaces one configured root with another, preserving its position, kind, and enabled state.
    /// Returns false when the old root is not configured, the new path is blank, or the new path already exists elsewhere in the list.
    /// </summary>
    public static bool ReplaceMediaFolder(string oldPath, string newPath)
    {
        var oldNormalized = oldPath?.Trim() ?? string.Empty;
        var newNormalized = newPath?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(newNormalized))
        {
            return false;
        }

        var entries = LoadFolderEntriesOrThrow();
        var index = entries.FindIndex(entry => string.Equals(entry.Path, oldNormalized, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            return false;
        }

        // A no-op replace (same path) is allowed; a replace onto a different existing root is rejected so
        // the list cannot silently collapse two entries into one.
        if (entries.Any(entry => string.Equals(entry.Path, newNormalized, StringComparison.OrdinalIgnoreCase))
            && !string.Equals(entries[index].Path, newNormalized, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        entries[index] = entries[index] with { Path = newNormalized };
        SaveFolderEntriesOrThrow(entries);
        return true;
    }

    /// <summary>Removes a configured root. Returns false when it was not configured. Media files are untouched.</summary>
    public static bool RemoveMediaFolder(string path)
    {
        var normalized = path?.Trim() ?? string.Empty;
        var entries = LoadFolderEntriesOrThrow();
        var removed = entries.RemoveAll(entry => string.Equals(entry.Path, normalized, StringComparison.OrdinalIgnoreCase)) > 0;
        if (removed)
        {
            SaveFolderEntriesOrThrow(entries);
        }
        return removed;
    }

    private static List<MediaFolderEntry> LoadFolderEntries() =>
        ParseOrImportLegacy(Read(MediaFoldersKey), Read);

    private static List<MediaFolderEntry> LoadFolderEntriesOrThrow() =>
        ParseOrImportLegacy(ReadOrThrow(MediaFoldersKey), ReadOrThrow);

    private static List<MediaFolderEntry> ParseOrImportLegacy(string? raw, Func<string, string?> readKey)
    {
        if (raw is not null)
        {
            return MediaFolderConfigCodec.Parse(raw);
        }

        // One-time in-memory import of the legacy movie/show folder settings; persisted on first mutation.
        return NormalizeLegacy(new[] { readKey(MovieFolderKey), readKey(ShowFolderKey) });
    }

    private static List<MediaFolderEntry> NormalizeLegacy(IEnumerable<string?> paths) =>
        paths.Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => new MediaFolderEntry(path, MediaFolderKind.Auto, Enabled: true))
            .ToList();

    private static void SaveFolderEntriesOrThrow(IReadOnlyList<MediaFolderEntry> entries)
    {
        if (!AppServices.IsAvailable)
        {
            throw new IOException("The local library settings store is unavailable.");
        }

        try
        {
            // Persist string.Empty when entries.Count == 0 so Read(MediaFoldersKey) returns non-null ""
            // and never resurrects legacy MovieFolderKey / ShowFolderKey, and retire legacy keys strictly.
            var serialized = MediaFolderConfigCodec.Serialize(entries);
            AppServices.SettingsStore.Set(MediaFoldersKey, serialized, DateTimeOffset.UtcNow);
            AppServices.SettingsStore.Delete(MovieFolderKey);
            AppServices.SettingsStore.Delete(ShowFolderKey);
        }
        catch (Exception ex)
        {
            SecurityDiagnostics.Record("AppSettingsStore.SaveFolderEntriesOrThrow", ex, AppServices.DataFolder);
            if (ex is IOException)
            {
                throw;
            }
            throw new IOException("Failed to persist media folder configuration.", ex);
        }
    }

    private static string? ReadOrThrow(string key)
    {
        if (!AppServices.IsAvailable)
        {
            throw new IOException("The local library settings store is unavailable.");
        }

        try
        {
            return AppServices.SettingsStore.Get(key);
        }
        catch (Exception ex)
        {
            SecurityDiagnostics.Record("AppSettingsStore", $"Failed to read setting '{key}' for mutation: {ex.GetType().Name}: {ex.Message}", AppServices.DataFolder);
            if (ex is IOException)
            {
                throw;
            }
            throw new IOException($"Failed to read setting '{key}' for mutation.", ex);
        }
    }

    private static string? Read(string key)
    {
        try
        {
            return AppServices.IsAvailable ? AppServices.SettingsStore.Get(key) : null;
        }
        catch (Exception ex)
        {
            SecurityDiagnostics.Record("AppSettingsStore", $"Failed to read setting '{key}': {ex.GetType().Name}: {ex.Message}", AppServices.DataFolder);
            return null;
        }
    }

    private static bool Write(string key, string? value)
    {
        if (!AppServices.IsAvailable)
        {
            return false;
        }

        try
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                AppServices.SettingsStore.Delete(key);
            }
            else
            {
                AppServices.SettingsStore.Set(key, value, DateTimeOffset.UtcNow);
            }
            return true;
        }
        catch (Exception ex)
        {
            SecurityDiagnostics.Record("AppSettingsStore", $"Failed to write setting '{key}': {ex.GetType().Name}: {ex.Message}", AppServices.DataFolder);
            return false;
        }
    }
}
