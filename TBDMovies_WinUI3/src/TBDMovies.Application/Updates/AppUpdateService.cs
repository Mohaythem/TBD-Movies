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
/// fail-closed SHA-256 verification (a missing digest is an error, never an unverified
/// download), an installer asset/URL bound to the exact release tag, and culture-invariant
/// timestamps.
/// </summary>
public sealed class AppUpdateService
{
    public const string DefaultOwner = "Mohaythem";
    public const string DefaultRepo = "TBD-Movies";
    public const string InstallerAssetName = "TBDMoviesSetup.exe";
    public const int MaxMetadataBytes = 512 * 1024;
    public const long MaxInstallerBytes = 250L * 1024 * 1024;
    public const int MaxReleaseNotesChars = 16 * 1024;
    public const int MaxReleaseTitleChars = 256;
    public const int MaxRedirects = 5;
    public const int MaxMetadataRedirects = 3;
    public static readonly TimeSpan AutoCheckThrottleInterval = TimeSpan.FromHours(24);
    public static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DownloadReadStallTimeout = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan DownloadHeaderTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan OverallDownloadTimeout = TimeSpan.FromMinutes(30);

    private readonly Func<HttpMessageHandler> _metadataHandlerFactory;
    private readonly Func<HttpMessageHandler> _downloadHandlerFactory;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly string _owner;
    private readonly string _repo;
    private readonly TimeSpan _downloadHeaderTimeout;
    private readonly TimeSpan _overallDownloadTimeout;

    public AppUpdateService(
        Func<HttpMessageHandler>? metadataHandlerFactory = null,
        Func<HttpMessageHandler>? downloadHandlerFactory = null,
        Func<DateTimeOffset>? utcNow = null,
        string owner = DefaultOwner,
        string repo = DefaultRepo,
        TimeSpan? downloadHeaderTimeout = null,
        TimeSpan? overallDownloadTimeout = null)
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
        _downloadHeaderTimeout = downloadHeaderTimeout ?? DownloadHeaderTimeout;
        _overallDownloadTimeout = overallDownloadTimeout ?? OverallDownloadTimeout;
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

