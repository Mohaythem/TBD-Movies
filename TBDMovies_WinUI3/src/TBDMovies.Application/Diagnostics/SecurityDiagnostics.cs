using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using TBDMovies.Domain.Core.Safety;

namespace TBDMovies.Application.Diagnostics;

/// <summary>
/// Durable, secret-redacted diagnostic sink for security, credential migration, backup pruning,
/// and SQLite maintenance events so failures are preserved in Release builds rather than lost to Debug.WriteLine.
/// </summary>
public static partial class SecurityDiagnostics
{
    private const long MaxLogBytes = 1024 * 1024; // 1 MiB bounded log file
    private static readonly object SyncGate = new();

    // The lookbehind deliberately allows '_'/'-' before the key name so prefixed forms such as
    // TMDB_API_KEY=..., legacy_tmdb_read_access_token=... and the x-api-key header are redacted;
    // the previous [^A-Za-z0-9_-] class let exactly those leak. Over-redacting a longer word that
    // merely ends in a key name is harmless for a diagnostic log.
    [GeneratedRegex(@"(?<![A-Za-z0-9])(api[_-]?key|access[_-]?token|refresh[_-]?token|auth[_-]?token|id[_-]?token|client[_-]?secret|tmdb_read_access_token|subdl_api_key|password|passwd|device[_-]?code|user[_-]?code|pwd|secret|token|private[_-]?key|session[_-]?id|cookie|signature|sig|key)(\s*[:=]\s*|%3D)(?:(?!%26)[^&\s""';,])+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretKeyValueRegex();

    [GeneratedRegex(@"""(api[_-]?key|access[_-]?token|refresh[_-]?token|auth[_-]?token|id[_-]?token|client[_-]?secret|tmdb_read_access_token|subdl_api_key|password|passwd|device[_-]?code|user[_-]?code|secret|token|private[_-]?key|session[_-]?id|cookie|signature|sig|key)""\s*:\s*(?:""(?:\\.|[^""\\])*""|[^\s,}\]]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretJsonPropertyRegex();

    [GeneratedRegex(@"\\""(api[_-]?key|access[_-]?token|refresh[_-]?token|auth[_-]?token|id[_-]?token|client[_-]?secret|tmdb_read_access_token|subdl_api_key|password|passwd|device[_-]?code|user[_-]?code|secret|token|private[_-]?key|session[_-]?id|cookie|signature|sig|key)\\""\s*:\s*\\""[^""]*\\""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretEscapedJsonPropertyRegex();

    [GeneratedRegex(@"\bAuthorization\s*[:=]\s*(?:Bearer|Basic|Token)?\s*[^\s,;]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AuthorizationHeaderRegex();

    [GeneratedRegex(@"\b(?:Set-)?Cookie\s*:\s*[^\r\n]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CookieHeaderRegex();

    [GeneratedRegex(@"(://)[^/\s:@]+:[^/\s@]+@", RegexOptions.CultureInvariant)]
    private static partial Regex UrlUserInfoRegex();

    [GeneratedRegex(@"Bearer(?:\s+|%20)[A-Za-z0-9\-._~+/]+=*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]{2,}\.[A-Za-z0-9_-]{2,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex BareJwtRegex();

    // Audit 2026-12-30 L3: bare "Basic <base64>" without an Authorization:
    // prefix. The digit-or-padding requirement keeps prose such as
    // "Basic authentication failed" readable; real base64 credentials
    // virtually always contain a digit or end in '=' padding, and the
    // Authorization:-prefixed form is covered unconditionally above.
    [GeneratedRegex(@"\bBasic(?:\s+|%20)(?:(?=[A-Za-z0-9+/]*\d)[A-Za-z0-9+/]{8,}={0,2}|[A-Za-z0-9+/]{6,}={1,2})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BareBasicRegex();

    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var redacted = CookieHeaderRegex().Replace(text, "Cookie: [REDACTED]");
        redacted = AuthorizationHeaderRegex().Replace(redacted, "Authorization: [REDACTED]");
        redacted = UrlUserInfoRegex().Replace(redacted, "$1[REDACTED]@");
        redacted = SecretKeyValueRegex().Replace(redacted, "$1$2[REDACTED]");
        redacted = SecretJsonPropertyRegex().Replace(redacted, @"""$1"":""[REDACTED]""");
        redacted = SecretEscapedJsonPropertyRegex().Replace(redacted, "\\\"$1\\\":\\\"[REDACTED]\\\"");
        redacted = BearerTokenRegex().Replace(redacted, "Bearer [REDACTED]");
        redacted = BareBasicRegex().Replace(redacted, "Basic [REDACTED]");
        redacted = BareJwtRegex().Replace(redacted, "[REDACTED_JWT]");
        return redacted;
    }

    public static void Record(string category, Exception exception, string? dataFolder = null) =>
        Record(
            category,
            exception is null ? "Unknown error" : $"{exception.GetType().Name}: {exception.Message}",
            dataFolder);

    public static void Record(string category, string message, string? dataFolder = null)
    {
        var safeCategory = string.IsNullOrWhiteSpace(category) ? "General" : Redact(category.Trim()).Replace('\r', ' ').Replace('\n', ' ');
        var safeMessage = Redact(message).Replace('\r', ' ').Replace('\n', ' ');
        // Bound a single line so one huge exception message cannot blow past the rotation cap
        // (truncation happens after redaction, so it can never expose half a secret).
        const int MaxMessageChars = 8192;
        if (safeMessage.Length > MaxMessageChars)
        {
            safeMessage = safeMessage[..MaxMessageChars] + "…[truncated]";
        }
        var line = $"{DateTimeOffset.UtcNow:O} [{safeCategory}] {safeMessage}{Environment.NewLine}";

        System.Diagnostics.Debug.WriteLine(line);

        try
        {
            var root = ResolveDataFolder(dataFolder);
            if (string.IsNullOrWhiteSpace(root))
            {
                return;
            }

            var logDir = Path.Combine(root, "logs");
            var logPath = Path.Combine(logDir, "security_diagnostics.log");

            lock (SyncGate)
            {
                if (IsReparsePoint(root) || IsReparsePoint(logDir))
                {
                    return;
                }

                Directory.CreateDirectory(logDir);
                if (IsReparsePoint(root) || IsReparsePoint(logDir) || IsReparsePoint(logPath))
                {
                    return;
                }

                var archivePath = logPath + ".1";
                if (File.Exists(logPath))
                {
                    var info = new FileInfo(logPath);
                    if (info.Length >= MaxLogBytes)
                    {
                        if (IsReparsePoint(archivePath))
                        {
                            return;
                        }

                        ClearReadOnlyIfSafe(archivePath);
                        File.Move(logPath, archivePath, overwrite: true);
                    }
                }

                if (IsReparsePoint(logPath))
                {
                    return;
                }

                using var stream = new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.Read);
                using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                writer.Write(line);
            }
        }
        catch
        {
            // Diagnostic logging is strictly best-effort and must never throw into callers.
        }
    }

    internal static bool IsReparsePoint(string path) => PathSafetyGuards.IsReparsePoint(path);

    internal static void ClearReadOnlyIfSafe(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || IsReparsePoint(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                var attrs = File.GetAttributes(path);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
                }
            }
        }
        catch
        {
            // Best effort only.
        }
    }

    internal static string? ResolveDataFolder(string? explicitDataFolder)
    {
        if (!string.IsNullOrWhiteSpace(explicitDataFolder) && Path.IsPathFullyQualified(explicitDataFolder))
        {
            return Path.GetFullPath(explicitDataFolder);
        }

        var testRoot = Environment.GetEnvironmentVariable("TBDMOVIES_TEST_DATA_ROOT");
        if (!string.IsNullOrWhiteSpace(testRoot) && Path.IsPathFullyQualified(testRoot))
        {
            return Path.GetFullPath(testRoot);
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(localAppData)
            ? null
            : Path.Combine(localAppData, "TBD Movies");
    }
}
