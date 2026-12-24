using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TBDMovies.Application.Updates;

/// <summary>
/// Culture-invariant semantic/4-segment version parser and comparator for TBD Movies releases.
/// Normalizes trailing zeros so <c>1.1.0</c> equals <c>1.1.0.0</c>, while <c>1.1.0.1 &gt; 1.1.0</c>
/// and <c>1.2.0 &gt; 1.1.0.1</c>. Strips leading <c>v</c>/<c>V</c> and <c>+build</c> metadata.
/// </summary>
public static class AppVersionComparer
{
    public readonly record struct ParsedVersion(int Major, int Minor, int Patch, int Revision, bool IsPrerelease)
        : IComparable<ParsedVersion>
    {
        public string NormalizedNumeric => Revision > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}.{Revision}")
            : string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}");

        public int CompareTo(ParsedVersion other)
        {
            var c = Major.CompareTo(other.Major);
            if (c != 0) return c;
            c = Minor.CompareTo(other.Minor);
            if (c != 0) return c;
            c = Patch.CompareTo(other.Patch);
            if (c != 0) return c;
            c = Revision.CompareTo(other.Revision);
            if (c != 0) return c;
            // Stable release > prerelease of same numeric version
            if (IsPrerelease == other.IsPrerelease) return 0;
            return IsPrerelease ? -1 : 1;
        }
    }

    public static bool TryParse(string? raw, out ParsedVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var s = raw.Trim();
        if (s.StartsWith('v') || s.StartsWith('V'))
        {
            s = s[1..];
        }

        // Strip +build metadata
        var plusIdx = s.IndexOf('+');
        if (plusIdx >= 0)
        {
            s = s[..plusIdx];
        }

        // Detect -prerelease suffix
        var isPrerelease = false;
        var dashIdx = s.IndexOf('-');
        if (dashIdx >= 0)
        {
            isPrerelease = true;
            s = s[..dashIdx];
        }

        if (string.IsNullOrWhiteSpace(s)) return false;

        var parts = s.Split('.');
        if (parts.Length < 2 || parts.Length > 4) return false;

        Span<int> nums = stackalloc int[4];
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length == 0 || !int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < 0)
            {
                return false;
            }
            nums[i] = n;
        }

        version = new ParsedVersion(nums[0], nums[1], nums[2], nums[3], isPrerelease);
        return true;
    }

    public static bool IsNewer(string? candidateVersion, string? currentVersion)
    {
        if (!TryParse(candidateVersion, out var candidate)) return false;
        if (!TryParse(currentVersion, out var current)) return false;
        if (candidate.IsPrerelease) return false;
        return candidate.CompareTo(current) > 0;
    }

    public static string? NormalizeNumeric(string? raw) =>
        TryParse(raw, out var parsed) ? parsed.NormalizedNumeric : null;
}

public enum UpdateCheckStatus
{
    UpToDate,
    UpdateAvailable,
    OfflineOrFailed,
    RateLimited
}

public sealed record AppUpdateReleaseInfo(
    string Version,
    string TagName,
    string ReleaseTitle,
    string ReleaseNotes,
    string HtmlUrl,
    string? InstallerDownloadUrl,
    string? InstallerAssetName,
    long? InstallerSizeBytes,
    string? ExpectedSha256Hex);

public sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    AppUpdateReleaseInfo? Release = null,
    string? ErrorCode = null);

public sealed record UpdateDownloadProgress(
    long BytesReceived,
    long? TotalBytes,
    double? Percent);

public sealed record UpdateDownloadResult(
    bool Success,
    string? InstallerFilePath = null,
    string? Sha256Hex = null,
    string? ErrorCode = null);

/// <summary>
/// Pure .NET 10 GitHub Releases update checker and verified streaming installer downloader.
/// Enforces HTTPS-only host allowlisting across manual redirects, bounded response sizes,
/// fail-closed SHA-256 verification when a digest is advertised, and culture-invariant timestamps.
/// </summary>
public sealed class AppUpdateService
{
    public const string DefaultOwner = "Mohaythem";
    public const string DefaultRepo = "TBD-Movies";
    public const int MaxMetadataBytes = 512 * 1024;
    public const long MaxInstallerBytes = 250L * 1024 * 1024;
    public const int MaxReleaseNotesChars = 16 * 1024;
    public const int MaxRedirects = 5;
    public static readonly TimeSpan AutoCheckThrottleInterval = TimeSpan.FromHours(24);
    public static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DownloadReadStallTimeout = TimeSpan.FromSeconds(45);

    private readonly Func<HttpMessageHandler> _metadataHandlerFactory;
    private readonly Func<HttpMessageHandler> _downloadHandlerFactory;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly string _owner;
    private readonly string _repo;