        var now = _utcNow();
        // A timestamp in the future (clock moved forward then corrected, DB edit)
        // must not suppress auto-check until 24 h after that future date.
        if (lastCheck > now) return true;
        return now - lastCheck >= AutoCheckThrottleInterval;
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
                Timeout = Timeout.InfiniteTimeSpan,
            };

            // One overall deadline across the whole redirect chain, distinct from
            // user cancellation (which propagates).
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(MetadataTimeout);
            var token = timeoutCts.Token;

            var currentUri = apiUri;
            for (var hop = 0; ; hop++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
                request.Headers.UserAgent.ParseAdd($"TBD-Movies/{AppVersionComparer.NormalizeNumeric(currentVersion) ?? "1.0.0"}");
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);

                if (IsRedirectStatus(response.StatusCode))
                {
                    // A renamed/transferred repo answers 301 forever; follow it,
                    // but only to validated GitHub hosts.
                    var location = response.Headers.Location;
                    if (location is null || hop >= MaxMetadataRedirects)
                    {
                        return new UpdateCheckResult(UpdateCheckStatus.OfflineOrFailed, ErrorCode: $"http_{(int)response.StatusCode}");
                    }

                    var nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                    if (!IsAllowedMetadataUrl(nextUri))
                    {
                        return new UpdateCheckResult(UpdateCheckStatus.OfflineOrFailed, ErrorCode: "disallowed_redirect");
                    }

                    currentUri = nextUri;
                    continue;
                }

                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    // Repo private/renamed or no stable release: that is a failure,
                    // not proof the user is up to date.
                    return new UpdateCheckResult(UpdateCheckStatus.OfflineOrFailed, ErrorCode: "no_releases");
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

                await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                var jsonBytes = await ReadBoundedBytesAsync(stream, MaxMetadataBytes, token).ConfigureAwait(false);
                if (jsonBytes is null)
                {
                    return new UpdateCheckResult(UpdateCheckStatus.OfflineOrFailed, ErrorCode: "metadata_too_large");
                }

                return ParseReleaseJson(jsonBytes, currentVersion);
            }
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

            // Non-boolean draft/prerelease is malformed metadata: fail closed
            // instead of silently treating it as a stable release.
            if (!TryReadOptionalBool(root, "draft", out var isDraft) ||
                !TryReadOptionalBool(root, "prerelease", out var isPrerelease))
            {
                return new UpdateCheckResult(UpdateCheckStatus.OfflineOrFailed, ErrorCode: "invalid_json");
            }

            if (isDraft || isPrerelease)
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
            else if (releaseTitle.Length > MaxReleaseTitleChars)
            {
                releaseTitle = TruncateSurrogateSafe(releaseTitle, MaxReleaseTitleChars) + "...";
            }

            var body = GetString(root, "body") ?? string.Empty;
            if (body.Length > MaxReleaseNotesChars)
            {
                body = TruncateSurrogateSafe(body, MaxReleaseNotesChars) + "\n...";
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

            if (root.TryGetProperty("assets", out var assetsProp))
            {
                if (assetsProp.ValueKind != JsonValueKind.Array)
                {
                    return new UpdateCheckResult(UpdateCheckStatus.OfflineOrFailed, ErrorCode: "invalid_json");
                }

                foreach (var asset in assetsProp.EnumerateArray())
                {
                    if (asset.ValueKind != JsonValueKind.Object) continue;
                    var name = GetString(asset, "name");
                    // Exact asset only: a look-alike name (arm64/x86/evil) never qualifies.
                    if (!string.Equals(name, InstallerAssetName, StringComparison.Ordinal)) continue;

                    var downloadUrl = GetString(asset, "browser_download_url");
                    // The initial URL must be this release's exact download path on
                    // github.com; CDN hosts are only valid as redirect targets.
                    if (!IsAllowedInitialDownloadUrl(downloadUrl, tagName)) continue;

                    long? size = null;
                    if (asset.TryGetProperty("size", out var sizeProp))
                    {
                        if (sizeProp.ValueKind != JsonValueKind.Number ||
                            !sizeProp.TryGetInt64(out var parsedSize) ||
                            parsedSize <= 0)
                        {
                            return new UpdateCheckResult(UpdateCheckStatus.OfflineOrFailed, ErrorCode: "invalid_json");
                        }

                        size = parsedSize;
                    }

                    var digestRaw = GetString(asset, "digest");
                    if (!TryParseRequiredSha256Digest(digestRaw, out var parsedDigest))
                    {
                        // Fail closed: GitHub populates `digest` for release assets,
                        // so a missing/empty/malformed digest means the installer
                        // cannot be verified — do not offer it at all.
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

        if (!string.Equals(release.InstallerAssetName, InstallerAssetName, StringComparison.Ordinal))
        {
            return new UpdateDownloadResult(false, ErrorCode: "missing_installer_asset");
        }

        // Initial URL must be this tag's exact download path on github.com;
        // CDN hosts are only acceptable as redirect targets.
        if (!IsAllowedInitialDownloadUrl(release.InstallerDownloadUrl, release.TagName))
        {
            return new UpdateDownloadResult(false, ErrorCode: "disallowed_url");
        }

        // Fail closed: no digest, no download. An unverifiable installer is
        // never written to disk, let alone launched.
        if (string.IsNullOrWhiteSpace(release.ExpectedSha256Hex) ||
            !IsValidSha256Hex(release.ExpectedSha256Hex.Trim()))
        {
            return new UpdateDownloadResult(false, ErrorCode: "invalid_digest");
        }

        var safeVersion = parsedVersion.NormalizedNumeric;
        var finalPath = Path.Combine(updatesDirectory, $"TBDMoviesSetup-{safeVersion}.exe");
        var partPath = finalPath + ".part";

        // Generous overall deadline so a slow-drip body cannot hang forever;
        // user cancellation still propagates as OperationCanceledException,
        // while deadline expiry maps to "download_timeout".
        using var overallCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        overallCts.CancelAfter(_overallDownloadTimeout);
        var downloadToken = overallCts.Token;

        try
        {
            Directory.CreateDirectory(updatesDirectory);
            CleanupOldUpdateFilesBestEffort(updatesDirectory, keepFileName: Path.GetFileName(finalPath));

            using var handler = _downloadHandlerFactory();
            using var client = new HttpClient(handler, disposeHandler: false)
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };

            var (response, sendErrorCode) = await SendWithValidatedRedirectsAsync(
                    client,
                    new Uri(release.InstallerDownloadUrl),
                    safeVersion,
                    downloadToken,
                    cancellationToken)
                .ConfigureAwait(false);

            using var responseMessage = response;
            if (responseMessage is null)
            {
                return new UpdateDownloadResult(false, ErrorCode: sendErrorCode ?? "disallowed_redirect");
            }

            if (!responseMessage.IsSuccessStatusCode)
            {
                return new UpdateDownloadResult(false, ErrorCode: $"http_{(int)responseMessage.StatusCode}");
            }

            var contentLength = responseMessage.Content.Headers.ContentLength;
            var advertisedSize = release.InstallerSizeBytes is > 0 ? release.InstallerSizeBytes : null;
            if (contentLength is not null && advertisedSize is not null &&
                contentLength.Value != advertisedSize.Value)
            {
                return new UpdateDownloadResult(false, ErrorCode: "size_mismatch");
            }

            var totalBytes = contentLength ?? advertisedSize;
            if (totalBytes is > MaxInstallerBytes)
            {
                return new UpdateDownloadResult(false, ErrorCode: "installer_too_large");
            }

            await using var responseStream = await responseMessage.Content.ReadAsStreamAsync(downloadToken).ConfigureAwait(false);
            string? computedSha256 = null;
            string? streamErrorCode = null;
            long received = 0;
            var headerBytes = new byte[2];
            var headerBytesFilled = 0;

            using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            await using (var fileStream = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                var lastReportTicks = 0L;
                var lastReportedPercent = -1.0;

                while (true)
                {
                    using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(downloadToken);
                    stallCts.CancelAfter(DownloadReadStallTimeout);

                    int read;
                    try
                    {
                        read = await responseStream.ReadAsync(buffer.AsMemory(0, buffer.Length), stallCts.Token)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        // Stall timeout or overall deadline, not user cancel.
                        streamErrorCode = "download_timeout";
                        break;
                    }

                    if (read == 0) break;

                    if (headerBytesFilled < headerBytes.Length)
                    {
                        var take = Math.Min(headerBytes.Length - headerBytesFilled, read);
                        Array.Copy(buffer, 0, headerBytes, headerBytesFilled, take);
                        headerBytesFilled += take;
                    }

                    received += read;
                    if (received > MaxInstallerBytes)
                    {
                        streamErrorCode = "installer_too_large";
                        break;
                    }

                    if ((advertisedSize is not null && received > advertisedSize.Value) ||
                        (contentLength is not null && received > contentLength.Value))
                    {
                        streamErrorCode = "size_mismatch";
                        break;
                    }

                    sha.AppendData(buffer, 0, read);
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), downloadToken).ConfigureAwait(false);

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
                    await fileStream.FlushAsync(downloadToken).ConfigureAwait(false);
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

            // A cleanly-truncated body must not pass: received must match both
            // the advertised asset size and Content-Length when they are known.
            if ((advertisedSize is not null && received != advertisedSize.Value) ||
                (contentLength is not null && received != contentLength.Value))
            {
                TryDeleteFile(partPath);
                return new UpdateDownloadResult(false, ErrorCode: "size_mismatch");
            }

            if (headerBytesFilled < 2 || headerBytes[0] != (byte)'M' || headerBytes[1] != (byte)'Z')
            {
                TryDeleteFile(partPath);
                return new UpdateDownloadResult(false, ErrorCode: "invalid_installer");
            }

            if (!string.Equals(computedSha256, release.ExpectedSha256Hex.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteFile(partPath);
                return new UpdateDownloadResult(false, ErrorCode: "sha256_mismatch");
            }

            File.Move(partPath, finalPath, overwrite: true);
            return new UpdateDownloadResult(true, InstallerFilePath: finalPath, Sha256Hex: computedSha256);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryDeleteFile(partPath);
            throw;
        }
        catch (OperationCanceledException)
        {
            // Overall download deadline expired (not user cancellation).
            TryDeleteFile(partPath);
            return new UpdateDownloadResult(false, ErrorCode: "download_timeout");
        }
        catch
        {
            TryDeleteFile(partPath);
            return new UpdateDownloadResult(false, ErrorCode: "download_failed");
        }
    }

    /// <summary>
    /// Re-hashes an already-downloaded installer immediately before launch, so a
    /// file swapped in the user-writable updates folder after download-time
    /// verification is caught. Returns false on a missing file, an empty/invalid
    /// expected digest, any IO error, or a hash mismatch; user cancellation
    /// propagates as <see cref="OperationCanceledException"/>.
    /// </summary>
    public static async Task<bool> VerifyDownloadedInstallerAsync(string path, string? expectedSha256Hex, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path) ||
            string.IsNullOrWhiteSpace(expectedSha256Hex) ||
            !IsValidSha256Hex(expectedSha256Hex.Trim()))
        {
            return false;
        }

        try
        {
            await using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            if (stream.Length == 0) return false;

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)
                        .ConfigureAwait(false)) > 0)
            {
                sha.AppendData(buffer, 0, read);
            }

            var computed = Convert.ToHexString(sha.GetHashAndReset());
            return string.Equals(computed, expectedSha256Hex.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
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

    /// <summary>
    /// Redirect-target allowlist for installer downloads: this repo's download
    /// path on github.com, or GitHub's release-asset CDN hosts. The initial URL
    /// is held to the stricter exact-tag rule in
    /// <see cref="IsAllowedInitialDownloadUrl"/>; CDN hosts are never valid there.
    /// </summary>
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

    /// <summary>
    /// The initial installer URL must be exactly
    /// <c>https://github.com/{owner}/{repo}/releases/download/{tag}/TBDMoviesSetup.exe</c>
    /// so a release cannot deliver another tag's (or another repo's) installer.
    /// Owner/repo compare case-insensitively (GitHub canonicalizes them); the
    /// tag and file name compare ordinally.
    /// </summary>
    private bool IsAllowedInitialDownloadUrl(string? rawUrl, string? tagName)
    {
        if (string.IsNullOrWhiteSpace(rawUrl) || string.IsNullOrWhiteSpace(tagName) ||
            !Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            uri.Port != 443 ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length == 6
            && string.Equals(segments[0], _owner, StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[1], _repo, StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[2], "releases", StringComparison.Ordinal)
            && string.Equals(segments[3], "download", StringComparison.Ordinal)
            && string.Equals(segments[4], tagName, StringComparison.Ordinal)
            && string.Equals(segments[5], InstallerAssetName, StringComparison.Ordinal);
    }

    private static bool IsAllowedMetadataUrl(Uri uri) =>
        string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
        && uri.Port == 443
        && string.IsNullOrEmpty(uri.UserInfo)
        && (string.Equals(uri.Host, "api.github.com", StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase));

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

    /// <summary>
    /// Sends the installer request following validated redirects. The whole
    /// header/redirect phase is bounded by <see cref="_downloadHeaderTimeout"/>
    /// so a server that accepts the connection but never sends headers cannot
    /// hang the download; expiry returns <c>download_timeout</c>, while user
    /// cancellation propagates. The returned response (when non-null) is owned
    /// by the caller.
    /// </summary>
    private async Task<(HttpResponseMessage? Response, string? ErrorCode)> SendWithValidatedRedirectsAsync(
        HttpClient client,
        Uri initialUri,
        string versionTag,
        CancellationToken downloadToken,
        CancellationToken userCancellationToken)
    {
        using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(downloadToken);
        headerCts.CancelAfter(_downloadHeaderTimeout);

        var currentUri = initialUri;
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            if (!IsAllowedDownloadUrl(currentUri.AbsoluteUri))
            {
                return (null, "disallowed_redirect");
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            request.Headers.UserAgent.ParseAdd($"TBD-Movies/{versionTag}");

            HttpResponseMessage response;
            try
            {
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!userCancellationToken.IsCancellationRequested)
            {
                return (null, "download_timeout");
            }

            if (IsRedirectStatus(response.StatusCode))
            {
                var location = response.Headers.Location;
                response.Dispose();
                if (location is null || hop == MaxRedirects)
                {
                    return (null, "disallowed_redirect");
                }

                currentUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                continue;
            }

            return (response, null);
        }

        return (null, "disallowed_redirect");
    }

    private static bool IsRedirectStatus(HttpStatusCode code) =>
        code is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static bool TryParseRequiredSha256Digest(string? raw, out string? sha256Hex)
    {
        sha256Hex = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            // Missing/empty digest fails closed (see A1): no unverified installer.
            return false;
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

    /// <summary>False when the property is present but not a JSON boolean.</summary>
    private static bool TryReadOptionalBool(JsonElement obj, string propertyName, out bool value)
    {
        value = false;
        if (!obj.TryGetProperty(propertyName, out var prop)) return true;
        if (prop.ValueKind == JsonValueKind.True)
        {
            value = true;
            return true;
        }

        return prop.ValueKind == JsonValueKind.False;
    }

    /// <summary>Truncates without splitting a surrogate pair at the cut point.</summary>
    private static string TruncateSurrogateSafe(string value, int maxChars)
    {
        if (value.Length <= maxChars) return value;
        var cut = maxChars;
        if (cut > 0 && char.IsHighSurrogate(value[cut - 1]))
        {
            cut--;
        }

        return value[..cut];
    }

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
