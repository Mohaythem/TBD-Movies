using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;

namespace TBDMovies.Application.Services;

/// <summary>
/// Unifies network path and mapped drive classification across the application and filesystem layers.
/// Handles UNC shares (forward and backward slashes), DOS extended device paths, and mapped network drives,
/// including disconnected network drives returning <see cref="DriveType.NoRootDirectory"/>.
/// Uses a high-performance 15-second TTL cache for drive letter checks to avoid redundant kernel queries and allocations.
/// </summary>
public static class NetworkPathClassifier
{
    private static readonly ConcurrentDictionary<char, (bool IsNetwork, long ExpiryTicks)> _driveTypeCache = new();
    private static readonly TimeSpan DriveCacheTtl = TimeSpan.FromSeconds(15);

    public static bool IsNetworkPath(string? path, Func<char, DriveType>? driveTypeProvider = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;

        var trimmed = path.Trim();

        // Normalize separators for the prefix checks so mixed-slash spellings
        // (/\server\share, \/server/share, //?/UNC/...) classify the same as
        // their canonical forms instead of slipping past as "local".
        var slashed = trimmed.Replace('/', '\\');

        // Extended / device-namespace UNC: \\?\UNC\server\share, \\.\UNC\...,
        // and the same redirector reached through the NT object namespace
        // (GLOBALROOT Mup / LanmanRedirector). \\?\Volume{guid}\... can be a
        // network volume and cannot be told apart lexically, so it fails closed.
        if (slashed.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ||
            slashed.StartsWith(@"\\.\UNC\", StringComparison.OrdinalIgnoreCase) ||
            slashed.StartsWith(@"\\?\GLOBALROOT\Device\Mup\", StringComparison.OrdinalIgnoreCase) ||
            slashed.StartsWith(@"\\.\GLOBALROOT\Device\Mup\", StringComparison.OrdinalIgnoreCase) ||
            slashed.StartsWith(@"\\?\GLOBALROOT\Device\LanmanRedirector\", StringComparison.OrdinalIgnoreCase) ||
            slashed.StartsWith(@"\\.\GLOBALROOT\Device\LanmanRedirector\", StringComparison.OrdinalIgnoreCase) ||
            slashed.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) ||
            slashed.StartsWith(@"\\.\Volume{", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Standard UNC: \\server\share (any slash mix after normalization).
        if (slashed.StartsWith(@"\\", StringComparison.Ordinal) &&
            !slashed.StartsWith(@"\\?\", StringComparison.Ordinal) &&
            !slashed.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return true;
        }

        // Drive letter check: e.g. Z:\ or \\?\Z:\
        if (TryExtractDriveLetter(trimmed, out var driveLetter))
        {
            if (driveTypeProvider is not null)
            {
                try
                {
                    return IsNetworkDriveType(driveTypeProvider(driveLetter));
                }
                catch
                {
                    // Narrow fail-closed: if we cannot tell what this drive is,
                    // treat it as network so reads stay bounded by the guard
                    // instead of running unbounded inline on a possible share.
                    return true;
                }
            }

            var now = Stopwatch.GetTimestamp();
            if (_driveTypeCache.TryGetValue(driveLetter, out var cached) && now < cached.ExpiryTicks)
            {
                return cached.IsNetwork;
            }

            var isNetwork = IsNetworkDriveType(GetSystemDriveType(driveLetter));
            var expiry = now + (long)(DriveCacheTtl.TotalSeconds * Stopwatch.Frequency);
            _driveTypeCache[driveLetter] = (isNetwork, expiry);
            return isNetwork;
        }

        return false;
    }

    public static bool TryExtractDriveLetter(string? path, out char driveLetter)
    {
        driveLetter = default;
        if (string.IsNullOrWhiteSpace(path)) return false;

        // Normalize separators so mixed-slash prefixes (\\?/C:\, /\?/C:/) match too.
        var span = path.Trim().Replace('/', '\\').AsSpan();

        // Check for DOS extended device prefix: \\?\C:\ or \\.\C:\ (any slash mix)
        var hasExtendedPrefix = span.StartsWith(@"\\?\", StringComparison.Ordinal) ||
                                span.StartsWith(@"\\.\", StringComparison.Ordinal);

        if (hasExtendedPrefix && span.Length >= 6 && span[5] == ':')
        {
            var candidate = span[4];
            if (char.IsAsciiLetter(candidate))
            {
                driveLetter = char.ToUpperInvariant(candidate);
                return true;
            }
        }

        // Standard drive prefix: C:\ or C:/ or C:
        if (span.Length >= 2 && span[1] == ':')
        {
            var candidate = span[0];
            if (char.IsAsciiLetter(candidate))
            {
                driveLetter = char.ToUpperInvariant(candidate);
                return true;
            }
        }

        return false;
    }

    // Unknown fails closed (bounded reads, probe recovers); known local types
    // (Fixed/Removable/CDRom/Ram) stay local. NoRootDirectory is how a
    // disconnected mapped drive reports.
    private static bool IsNetworkDriveType(DriveType driveType) =>
        driveType is DriveType.Network or DriveType.NoRootDirectory or DriveType.Unknown;

    private static DriveType GetSystemDriveType(char driveLetter)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var driveInfo = new DriveInfo(driveLetter.ToString());
                return driveInfo.DriveType;
            }
        }
        catch
        {
            // Fallback for inaccessible or unmounted drives
        }

        return DriveType.Unknown;
    }
}
