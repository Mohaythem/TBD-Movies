using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TBDMovies.Application.Updates;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class AppUpdateServiceTests : IDisposable
{
    private readonly string _tempDir;

    public AppUpdateServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "tbd_update_tests_" + Guid.NewGuid().ToString("N"));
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

    [Theory]
    [InlineData("v1.2.0", "1.1.0", true)]
    [InlineData("1.2.0", "1.1.0.15", true)]
    [InlineData("1.1.0.1", "1.1.0", true)]
    [InlineData("1.1.0", "1.1.0.0", false)]
    [InlineData("v1.1.0", "1.1.0", false)]
    [InlineData("1.0.9", "1.1.0", false)]
    [InlineData("v1.2.0-beta.1", "1.1.0", false)]
    [InlineData("v1.2.0+build123", "1.1.0", true)]
    [InlineData("not-a-version", "1.1.0", false)]
    public void AppVersionComparer_IsNewer_HandlesThreeAndFourSegmentsAndPrereleases(
        string candidate,
        string current,
        bool expected)
    {
        Assert.Equal(expected, AppVersionComparer.IsNewer(candidate, current));
    }

    [Fact]
    public void AutoCheckThrottle_AndSkipVersion_UseInvariantUtcAndNormalizedVersions()
    {
        var now = new DateTimeOffset(2026, 12, 24, 16, 0, 0, TimeSpan.Zero);
        var service = new AppUpdateService(utcNow: () => now);

        Assert.True(service.IsAutoCheckDue(null));
        Assert.True(service.IsAutoCheckDue("invalid-timestamp"));
        Assert.False(service.IsAutoCheckDue(now.AddHours(-23).ToString("O")));
        Assert.True(service.IsAutoCheckDue(now.AddHours(-24).ToString("O")));

        Assert.True(AppUpdateService.IsVersionSkipped("v1.2.0", "1.2.0.0"));
        Assert.False(AppUpdateService.IsVersionSkipped("1.2.1", "1.2.0"));
    }

    [Fact]
    public async Task CheckForUpdateAsync_ParsesNewerRelease_AndSelectsWindowsX64Installer()
    {
        var validSha = new string('a', 64);
        var json = $$"""
        {
          "tag_name": "v1.2.0",
          "name": "TBD Movies v1.2.0",
          "body": "## What's New\n- Auto updates!",
          "html_url": "https://github.com/Mohaythem/TBD-Movies/releases/tag/v1.2.0",
          "draft": false,
          "prerelease": false,
          "assets": [
            {
              "name": "TBDMoviesSetup-arm64.exe",
              "size": 1024,
              "browser_download_url": "https://github.com/Mohaythem/TBD-Movies/releases/download/v1.2.0/TBDMoviesSetup-arm64.exe"
            },
            {
              "name": "TBDMoviesSetup.exe",
              "size": 42000000,
              "digest": "sha256:{{validSha}}",
              "browser_download_url": "https://github.com/Mohaythem/TBD-Movies/releases/download/v1.2.0/TBDMoviesSetup.exe"
            }
          ]
        }
        """;

        var service = new AppUpdateService(
            metadataHandlerFactory: () => new StubHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                })));

        var result = await service.CheckForUpdateAsync("1.1.0");

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.NotNull(result.Release);
        Assert.Equal("1.2.0", result.Release!.Version);
        Assert.Equal("TBDMoviesSetup.exe", result.Release.InstallerAssetName);
        Assert.Equal(validSha, result.Release.ExpectedSha256Hex);
        Assert.Contains("Auto updates!", result.Release.ReleaseNotes);
    }

    [Fact]
    public async Task CheckForUpdateAsync_FailsClosedOnMalformedDigest_AndHandles404And429()
    {
        var badDigestJson = """
        {
          "tag_name": "v1.2.0",
          "name": "v1.2.0",
          "draft": false,
          "prerelease": false,
          "assets": [
            {
              "name": "TBDMoviesSetup.exe",
              "digest": "md5:1234",
              "browser_download_url": "https://github.com/Mohaythem/TBD-Movies/releases/download/v1.2.0/TBDMoviesSetup.exe"
            }
          ]
        }
        """;

        var badService = new AppUpdateService(
            metadataHandlerFactory: () => new StubHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(badDigestJson, Encoding.UTF8, "application/json")
                })));
        var badResult = await badService.CheckForUpdateAsync("1.1.0");
        Assert.Equal(UpdateCheckStatus.OfflineOrFailed, badResult.Status);
        Assert.Equal("invalid_digest", badResult.ErrorCode);

        var notFoundService = new AppUpdateService(
            metadataHandlerFactory: () => new StubHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
        var notFoundResult = await notFoundService.CheckForUpdateAsync("1.1.0");
        // 404 (repo private/renamed, no stable release) is a failure, not "up to date".
        Assert.Equal(UpdateCheckStatus.OfflineOrFailed, notFoundResult.Status);
        Assert.Equal("no_releases", notFoundResult.ErrorCode);

        var rateLimitedService = new AppUpdateService(
            metadataHandlerFactory: () => new StubHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests))));
        var rateResult = await rateLimitedService.CheckForUpdateAsync("1.1.0");
        Assert.Equal(UpdateCheckStatus.RateLimited, rateResult.Status);
    }

    [Fact]
    public async Task DownloadInstallerAsync_FollowsAllowedRedirect_VerifiesSha256_AndCleansOldFiles()
    {
        var payload = Encoding.UTF8.GetBytes("MZ-FAKE-INNO-SETUP-PAYLOAD-FOR-TEST-1234567890");
        var expectedSha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();

        var oldInstaller = Path.Combine(_tempDir, "TBDMoviesSetup-1.0.0.exe");
        File.WriteAllText(oldInstaller, "old");

        var seenUris = new List<string>();
        var service = new AppUpdateService(
            downloadHandlerFactory: () => new StubHttpMessageHandler((req, _) =>
            {
                seenUris.Add(req.RequestUri!.AbsoluteUri);
                if (req.RequestUri.Host == "github.com")
                {
                    var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                    redirect.Headers.Location = new Uri("https://objects.githubusercontent.com/github-production-release-asset/TBDMoviesSetup.exe");
                    return Task.FromResult(redirect);
                }

                var content = new ByteArrayContent(payload);
                content.Headers.ContentLength = payload.Length;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }));

        var release = new AppUpdateReleaseInfo(
            Version: "1.2.0",
            TagName: "v1.2.0",
            ReleaseTitle: "TBD Movies v1.2.0",
            ReleaseNotes: "notes",
            HtmlUrl: "https://github.com/Mohaythem/TBD-Movies/releases/tag/v1.2.0",
            InstallerDownloadUrl: "https://github.com/Mohaythem/TBD-Movies/releases/download/v1.2.0/TBDMoviesSetup.exe",
            InstallerAssetName: "TBDMoviesSetup.exe",
            InstallerSizeBytes: payload.Length,
            ExpectedSha256Hex: expectedSha);

        var reported = new List<UpdateDownloadProgress>();
        var progress = new SynchronousProgress<UpdateDownloadProgress>(p => reported.Add(p));

        var result = await service.DownloadInstallerAsync(release, _tempDir, progress);

        Assert.True(result.Success);
        Assert.Equal(expectedSha, result.Sha256Hex);
        Assert.NotNull(result.InstallerFilePath);
        Assert.True(File.Exists(result.InstallerFilePath!));
        Assert.False(File.Exists(oldInstaller));
        Assert.Equal(2, seenUris.Count);
        Assert.NotEmpty(reported);
    }

    [Fact]
    public async Task DownloadInstallerAsync_RejectsDisallowedRedirect_AndDeletesPartOnHashMismatch()
    {
        var evilService = new AppUpdateService(
            downloadHandlerFactory: () => new StubHttpMessageHandler((_, _) =>
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://evil.example.com/malware.exe");
                return Task.FromResult(redirect);
            }));

        var release = new AppUpdateReleaseInfo(
            Version: "1.2.0",
            TagName: "v1.2.0",
            ReleaseTitle: "v1.2.0",
            ReleaseNotes: "",
            HtmlUrl: "https://github.com/Mohaythem/TBD-Movies/releases/tag/v1.2.0",
            InstallerDownloadUrl: "https://github.com/Mohaythem/TBD-Movies/releases/download/v1.2.0/TBDMoviesSetup.exe",
            InstallerAssetName: "TBDMoviesSetup.exe",
            InstallerSizeBytes: 100,
            ExpectedSha256Hex: new string('0', 64));

        var evilResult = await evilService.DownloadInstallerAsync(release, _tempDir);
        Assert.False(evilResult.Success);
        Assert.Equal("disallowed_redirect", evilResult.ErrorCode);

        var tamperedPayload = Encoding.UTF8.GetBytes("MZtampered");
        var mismatchService = new AppUpdateService(
            downloadHandlerFactory: () => new StubHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(tamperedPayload)
                })));

        // Same size + MZ header, so the hash check is what must reject it.
        var mismatchRelease = release with { InstallerSizeBytes = tamperedPayload.Length };
        var mismatchResult = await mismatchService.DownloadInstallerAsync(mismatchRelease, _tempDir);
        Assert.False(mismatchResult.Success);
        Assert.Equal("sha256_mismatch", mismatchResult.ErrorCode);
        Assert.Empty(Directory.GetFiles(_tempDir));
    }

    [Fact]
    public void IsAllowedDownloadUrl_RejectsHttpNon443UserInfoAndWrongRepos()
    {
        var service = new AppUpdateService();

        Assert.True(service.IsAllowedDownloadUrl("https://github.com/Mohaythem/TBD-Movies/releases/download/v1.2.0/TBDMoviesSetup.exe"));
        Assert.True(service.IsAllowedDownloadUrl("https://objects.githubusercontent.com/abc/TBDMoviesSetup.exe"));
        Assert.True(service.IsAllowedDownloadUrl("https://release-assets.githubusercontent.com/abc/TBDMoviesSetup.exe"));

        Assert.False(service.IsAllowedDownloadUrl("http://github.com/Mohaythem/TBD-Movies/releases/download/v1.2.0/TBDMoviesSetup.exe"));
        Assert.False(service.IsAllowedDownloadUrl("https://github.com:8443/Mohaythem/TBD-Movies/releases/download/v1.2.0/TBDMoviesSetup.exe"));
        Assert.False(service.IsAllowedDownloadUrl("https://user:pass@github.com/Mohaythem/TBD-Movies/releases/download/v1.2.0/TBDMoviesSetup.exe"));
        Assert.False(service.IsAllowedDownloadUrl("https://github.com/OtherUser/OtherRepo/releases/download/v1.2.0/TBDMoviesSetup.exe"));
        Assert.False(service.IsAllowedDownloadUrl("https://evil.example.com/TBDMoviesSetup.exe"));
    }

    [Fact]
    public async Task CheckForUpdateAsync_IgnoresDraftAndPrerelease()
    {
        var draftJson = """{ "tag_name": "v2.0.0", "draft": true, "prerelease": false }""";
        var draftService = new AppUpdateService(
            metadataHandlerFactory: () => new StubHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(draftJson, Encoding.UTF8, "application/json")
                })));
        Assert.Equal(UpdateCheckStatus.UpToDate, (await draftService.CheckForUpdateAsync("1.1.0")).Status);

        var preJson = """{ "tag_name": "v2.0.0", "draft": false, "prerelease": true }""";
        var preService = new AppUpdateService(
            metadataHandlerFactory: () => new StubHttpMessageHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(preJson, Encoding.UTF8, "application/json")
                })));
        Assert.Equal(UpdateCheckStatus.UpToDate, (await preService.CheckForUpdateAsync("1.1.0")).Status);
    }

    [Fact]
    public void InstallerScript_AndUiFlow_MatchSilentAutoUpdateRelaunchContract()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var iss = File.ReadAllText(Path.Combine(repoRoot, "packaging", "TBD-Movies.iss"));
        var flow = File.ReadAllText(Path.Combine(repoRoot, "src", "TBDMovies.UI", "Helpers", "AppUpdateFlow.cs"));

        Assert.Contains("WizardSilent and (ExpandConstant('{param:AUTOUPDATE|0}') = '1')", iss);
        Assert.Contains("Flags: nowait skipifnotsilent; Check: IsAutoUpdate", iss);
        Assert.DoesNotContain("Flags: nowait postinstall; Check: IsAutoUpdate", iss);

        Assert.Contains("using TBDMovies.Application.Diagnostics;", flow);
        Assert.Contains("App.ReleaseSingleInstanceMutexForUpdate()", flow);
        Assert.Contains("AppServices.Shutdown()", flow);
        Assert.Contains("/AUTOUPDATE=1", flow);
        Assert.Contains("UseShellExecute = false", flow);
        Assert.Contains("dialog.Closing +=", flow);
    }

    private sealed class SynchronousProgress<T> : IProgress<T>
    {
        private readonly Action<T> _callback;
        public SynchronousProgress(Action<T> callback) => _callback = callback;
        public void Report(T value) => _callback(value);
    }
}