    public AppUpdateService(
        Func<HttpMessageHandler>? metadataHandlerFactory = null,
        Func<HttpMessageHandler>? downloadHandlerFactory = null,
        Func<DateTimeOffset>? utcNow = null,
        string owner = DefaultOwner,
        string repo = DefaultRepo)
    {
        _metadataHandlerFactory = metadataHandlerFactory ?? (() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(10),
        });
        _downloadHandlerFactory = downloadHandlerFactory ?? (() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(15),
        });
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _owner = owner;
        _repo = repo;
    }

    public bool IsAutoCheckDue(string? lastCheckIsoUtc)
    {
        if (string.IsNullOrWhiteSpace(lastCheckIsoUtc)) return true;
        if (!DateTimeOffset.TryParse(
                lastCheckIsoUtc.Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var lastCheck))
        {
            return true;
        }

        return _utcNow() - lastCheck >= AutoCheckThrottleInterval;
    }

    public string FormatCheckTimestampUtc() =>
        _utcNow().ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    public static bool IsVersionSkipped(string? candidateVersion, string? skippedVersion)
    {
        var a = AppVersionComparer.NormalizeNumeric(candidateVersion);
        var b = AppVersionComparer.NormalizeNumeric(skippedVersion);
        return a is not null && b is not null && string.Equals(a, b, StringComparison.Ordinal);
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync(
        string currentVersion,
        CancellationToken cancellationToken = default)
    {
        var apiUri = new Uri($"https://api.github.com/repos/{_owner}/{_repo}/releases/latest");
        try
        {
            using var handler = _metadataHandlerFactory();
            using var client = new HttpClient(handler, disposeHandler: false)
            {
                Timeout = MetadataTimeout,
            };

            using var request = new HttpRequestMessage(HttpMethod.Get, apiUri);
            request.Headers.UserAgent.ParseAdd($"TBD-Movies/{AppVersionComparer.NormalizeNumeric(currentVersion) ?? "1.0.0"}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new UpdateCheckResult(UpdateCheckStatus.UpToDate);
            }

            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                return new UpdateCheckResult(UpdateCheckStatus.RateLimited, ErrorCode: "rate_limited");
            }

            if (!response.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(UpdateCheckStatus.OfflineOrFailed, ErrorCode: $"http_{(int)response.StatusCode}");
            }

            if (response.Content.Headers.ContentLength is > MaxMetadataBytes)
            {
                return new UpdateCheckResult(UpdateCheckStatus.OfflineOrFailed, ErrorCode: "metadata_too_large");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var jsonBytes = await ReadBoundedBytesAsync(stream, MaxMetadataBytes, cancellationToken).ConfigureAwait(false);
            if (jsonBytes is null)
            {
                return new UpdateCheckResult(UpdateCheckStatus.OfflineOrFailed, ErrorCode: "metadata_too_large");
            }

            return ParseReleaseJson(jsonBytes, currentVersion);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return new UpdateCheckResult(UpdateCheckStatus.OfflineOrFailed, ErrorCode: "network_error");
        }
    }

    public UpdateCheckResult ParseReleaseJson(ReadOnlyMemory<byte> jsonUtf8, string currentVersion)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonUtf8);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new UpdateCheckResult(UpdateCheckStatus.OfflineOrFailed, ErrorCode: "invalid_json");
            }

            if ((root.TryGetProperty("draft", out var draftProp) && draftProp.ValueKind == JsonValueKind.True) ||
                (root.TryGetProperty("prerelease", out var preProp) && preProp.ValueKind == JsonValueKind.True))
            {
                return new UpdateCheckResult(UpdateCheckStatus.UpToDate);
            }

            var tagName = GetString(root, "tag_name");
            if (!AppVersionComparer.TryParse(tagName, out var parsedTag) || parsedTag.IsPrerelease)
            {
                return new UpdateCheckResult(UpdateCheckStatus.OfflineOrFailed, ErrorCode: "invalid_tag");
            }

            var normalizedVersion = parsedTag.NormalizedNumeric;
            if (!AppVersionComparer.IsNewer(normalizedVersion, currentVersion))
            {
                return new UpdateCheckResult(UpdateCheckStatus.UpToDate);
            }

            var releaseTitle = GetString(root, "name");
            if (string.IsNullOrWhiteSpace(releaseTitle))
            {
                releaseTitle = $"TBD Movies v{normalizedVersion}";
            }

            var body = GetString(root, "body") ?? string.Empty;
            if (body.Length > MaxReleaseNotesChars)
            {
                body = body[..MaxReleaseNotesChars] + "\n...";
            }

            var htmlUrl = GetString(root, "html_url");
            if (!IsAllowedReleasePageUrl(htmlUrl))
            {
                htmlUrl = $"https://github.com/{_owner}/{_repo}/releases/latest";
            }

            string? installerUrl = null;
            string? installerName = null;
            long? installerSize = null;
            string? expectedSha256 = null;

            if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsProp.EnumerateArray())
                {
                    if (asset.ValueKind != JsonValueKind.Object) continue;
                    var name = GetString(asset, "name");
                    if (!IsPreferredWindowsX64InstallerName(name)) continue;

                    var downloadUrl = GetString(asset, "browser_download_url");
                    if (!IsAllowedDownloadUrl(downloadUrl)) continue;

                    long? size = asset.TryGetProperty("size", out var sizeProp) && sizeProp.TryGetInt64(out var parsedSize) && parsedSize >= 0
                        ? parsedSize
                        : null;

                    var digestRaw = GetString(asset, "digest");
                    if (!TryParseOptionalSha256Digest(digestRaw, out var parsedDigest))
                    {
                        // Fail closed when a digest is present but malformed/unsupported
                        return new UpdateCheckResult(UpdateCheckStatus.OfflineOrFailed, ErrorCode: "invalid_digest");
                    }

                    installerUrl = downloadUrl;
                    installerName = name;
                    installerSize = size;
                    expectedSha256 = parsedDigest;
                    break;
                }
            }

            var info = new AppUpdateReleaseInfo(
                Version: normalizedVersion,
                TagName: tagName!,
                ReleaseTitle: releaseTitle,
                ReleaseNotes: body,
                HtmlUrl: htmlUrl!,
                InstallerDownloadUrl: installerUrl,
                InstallerAssetName: installerName,
                InstallerSizeBytes: installerSize,
                ExpectedSha256Hex: expectedSha256);

            return new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, Release: info);
        }
        catch
        {
            return new UpdateCheckResult(UpdateCheckStatus.OfflineOrFailed, ErrorCode: "invalid_json");
        }
    }

    public async Task<UpdateDownloadResult> DownloadInstallerAsync(
        AppUpdateReleaseInfo release,
        string updatesDirectory,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (release is null || string.IsNullOrWhiteSpace(release.InstallerDownloadUrl))
        {
            return new UpdateDownloadResult(false, ErrorCode: "missing_installer_asset");
        }

        if (!AppVersionComparer.TryParse(release.Version, out var parsedVersion))
        {
            return new UpdateDownloadResult(false, ErrorCode: "invalid_version");
        }

        if (!IsAllowedDownloadUrl(release.InstallerDownloadUrl))
        {
            return new UpdateDownloadResult(false, ErrorCode: "disallowed_url");
        }

        if (release.ExpectedSha256Hex is not null && !IsValidSha256Hex(release.ExpectedSha256Hex))
        {
            return new UpdateDownloadResult(false, ErrorCode: "invalid_digest");
        }

        var safeVersion = parsedVersion.NormalizedNumeric;
        var finalPath = Path.Combine(updatesDirectory, $"TBDMoviesSetup-{safeVersion}.exe");
        var partPath = finalPath + ".part";

        try
        {
            Directory.CreateDirectory(updatesDirectory);
            CleanupOldUpdateFilesBestEffort(updatesDirectory, keepFileName: Path.GetFileName(finalPath));

            using var handler = _downloadHandlerFactory();
            using var client = new HttpClient(handler, disposeHandler: false)
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };

            using var response = await SendWithValidatedRedirectsAsync(
                    client,
                    new Uri(release.InstallerDownloadUrl),
                    safeVersion,
                    cancellationToken)
                .ConfigureAwait(false);

            if (response is null)
            {
                return new UpdateDownloadResult(false, ErrorCode: "disallowed_redirect");
            }

            if (!response.IsSuccessStatusCode)
            {
                return new UpdateDownloadResult(false, ErrorCode: $"http_{(int)response.StatusCode}");
            }

            var totalBytes = response.Content.Headers.ContentLength ?? release.InstallerSizeBytes;
            if (totalBytes is > MaxInstallerBytes)
            {
                return new UpdateDownloadResult(false, ErrorCode: "installer_too_large");
            }

            await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            string? computedSha256 = null;
            string? streamErrorCode = null;
            long received = 0;

            using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            await using (var fileStream = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                var lastReportTicks = 0L;
                var lastReportedPercent = -1.0;

                while (true)
                {
                    using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    stallCts.CancelAfter(DownloadReadStallTimeout);

                    int read;
                    try
                    {
                        read = await responseStream.ReadAsync(buffer.AsMemory(0, buffer.Length), stallCts.Token)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        streamErrorCode = "download_timeout";
                        break;
                    }

                    if (read == 0) break;

                    received += read;
                    if (received > MaxInstallerBytes)
                    {
                        streamErrorCode = "installer_too_large";
                        break;
                    }

                    sha.AppendData(buffer, 0, read);
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);

                    if (progress is not null)
                    {
                        var nowTicks = Environment.TickCount64;
                        double? percent = totalBytes is > 0
                            ? Math.Clamp((double)received * 100.0 / totalBytes.Value, 0.0, 100.0)
                            : null;
                        var percentDelta = percent.HasValue && lastReportedPercent >= 0
                            ? Math.Abs(percent.Value - lastReportedPercent)
                            : 100.0;

                        if (nowTicks - lastReportTicks >= 100 || percentDelta >= 1.0 || (totalBytes.HasValue && received >= totalBytes.Value))
                        {
                            lastReportTicks = nowTicks;
                            if (percent.HasValue) lastReportedPercent = percent.Value;
                            progress.Report(new UpdateDownloadProgress(received, totalBytes, percent));
                        }
                    }
                }

                if (streamErrorCode is null)
                {
                    await fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                    computedSha256 = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
                }
            }

            // fileStream is now closed & disposed — safe to delete partPath on Windows
            if (streamErrorCode is not null)
            {
                TryDeleteFile(partPath);
                return new UpdateDownloadResult(false, ErrorCode: streamErrorCode);
            }

            if (received == 0 || string.IsNullOrEmpty(computedSha256))
            {
                TryDeleteFile(partPath);
                return new UpdateDownloadResult(false, ErrorCode: "empty_download");
            }

            if (release.ExpectedSha256Hex is not null &&
                !string.Equals(computedSha256, release.ExpectedSha256Hex, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteFile(partPath);
                return new UpdateDownloadResult(false, ErrorCode: "sha256_mismatch");
            }

            File.Move(partPath, finalPath, overwrite: true);
            return new UpdateDownloadResult(true, InstallerFilePath: finalPath, Sha256Hex: computedSha256);
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(partPath);
            throw;
        }
        catch
        {
            TryDeleteFile(partPath);
            return new UpdateDownloadResult(false, ErrorCode: "download_failed");
        }
    }

    public static void CleanupOldUpdateFilesBestEffort(string updatesDirectory, string? keepFileName = null)
    {
        try
        {
            if (!Directory.Exists(updatesDirectory)) return;
            foreach (var file in Directory.EnumerateFiles(updatesDirectory))
            {
                var name = Path.GetFileName(file);
                if (!string.IsNullOrEmpty(keepFileName) &&
                    string.Equals(name, keepFileName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteFile(file);
                }
            }
        }
        catch
        {
            // Best-effort cleanup only.
        }
    }

    public bool IsAllowedDownloadUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl) || !Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            uri.Port != 443 ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        var host = uri.Host;
        if (string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase))
        {
            var expectedPrefix = $"/{_owner}/{_repo}/releases/download/";
            return uri.AbsolutePath.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(host, "objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, "release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    private bool IsAllowedReleasePageUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl) || !Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && uri.Port == 443
            && string.IsNullOrEmpty(uri.UserInfo)
            && string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
            && uri.AbsolutePath.StartsWith($"/{_owner}/{_repo}/releases/", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<HttpResponseMessage?> SendWithValidatedRedirectsAsync(
        HttpClient client,
        Uri initialUri,
        string versionTag,
        CancellationToken cancellationToken)
    {
        var currentUri = initialUri;
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            if (!IsAllowedDownloadUrl(currentUri.AbsoluteUri))
            {
                return null;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            request.Headers.UserAgent.ParseAdd($"TBD-Movies/{versionTag}");

            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (IsRedirectStatus(response.StatusCode))
            {
                var location = response.Headers.Location;
                response.Dispose();
                if (location is null || hop == MaxRedirects)
                {
                    return null;
                }

                currentUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                continue;
            }

            return response;
        }

        return null;
    }

    private static bool IsRedirectStatus(HttpStatusCode code) =>
        code is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static bool IsPreferredWindowsX64InstallerName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
        if (!name.Contains("Setup", StringComparison.OrdinalIgnoreCase)) return false;
        if (name.Contains("arm64", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("x86", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return name.StartsWith("TBDMovies", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("TBD-Movies", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryParseOptionalSha256Digest(string? raw, out string? sha256Hex)
    {
        sha256Hex = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        var trimmed = raw.Trim();
        const string prefix = "sha256:";
        if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var hex = trimmed[prefix.Length..].Trim();
        if (!IsValidSha256Hex(hex))
        {
            return false;
        }

        sha256Hex = hex.ToLowerInvariant();
        return true;
    }

    private static bool IsValidSha256Hex(string hex)
    {
        if (hex.Length != 64) return false;
        for (var i = 0; i < hex.Length; i++)
        {
            var c = hex[i];
            var isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!isHex) return false;
        }
        return true;
    }

    private static string? GetString(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static async Task<byte[]?> ReadBoundedBytesAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[16384];
        int total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > maxBytes) return null;
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }
}
