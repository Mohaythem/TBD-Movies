using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TBDMovies.Application.Repositories;

namespace TBDMovies.Application.Services;

public static class ApprovedRootsReader
{
    public static IReadOnlyList<string> ResolveApprovedRoots(
        ISettingsRepository? settings,
        string? dataFolder = null,
        bool skipNetworkPaths = false,
        bool verifyDirectoryExists = true,
        Action<Exception>? onError = null)
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(dataFolder))
        {
            var trimmedData = dataFolder.Trim();
            if (!(skipNetworkPaths && IsNetworkPath(trimmedData)))
            {
                try
                {
                    var fullData = NormalizeRootPath(Path.GetFullPath(trimmedData));
                    if (!(skipNetworkPaths && IsNetworkPath(fullData))
                        && (!verifyDirectoryExists || Directory.Exists(fullData)))
                    {
                        roots.Add(fullData);
                    }
                }
                catch (Exception ex)
                {
                    onError?.Invoke(ex);
                }
            }
        }

        if (settings is null)
            return roots.ToList();

        try
        {
            var rawMediaFolders = settings.Get("ui_media_folders");
            if (!string.IsNullOrWhiteSpace(rawMediaFolders))
            {
                foreach (var entry in MediaFolderConfigCodec.Parse(rawMediaFolders, onError))
                {
                    if (!entry.Enabled)
                        continue;

                    TryAddRoot(roots, entry.Path, skipNetworkPaths, verifyDirectoryExists, onError);
                }
            }

            TryAddRoot(roots, settings.Get("ui_movie_folder"), skipNetworkPaths, verifyDirectoryExists, onError);
            TryAddRoot(roots, settings.Get("ui_show_folder"), skipNetworkPaths, verifyDirectoryExists, onError);
            TryAddRoot(roots, settings.Get("ui_inbound_folder"), skipNetworkPaths, verifyDirectoryExists, onError);
        }
        catch (Exception ex)
        {
            onError?.Invoke(ex);
        }

        return roots.ToList();
    }

    private static void TryAddRoot(
        HashSet<string> roots,
        string? candidate,
        bool skipNetworkPaths,
        bool verifyDirectoryExists,
        Action<Exception>? onError)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return;
        var trimmed = candidate.Trim();
        if (!Path.IsPathFullyQualified(trimmed)) return;
        if (skipNetworkPaths && IsNetworkPath(trimmed)) return;

        try
        {
            var fullPath = NormalizeRootPath(Path.GetFullPath(trimmed));
            if (!verifyDirectoryExists || IsNetworkPath(fullPath) || Directory.Exists(fullPath))
            {
                roots.Add(fullPath);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            onError?.Invoke(ex);
        }
    }

    private static string NormalizeRootPath(string path)
    {
        while (path.Length > 1 && (path[^1] == '\\' || path[^1] == '/'))
        {
            // Preserve Windows drive roots such as "C:\" or "C:/" and bare "\\" prefix.
            if (path.Length == 3 && char.IsLetter(path[0]) && path[1] == ':')
                break;

            if (path.Length == 2 && path[0] == '\\' && path[1] == '\\')
                break;

            path = path[..^1];
        }

        return path;
    }

    public static bool IsNetworkPath(string path) =>
        NetworkPathClassifier.IsNetworkPath(path);
}
