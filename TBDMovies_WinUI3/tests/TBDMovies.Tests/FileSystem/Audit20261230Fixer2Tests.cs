using System;
using System.IO;
using System.Linq;
using System.Text;
using TBDMovies.Application.Diagnostics;
using TBDMovies.Domain.Core.Safety;
using TBDMovies.FileSystem.Engine;
using TBDMovies.FileSystem.Playback.Trackers;
using TBDMovies.FileSystem.Safety;
using TBDMovies.Infrastructure.Metadata.Cache;
using TBDMovies.Infrastructure.Metadata.Tmdb;
using Xunit;

namespace TBDMovies.Tests.FileSystem;

/// <summary>
/// Audit 2026-12-30 fixer F2: D-S1/D-S2/D-S3 (SafeTransferEngine),
/// D-S4 (MPC INI strict decode), security L1/L3/L6.
/// Engine tests are Windows-only (Win32 handles); the rest are portable.
/// </summary>
public sealed class Audit20261230Fixer2Tests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "tbdmovies-audit-f2-" + Guid.NewGuid().ToString("N"));

    public Audit20261230Fixer2Tests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Best effort cleanup.
        }
    }

    // ---------- D-S3: post-move identity mismatch, hash decides ----------

    [Fact]
    public void Copy_IdentityMismatchButHashMatches_IsAcceptedAndFinalizes()
    {
        if (!OperatingSystem.IsWindows()) return;

        var source = Path.Combine(_root, "source.mkv");
        var destination = Path.Combine(_root, "destination.mkv");
        File.WriteAllText(source, "hello unstable file index");
        var mtime = new DateTime(2021, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(source, mtime);

        var byPathIdentityReads = 0;
        using var engine = new SafeTransferEngine(forceCopy: true)
        {
            // Simulate a redirector reporting a different FileIndex after
            // the rename: content is ours, identity does not match temp.
            DestinationIdentityResolverForTesting = id =>
            {
                byPathIdentityReads++;
                return new SourceIdentity(id.Size, id.MTimeNs, id.Dev, id.Ino + 999999);
            }
        };
        var identity = WindowsNative.Identity(source);
        var prepared = engine.Prepare(source, destination, identity, "audit-f2-ds3-accept");
        Assert.Equal(1, byPathIdentityReads);
        // Review MF3: Finalize must complete on hold identity + re-hash
        // alone for the copy strategy — an unstable by-path FileIndex
        // must not veto it one step after a successful Prepare.
        engine.FinalizeSourceRemoval(source, destination, identity, prepared, "audit-f2-ds3-accept");
        Assert.Equal(1, byPathIdentityReads);

        Assert.False(File.Exists(source));
        Assert.Equal("hello unstable file index", File.ReadAllText(destination));
        // D-S2: mtime stamped through the output handle survives the move.
        Assert.Equal(mtime, File.GetLastWriteTimeUtc(destination));
    }

    [Fact]
    public void Copy_IdentityAndHashMismatch_ThrowsAndRemovesOurCorruptCopy_SourceIntact()
    {
        if (!OperatingSystem.IsWindows()) return;

        var source = Path.Combine(_root, "source2.mkv");
        var destination = Path.Combine(_root, "destination2.mkv");
        File.WriteAllText(source, "hello swapped");

        using var engine = new SafeTransferEngine(forceCopy: true)
        {
            DestinationIdentityResolverForTesting =
                id => new SourceIdentity(id.Size, id.MTimeNs, id.Dev, id.Ino + 999999),
            DestinationHashResolverForTesting =
                _ => "0000000000000000000000000000000000000000000000000000000000000000"
        };
        var identity = WindowsNative.Identity(source);

        Assert.Throws<IOException>(() =>
            engine.Prepare(source, destination, identity, "audit-f2-ds3-reject"));
        // Review MF2: the destination here IS our renamed temp (same real
        // Dev/Ino; only the resolver faked the mismatch), so cleanup
        // identity-matches and removes our corrupt copy — leaving it
        // would orphan it and wedge every retry on DestinationExists.
        // A genuinely swapped-in file has a different Ino and is refused
        // (pinned by DeleteIfIdentityMatches_WrongInode_LeavesFile...).
        // The source stays intact for a retry.
        Assert.False(File.Exists(destination));
        Assert.Equal("hello swapped", File.ReadAllText(source));
    }

    // ---------- D-S1: handle-based cleanup, weak identity fails closed ----------

    [Fact]
    public void DeleteIfIdentityMatches_ZeroInode_NeverDeletes()
    {
        if (!OperatingSystem.IsWindows()) return;

        var path = Path.Combine(_root, "weak-identity.tmp");
        File.WriteAllText(path, "not proven ours");
        var real = WindowsNative.Identity(path);

        SafeTransferEngine.DeleteIfIdentityMatches(
            path, new SourceIdentity(real.Size, real.MTimeNs, real.Dev, ino: 0));
        Assert.True(File.Exists(path));

        SafeTransferEngine.DeleteIfIdentityMatches(path, null);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void DeleteIfIdentityMatches_WrongInode_LeavesFile_RealIdentityDeletesReadOnly()
    {
        if (!OperatingSystem.IsWindows()) return;

        var path = Path.Combine(_root, "cleanup.tmp");
        File.WriteAllText(path, "ours");
        var real = WindowsNative.Identity(path);

        SafeTransferEngine.DeleteIfIdentityMatches(
            path, new SourceIdentity(real.Size, real.MTimeNs, real.Dev, real.Ino + 424242));
        Assert.True(File.Exists(path));

        File.SetAttributes(path, FileAttributes.ReadOnly);
        SafeTransferEngine.DeleteIfIdentityMatches(path, real);
        Assert.False(File.Exists(path));
    }

    // ---------- D-S4: MPC INI strict BOM decode, UTF-32 before UTF-16 ----------

    [Fact]
    public void MpcIni_Utf32LeBom_DecodesAsUtf32AndRoundTrips()
    {
        var text = "[Settings]\r\nRecent=D:\\أفلام\\movie.mkv\r\n";
        var utf32 = new UTF32Encoding(bigEndian: false, byteOrderMark: true);
        var bytes = utf32.GetPreamble().Concat(utf32.GetBytes(text)).ToArray();
        Assert.Equal(new byte[] { 0xFF, 0xFE, 0x00, 0x00 }, bytes[..4]);

        var (decoded, encoding) = MpcWebTimelineTracker.DecodeIniBytes(bytes);
        Assert.Equal(text, decoded);
        Assert.Equal(bytes, encoding.GetPreamble().Concat(encoding.GetBytes(decoded)).ToArray());
    }

    [Fact]
    public void MpcIni_InvalidBomPayloads_ThrowInsteadOfCorrupting()
    {
        // UTF-8 BOM + invalid byte.
        Assert.Throws<DecoderFallbackException>(() =>
            MpcWebTimelineTracker.DecodeIniBytes([0xEF, 0xBB, 0xBF, (byte)'a', 0xFF]));
        // UTF-16LE BOM + odd trailing byte.
        Assert.Throws<DecoderFallbackException>(() =>
            MpcWebTimelineTracker.DecodeIniBytes([0xFF, 0xFE, (byte)'a', 0x00, (byte)'b']));
        // UTF-16LE BOM + unpaired high surrogate.
        Assert.Throws<DecoderFallbackException>(() =>
            MpcWebTimelineTracker.DecodeIniBytes([0xFF, 0xFE, 0x00, 0xD8, (byte)'a', 0x00]));
        // UTF-32LE BOM + truncated code unit.
        Assert.Throws<DecoderFallbackException>(() =>
            MpcWebTimelineTracker.DecodeIniBytes([0xFF, 0xFE, 0x00, 0x00, (byte)'a', 0x00]));
    }

    [Fact]
    public void MpcIni_ValidUtf16BeAndUtf8Bom_RoundTrip()
    {
        var text = "[Settings]\r\nName=Café\r\n";
        foreach (var source in new Encoding[]
                 {
                     new UnicodeEncoding(bigEndian: true, byteOrderMark: true),
                     new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)
                 })
        {
            var bytes = source.GetPreamble().Concat(source.GetBytes(text)).ToArray();
            var (decoded, encoding) = MpcWebTimelineTracker.DecodeIniBytes(bytes);
            Assert.Equal(text, decoded);
            Assert.Equal(bytes, encoding.GetPreamble().Concat(encoding.GetBytes(decoded)).ToArray());
        }
    }

    // ---------- L3: redaction gaps ----------

    [Theory]
    [InlineData("device_code=abc123secret&grant_type=device", "abc123secret")]
    [InlineData("user_code: WXYZ-9876", "WXYZ-9876")]
    [InlineData("{\"device_code\":\"jsonsecret42\",\"user_code\":\"ABCD\"}", "jsonsecret42")]
    [InlineData("https://cdn.example/v.mp4?sig=signingsecret&expires=1", "signingsecret")]
    [InlineData("https://cdn.example/v.mp4?signature=signingsecret2", "signingsecret2")]
    [InlineData("https://cdn.example/v.mp4?key=signingsecret3", "signingsecret3")]
    [InlineData("{\"signature\":\"jsonsigsecret\"}", "jsonsigsecret")]
    [InlineData("{\"sig\":\"jsonsigsecret2\"}", "jsonsigsecret2")]
    [InlineData("{\"key\":\"jsonkeysecret\"}", "jsonkeysecret")]
    [InlineData("\\\"signature\\\":\\\"escsigsecret\\\"", "escsigsecret")]
    [InlineData("\\\"sig\\\":\\\"escsigsecret2\\\"", "escsigsecret2")]
    [InlineData("\\\"key\\\":\\\"esckeysecret\\\"", "esckeysecret")]
    [InlineData("auth failed: Basic dXNlcjpwYXNzd29yZA==", "dXNlcjpwYXNzd29yZA==")]
    [InlineData("Basic dXNlcjpwYXNz1234", "dXNlcjpwYXNz1234")]
    public void Redact_CoversDeviceCodesSignedParamsAndBareBasic(string input, string secret)
    {
        Assert.DoesNotContain(secret, SecurityDiagnostics.Redact(input));
    }

    [Fact]
    public void Redact_KeepsBasicProseReadable()
    {
        var redacted = SecurityDiagnostics.Redact("Basic authentication failed for the share");
        Assert.Contains("Basic authentication failed", redacted);
    }

    // ---------- L6: HTTPS base-URL validation ----------

    [Fact]
    public void TmdbClient_NonHttpsBaseUrl_Throws_HttpsAccepted()
    {
        Assert.Throws<ArgumentException>(() =>
            new TmdbClient(() => "token", baseUrl: "http://api.themoviedb.org/"));
        Assert.Throws<ArgumentException>(() =>
            new TmdbClient(() => "token", baseUrl: "https://user:pass@api.themoviedb.org/"));
        Assert.Throws<ArgumentException>(() =>
            new TmdbClient(() => "token", baseUrl: "not-a-url"));
        // Review S7: hostless / query / fragment bases.
        Assert.Throws<ArgumentException>(() =>
            new TmdbClient(() => "token", baseUrl: "https:foo"));
        Assert.Throws<ArgumentException>(() =>
            new TmdbClient(() => "token", baseUrl: "https://api.themoviedb.org/?q=1"));
        Assert.Throws<ArgumentException>(() =>
            new TmdbClient(() => "token", baseUrl: "https://api.themoviedb.org/#frag"));
        using var client = new TmdbClient(() => "token", baseUrl: "https://api.themoviedb.org/");
        Assert.NotNull(client);
    }

    [Fact]
    public void DiskPosterCache_NonHttpsImageBaseUrl_ThrowsBeforeCreatingDirectory()
    {
        var cacheDir = Path.Combine(_root, "poster-cache");
        Assert.Throws<ArgumentException>(() =>
            new DiskPosterCache(cacheDir, imageBaseUrl: "http://image.tmdb.org/t/p/"));
        Assert.Throws<ArgumentException>(() =>
            new DiskPosterCache(cacheDir, imageBaseUrl: "https:foo"));
        Assert.Throws<ArgumentException>(() =>
            new DiskPosterCache(cacheDir, imageBaseUrl: "https://image.tmdb.org/t/p/?q=1"));
        Assert.Throws<ArgumentException>(() =>
            new DiskPosterCache(cacheDir, imageBaseUrl: "https://image.tmdb.org/t/p/#frag"));
        Assert.False(Directory.Exists(cacheDir));

        using var cache = new DiskPosterCache(cacheDir, imageBaseUrl: "https://image.tmdb.org/t/p/");
        Assert.True(Directory.Exists(cacheDir));
    }

    // ---------- L1: no default VLC password ----------

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void VlcTracker_MissingPassword_FailsClosed(string? password)
    {
        Assert.Throws<ArgumentException>(() => new VlcHttpTimelineTracker(8088, password!));
    }

    [Fact]
    public void VlcTracker_ExplicitPassword_Constructs()
    {
        var tracker = new VlcHttpTimelineTracker(18088, "random-session-password");
        Assert.NotNull(tracker);
    }
}
