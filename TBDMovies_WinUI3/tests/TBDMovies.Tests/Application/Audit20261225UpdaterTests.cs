using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TBDMovies.Application.Configuration;
using TBDMovies.Application.Updates;
using Xunit;

namespace TBDMovies.Tests.Application;

/// <summary>
/// 2026-12-25 audit slice A fixes: fail-closed digest (A1), exact asset/tag URL
/// binding (A2), size + MZ enforcement (A3), header/overall timeouts (A4),
/// metadata redirects + 404 mapping (A5), future throttle timestamp (A8),
/// JSON ValueKind guards (A9), title cap / surrogate-safe truncation (A12),
/// and the pre-launch re-hash API (A7).
/// </summary>
public sealed class Audit20261225UpdaterTests : IDisposable
{
    private readonly string _tempDir;

    public Audit20261225UpdaterTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "tbd_update_audit_tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            _handler(request, cancellationToken);
    }

    private static string ReleaseJson(string assetsJson, string extraRootProps = "") => $$"""
        {
          "tag_name": "v1.2.0",
          "name": "TBD Movies v1.2.0",
          "body": "notes",
          "html_url": "https://github.com/Mohaythem/TBD-Movies/releases/tag/v1.2.0",
          "draft": false,
          "prerelease": false{{extraRootProps}},
          "assets": [ {{assetsJson}} ]
        }
        """;

    private static string ExactAssetJson(string? digest, string url =
        "https://github.com/Mohaythem/TBD-Movies/releases/download/v1.2.0/TBDMoviesSetup.exe") =>
        $$"""
        {
          "name": "TBDMoviesSetup.exe",
          "size": 42000000,
          {{(digest is null ? "" : $"\"digest\": \"{digest}\",")}}
          "browser_download_url": "{{url}}"
        }
        """;

    private static AppUpdateService MetadataService(string json) => new(
        metadataHandlerFactory: () => new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            })));

    private static AppUpdateReleaseInfo Release(
        string? expectedSha,
        long? size,
        string url = "https://github.com/Mohaythem/TBD-Movies/releases/download/v1.2.0/TBDMoviesSetup.exe",
        string assetName = "TBDMoviesSetup.exe",
        string tag = "v1.2.0") => new(
        Version: "1.2.0",
        TagName: tag,
        ReleaseTitle: "TBD Movies v1.2.0",
        ReleaseNotes: "notes",
        HtmlUrl: "https://github.com/Mohaythem/TBD-Movies/releases/tag/v1.2.0",
        InstallerDownloadUrl: url,
        InstallerAssetName: assetName,
        InstallerSizeBytes: size,
        ExpectedSha256Hex: expectedSha);

    // ---- A1: missing/empty digest fails closed ----

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Check_MissingOrEmptyDigest_IsInvalidDigestNotOffered(string? digest)
    {
        var service = MetadataService(ReleaseJson(ExactAssetJson(digest)));

        var result = await service.CheckForUpdateAsync("1.1.0");

        Assert.Equal(UpdateCheckStatus.OfflineOrFailed, result.Status);
        Assert.Equal("invalid_digest", result.ErrorCode);
        Assert.Null(result.Release);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-hex")]
    public async Task Download_MissingOrInvalidDigest_RefusedBeforeNetwork(string? expectedSha)
    {
        var networkTouched = false;
        var service = new AppUpdateService(
            downloadHandlerFactory: () => new StubHttpMessageHandler((_, _) =>
            {
                networkTouched = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }));

        var result = await service.DownloadInstallerAsync(Release(expectedSha, 100), _tempDir);

        Assert.False(result.Success);
        Assert.Equal("invalid_digest", result.ErrorCode);
        Assert.False(networkTouched);
        Assert.Empty(Directory.GetFiles(_tempDir));
    }

    // ---- A2: exact asset name + tag-bound initial URL ----

    [Fact]
    public async Task Check_LookAlikeAssetName_IsNotSelected()
    {
        var sha = new string('a', 64);
        var json = ReleaseJson($$"""
            {
              "name": "TBDMoviesEvilSetup.exe",
              "size": 42000000,
              "digest": "sha256:{{sha}}",
              "browser_download_url": "https://github.com/Mohaythem/TBD-Movies/releases/download/v1.2.0/TBDMoviesEvilSetup.exe"
            }
            """);

        var result = await MetadataService(json).CheckForUpdateAsync("1.1.0");

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.Null(result.Release!.InstallerDownloadUrl);
        Assert.Null(result.Release.ExpectedSha256Hex);
    }

    [Theory]
    // URL bound to a different tag than tag_name
    [InlineData("https://github.com/Mohaythem/TBD-Movies/releases/download/v9.9.9/TBDMoviesSetup.exe")]
    // CDN host as the initial URL (only valid as a redirect target)
    [InlineData("https://objects.githubusercontent.com/github-production-release-asset/TBDMoviesSetup.exe")]
    [InlineData("https://release-assets.githubusercontent.com/github-production-release-asset/TBDMoviesSetup.exe")]
    // Exact name but under a different repo
    [InlineData("https://github.com/OtherUser/TBD-Movies/releases/download/v1.2.0/TBDMoviesSetup.exe")]
    public async Task Check_InitialUrlNotBoundToTag_IsNotSelected(string url)
    {
        var json = ReleaseJson(ExactAssetJson("sha256:" + new string('a', 64), url));

        var result = await MetadataService(json).CheckForUpdateAsync("1.1.0");

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.Null(result.Release!.InstallerDownloadUrl);
    }

    [Theory]
    [InlineData("https://objects.githubusercontent.com/github-production-release-asset/TBDMoviesSetup.exe", "TBDMoviesSetup.exe", "v1.2.0")]
    [InlineData("https://github.com/Mohaythem/TBD-Movies/releases/download/v9.9.9/TBDMoviesSetup.exe", "TBDMoviesSetup.exe", "v1.2.0")]
    public async Task Download_InitialUrlNotBoundToTag_IsDisallowed(string url, string assetName, string tag)
    {
        var service = new AppUpdateService(
            downloadHandlerFactory: () => new StubHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));

        var result = await service.DownloadInstallerAsync(
            Release(new string('a', 64), 100, url, assetName, tag), _tempDir);

        Assert.False(result.Success);
        Assert.Equal("disallowed_url", result.ErrorCode);
    }

    [Fact]
    public async Task Download_WrongAssetName_IsMissingInstallerAsset()
    {
        var service = new AppUpdateService(
            downloadHandlerFactory: () => new StubHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));

        var result = await service.DownloadInstallerAsync(
            Release(new string('a', 64), 100, assetName: "TBDMoviesEvilSetup.exe"), _tempDir);

        Assert.False(result.Success);
        Assert.Equal("missing_installer_asset", result.ErrorCode);
    }

    // ---- A3: size enforcement + MZ header ----

    [Fact]
    public async Task Download_TruncatedBody_SizeMismatchAndPartDeleted()
    {
        var payload = Encoding.UTF8.GetBytes("MZ-truncated-installer");
        var sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        var service = new AppUpdateService(
            downloadHandlerFactory: () => new StubHttpMessageHandler((_, _) =>
            {
                var content = new ByteArrayContent(payload);
                content.Headers.ContentLength = payload.Length;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }));

        // Advertised size is larger than what actually arrives (and than
        // Content-Length): a cleanly truncated download must not pass.
        var result = await service.DownloadInstallerAsync(
            Release(sha, payload.Length + 1000), _tempDir);

        Assert.False(result.Success);
        Assert.Equal("size_mismatch", result.ErrorCode);
        Assert.Empty(Directory.GetFiles(_tempDir));
    }

    [Fact]
    public async Task Download_ReceivedShorterThanContentLength_SizeMismatch()
    {
        var payload = Encoding.UTF8.GetBytes("MZ-short-body");
        var sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        var service = new AppUpdateService(
            downloadHandlerFactory: () => new StubHttpMessageHandler((_, _) =>
            {
                var content = new ByteArrayContent(payload);
                content.Headers.ContentLength = payload.Length + 500;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }));

        // No advertised size: Content-Length alone must be enforced.
        var result = await service.DownloadInstallerAsync(Release(sha, null), _tempDir);

        Assert.False(result.Success);
        Assert.Equal("size_mismatch", result.ErrorCode);
        Assert.Empty(Directory.GetFiles(_tempDir));
    }

    [Fact]
    public async Task Download_NonMzPayload_InvalidInstaller()
    {
        var payload = Encoding.UTF8.GetBytes("NOT-A-PE-EXECUTABLE-AT-ALL");
        var sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        var service = new AppUpdateService(
            downloadHandlerFactory: () => new StubHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(payload)
                })));

        var result = await service.DownloadInstallerAsync(Release(sha, payload.Length), _tempDir);

        Assert.False(result.Success);
        Assert.Equal("invalid_installer", result.ErrorCode);
        Assert.Empty(Directory.GetFiles(_tempDir));
    }

    // ---- A4: header-phase timeout vs user cancellation ----

    [Fact]
    public async Task Download_HeaderStall_TimesOutWithDownloadTimeout()
    {
        var service = new AppUpdateService(
            downloadHandlerFactory: () => new StubHttpMessageHandler(async (_, ct) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }),
            downloadHeaderTimeout: TimeSpan.FromMilliseconds(150));

        var result = await service.DownloadInstallerAsync(Release(new string('a', 64), 100), _tempDir);

        Assert.False(result.Success);
        Assert.Equal("download_timeout", result.ErrorCode);
    }

    [Fact]
    public async Task Download_UserCancellation_StillPropagates()
    {
        var service = new AppUpdateService(
            downloadHandlerFactory: () => new StubHttpMessageHandler(async (_, ct) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }),
            downloadHeaderTimeout: TimeSpan.FromSeconds(30));

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.DownloadInstallerAsync(Release(new string('a', 64), 100), _tempDir, null, cts.Token));
    }

    // ---- A5: metadata redirects + 404 ----

    [Fact]
    public async Task Check_FollowsValidatedMetadataRedirect_AfterRepoRename()
    {
        var json = ReleaseJson(ExactAssetJson("sha256:" + new string('b', 64)));
        var requests = 0;
        var service = new AppUpdateService(
            metadataHandlerFactory: () => new StubHttpMessageHandler((req, _) =>
            {
                requests++;
                if (req.RequestUri!.AbsolutePath.Contains("/Mohaythem/"))
                {
                    var redirect = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
                    redirect.Headers.Location =
                        new Uri("https://api.github.com/repos/NewOwner/TBD-Movies/releases/latest");
                    return Task.FromResult(redirect);
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                });
            }));

        var result = await service.CheckForUpdateAsync("1.1.0");

        Assert.Equal(2, requests);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.Equal("1.2.0", result.Release!.Version);
    }

    [Fact]
    public async Task Check_DisallowedMetadataRedirect_Fails()
    {
        var service = new AppUpdateService(
            metadataHandlerFactory: () => new StubHttpMessageHandler((_, _) =>
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
                redirect.Headers.Location = new Uri("https://evil.example.com/releases/latest");
                return Task.FromResult(redirect);
            }));

        var result = await service.CheckForUpdateAsync("1.1.0");

        Assert.Equal(UpdateCheckStatus.OfflineOrFailed, result.Status);
        Assert.Equal("disallowed_redirect", result.ErrorCode);
    }

    [Fact]
    public async Task Check_NotFound_IsFailureNotUpToDate()
    {
        var service = new AppUpdateService(
            metadataHandlerFactory: () => new StubHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));

        var result = await service.CheckForUpdateAsync("1.1.0");

        Assert.Equal(UpdateCheckStatus.OfflineOrFailed, result.Status);
        Assert.Equal("no_releases", result.ErrorCode);
    }

    // ---- A8: future throttle timestamp ----

    [Fact]
    public void IsAutoCheckDue_FutureTimestamp_IsDue()
    {
        var now = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
        var service = new AppUpdateService(utcNow: () => now);

        Assert.True(service.IsAutoCheckDue(now.AddDays(7).ToString("O")));
        Assert.True(service.IsAutoCheckDue(now.AddMinutes(1).ToString("O")));
        Assert.False(service.IsAutoCheckDue(now.AddHours(-1).ToString("O")));
    }

    // ---- A9: ValueKind guards ----

    [Fact]
    public async Task Check_NonNumberSize_IsInvalidJson()
    {
        var json = ReleaseJson($$"""
            {
              "name": "TBDMoviesSetup.exe",
              "size": "42000000",
              "digest": "sha256:{{new string('a', 64)}}",
              "browser_download_url": "https://github.com/Mohaythem/TBD-Movies/releases/download/v1.2.0/TBDMoviesSetup.exe"
            }
            """);

        var result = await MetadataService(json).CheckForUpdateAsync("1.1.0");

        Assert.Equal(UpdateCheckStatus.OfflineOrFailed, result.Status);
        Assert.Equal("invalid_json", result.ErrorCode);
    }

    [Fact]
    public async Task Check_NonBooleanDraftOrPrerelease_IsInvalidJson()
    {
        var draftJson = """{ "tag_name": "v2.0.0", "draft": "false", "prerelease": false }""";
        var draftResult = await MetadataService(draftJson).CheckForUpdateAsync("1.1.0");
        Assert.Equal(UpdateCheckStatus.OfflineOrFailed, draftResult.Status);
        Assert.Equal("invalid_json", draftResult.ErrorCode);

        var preJson = """{ "tag_name": "v2.0.0", "draft": false, "prerelease": 0 }""";
        var preResult = await MetadataService(preJson).CheckForUpdateAsync("1.1.0");
        Assert.Equal(UpdateCheckStatus.OfflineOrFailed, preResult.Status);
        Assert.Equal("invalid_json", preResult.ErrorCode);
    }

    // ---- A12: title cap + surrogate-safe truncation ----

    [Fact]
    public async Task Check_LongTitleAndNotes_AreCappedSurrogateSafe()
    {
        // Surrogate pair straddling both cut points (title 256, notes 16384).
        var title = new string('x', AppUpdateService.MaxReleaseTitleChars - 1) + "\U0001F600" + "tail";
        var body = new string('y', AppUpdateService.MaxReleaseNotesChars - 1) + "\U0001F600" + "tail";
        var json = $$"""
            {
              "tag_name": "v1.2.0",
              "name": {{System.Text.Json.JsonSerializer.Serialize(title)}},
              "body": {{System.Text.Json.JsonSerializer.Serialize(body)}},
              "draft": false,
              "prerelease": false,
              "assets": [ {{ExactAssetJson("sha256:" + new string('c', 64))}} ]
            }
            """;

        var result = await MetadataService(json).CheckForUpdateAsync("1.1.0");

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        var releaseTitle = result.Release!.ReleaseTitle;
        var notes = result.Release.ReleaseNotes;
        Assert.True(releaseTitle.Length <= AppUpdateService.MaxReleaseTitleChars + 3);
        Assert.True(notes.Length <= AppUpdateService.MaxReleaseNotesChars + 4);
        Assert.False(char.IsHighSurrogate(releaseTitle[^4])); // char before "..."
        Assert.False(char.IsHighSurrogate(notes[^5])); // char before "\n..."
    }

    // ---- A7: pre-launch re-hash API ----

    [Fact]
    public async Task VerifyDownloadedInstaller_MatchesMismatchesAndMissing()
    {
        var payload = Encoding.UTF8.GetBytes("MZ-installer-bytes");
        var sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        var path = Path.Combine(_tempDir, "TBDMoviesSetup-1.2.0.exe");
        await File.WriteAllBytesAsync(path, payload);

        Assert.True(await AppUpdateService.VerifyDownloadedInstallerAsync(path, sha, CancellationToken.None));
        Assert.True(await AppUpdateService.VerifyDownloadedInstallerAsync(path, sha.ToUpperInvariant(), CancellationToken.None));
        Assert.False(await AppUpdateService.VerifyDownloadedInstallerAsync(path, new string('0', 64), CancellationToken.None));
        Assert.False(await AppUpdateService.VerifyDownloadedInstallerAsync(path, null, CancellationToken.None));
        Assert.False(await AppUpdateService.VerifyDownloadedInstallerAsync(path, "", CancellationToken.None));
        Assert.False(await AppUpdateService.VerifyDownloadedInstallerAsync(
            Path.Combine(_tempDir, "does-not-exist.exe"), sha, CancellationToken.None));

        // Swapped file after verification must be caught.
        await File.WriteAllBytesAsync(path, Encoding.UTF8.GetBytes("MZ-swapped-bytes!!"));
        Assert.False(await AppUpdateService.VerifyDownloadedInstallerAsync(path, sha, CancellationToken.None));
    }

    [Fact]
    public void PendingUpdateVersionKey_FollowsAppPrefixStyle()
    {
        Assert.Equal("app_pending_update_version", SettingsKeys.PendingUpdateVersion);
    }
}
