using System;
using System.IO;

namespace TBDMovies.Domain.Core.Safety;

/// <summary>
/// Shared filesystem path safety checks used across Domain, Application, FileSystem, and Infrastructure.
/// </summary>
public static class PathSafetyGuards
{
    public static bool HasAlternateDataStream(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        int allowedDriveColonIndex = -1;
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) && path.Length >= 6 && char.IsLetter(path[4]) && path[5] == ':')
        {
            allowedDriveColonIndex = 5;
        }
        else if (path.Length >= 2 && char.IsLetter(path[0]) && path[1] == ':')
        {
            allowedDriveColonIndex = 1;
        }

        int colonIndex = path.IndexOf(':');
        while (colonIndex != -1)
        {
            if (colonIndex != allowedDriveColonIndex)
            {
                return true;
            }

            colonIndex = path.IndexOf(':', colonIndex + 1);
        }

        return false;
    }

    public static bool IsReparsePoint(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            var fi = new FileInfo(path);
            if (fi.LinkTarget is not null)
            {
                return true;
            }

            var di = new DirectoryInfo(path);
            if (di.LinkTarget is not null)
            {
                return true;
            }

            if (fi.Exists || di.Exists)
            {
                return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
            }

            var attrs = fi.Attributes;
            return attrs != (FileAttributes)(-1) && (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            // Audit 2026-12-29 D: fail closed. Callers use this as a safety
            // gate (backup restore, poster cache eviction, CSV import,
            // sidecar planning); "could not determine" must read as
            // "treat as a link", not as "safe regular file". A simply
            // nonexistent path does not throw above and still returns false.
            return true;
        }
    }

    public static bool IsReparsePoint(FileSystemInfo info)
    {
        if (info is null)
        {
            return false;
        }

        try
        {
            if (info.LinkTarget is not null)
            {
                return true;
            }

            var attrs = info.Attributes;
            return attrs != (FileAttributes)(-1) && (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            // Fail closed; see the string overload.
            return true;
        }
    }
}
