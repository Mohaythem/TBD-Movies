using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace TBDMovies.FileSystem.Playback.Trackers;

public sealed partial class MpcWebTimelineTracker : IPlayerTimelineTracker
{
    private static readonly HttpClient SharedClient = new()
    {
        Timeout = TimeSpan.FromMilliseconds(800)
    };

    private readonly int _port;
    private readonly string _url;
    private bool _disposed;

    public MpcWebTimelineTracker(int port = 13579)
    {
        // Audit 2026-12-29 D: an out-of-range port from a hand-edited INI or
        // registry DWORD (>65535) produced an invalid URL and silently dead
        // tracking; VlcHttpTimelineTracker already range-checks.
        _port = IsValidPort(port) ? port : 13579;
        _url = $"http://127.0.0.1:{_port}/variables.html";
    }

    public async Task<PlayerTimelineSnapshot?> PollAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return null;

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromMilliseconds(800));

            // Audit 2026-12-31 D-M3: bounded body read. GetStringAsync
            // buffered the whole response; a local process squatting the
            // player port could stream hundreds of MB inside the 800 ms
            // deadline on loopback. variables.html is a few KB.
            using var httpResponse = await SharedClient
                .GetAsync(_url, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false);
            if (!httpResponse.IsSuccessStatusCode) return null;

            var response = await ReadBoundedStringAsync(httpResponse.Content, cts.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(response)) return null;

            return ParseVariablesHtml(response);
        }
        catch
        {
            return null;
        }
    }

    // Audit 2026-12-31 D-M3: hard cap on the response body; anything larger
    // is not MPC's variables page and the poll simply fails (null).
    internal const int MaxResponseBytes = 256 * 1024;

    internal static async Task<string?> ReadBoundedStringAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is { } length && length > MaxResponseBytes)
        {
            return null;
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    public static PlayerTimelineSnapshot? ParseVariablesHtml(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;

        var posMatch = PositionRegex().Match(html);
        if (!posMatch.Success || !double.TryParse(posMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var posMs))
        {
            return null;
        }

        double? durationSeconds = null;
        var durMatch = DurationRegex().Match(html);
        if (durMatch.Success && double.TryParse(durMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var durMs) && durMs > 0)
        {
            durationSeconds = durMs / 1000.0;
        }

        var isPaused = false;
        var stateMatch = StateRegex().Match(html);
        if (stateMatch.Success && int.TryParse(stateMatch.Groups[1].Value, out var state))
        {
            isPaused = state == 1; // 1 = Paused, 2 = Playing, 0 = Stopped
        }

        return new PlayerTimelineSnapshot(
            PositionSeconds: Math.Max(0, posMs / 1000.0),
            DurationSeconds: durationSeconds,
            IsPaused: isPaused);
    }

    /// <summary>
    /// A-M3: an INI file beside the exe means portable mode — MPC reads the INI,
    /// not the registry. The INI port (or the default we write into the INI) must
    /// win; letting a stale registry WebServerPort override it made the tracker
    /// poll a port nothing listened on, freezing the session at the start position.
    /// Review 2026-12-27 #17: <paramref name="iniFileExists"/> means a
    /// flavor-matching INI was successfully read — an unreadable INI must not
    /// suppress (or overwrite) the registry port.
    /// </summary>
    internal static bool IsValidPort(int port) => port is > 0 and <= 65535;

    internal static int ResolveTargetPort(bool iniFileExists, int iniPort, int registryPort)
    {
        if (iniFileExists)
        {
            return IsValidPort(iniPort) ? iniPort : 13579;
        }

        return IsValidPort(registryPort) ? registryPort : 13579;
    }

    /// <summary>
    /// Review 2026-12-27 #17: only INI names matching the exe's flavor count
    /// as portable mode. MPC-BE beside a lone mpc-hc.ini (or vice versa) reads
    /// the registry, so treating the other flavor's INI as authoritative made
    /// the tracker poll a dead port. The exact exe-stem INI is preferred,
    /// then the same flavor's other bitness; an unrecognized exe name only
    /// matches its own stem INI.
    /// </summary>
    internal static string[] IniCandidatesForExe(string exePath)
    {
        var stem = Path.GetFileNameWithoutExtension(exePath) ?? string.Empty;
        if (stem.Contains("mpc-be", StringComparison.OrdinalIgnoreCase))
        {
            return stem.Contains("64", StringComparison.Ordinal)
                ? ["mpc-be64.ini", "mpc-be.ini"]
                : ["mpc-be.ini", "mpc-be64.ini"];
        }

        if (stem.Contains("mpc-hc", StringComparison.OrdinalIgnoreCase))
        {
            return stem.Contains("64", StringComparison.Ordinal)
                ? ["mpc-hc64.ini", "mpc-hc.ini"]
                : ["mpc-hc.ini", "mpc-hc64.ini"];
        }

        return stem.Length == 0
            ? Array.Empty<string>()
            : new[] { stem + ".ini" };
    }

    public static int ConfigureWebInterface(string exePath)
    {
        var targetPort = 13579;
        var iniFileExists = false;

        // 1. Check and configure INI files (isolated in try-catch to prevent Program Files permission errors from stopping Registry write)
        try
        {
            var exeDir = Path.GetDirectoryName(exePath);
            if (!string.IsNullOrWhiteSpace(exeDir))
            {
                foreach (var iniName in IniCandidatesForExe(exePath))
                {
                    var iniPath = Path.Combine(exeDir, iniName);
                    if (!File.Exists(iniPath))
                    {
                        continue;
                    }

                    string content;
                    System.Text.Encoding iniEncoding;
                    try
                    {
                        (content, iniEncoding) = ReadIniText(iniPath);
                    }
                    catch (Exception ex)
                    {
                        // #17: unreadable INI — do not claim portable mode.
                        // iniFileExists stays false so the registry port is
                        // used and left intact instead of overwritten with
                        // the default. Do not fall through to another INI
                        // name: this is the file MPC would read.
                        Trace.WriteLine($"[MpcWebTimelineTracker] INI file unreadable, falling back to registry port: {ex.Message}");
                        break;
                    }

                    // Only a successfully read, flavor-matching INI counts.
                    iniFileExists = true;
                    var iniPort = TryReadPortFromSettingsSection(content, out var parsedPort) ? parsedPort : 0;
                    targetPort = ResolveTargetPort(iniFileExists: true, iniPort, registryPort: 0);

                    var updated = UpdateIniSettingsSection(content, targetPort);

                    if (!string.Equals(content, updated, StringComparison.Ordinal))
                    {
                        WriteIniText(iniPath, updated, iniEncoding);
                    }
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[MpcWebTimelineTracker] INI file configuration skipped (permissions/path): {ex.Message}");
        }

        // 2. Windows Registry Configuration (HKCU - user writable without admin rights)
        try
        {
            // Flavor from the exe file name only, matching IniCandidatesForExe
            // (a folder named mpc-be must not flip an MPC-HC exe to BE keys).
            var regKeyPath = (Path.GetFileName(exePath) ?? string.Empty)
                    .Contains("mpc-be", StringComparison.OrdinalIgnoreCase)
                ? @"Software\MPC-BE\Settings"
                : @"Software\MPC-HC\MPC-HC\Settings";

            using var key = Registry.CurrentUser.CreateSubKey(regKeyPath, writable: true);
            if (key != null)
            {
                var existingPort = key.GetValue("WebServerPort");
                var registryPort = existingPort switch
                {
                    int p when p > 0 => p,
                    string s when int.TryParse(s, out var sp) && sp > 0 => sp,
                    _ => 0
                };
                // A-M3: portable (INI) mode wins over the registry; the registry
                // value below is then aligned to the port MPC will actually use.
                targetPort = iniFileExists
                    ? targetPort
                    : ResolveTargetPort(iniFileExists: false, iniPort: 0, registryPort);

                // Check-before-write to avoid redundant disk writes and file lock contention
                var curEnable = key.GetValue("EnableWebServer");
                if (curEnable is not int ce || ce != 1)
                {
                    key.SetValue("EnableWebServer", 1, RegistryValueKind.DWord);
                }

                var curWeb = key.GetValue("WebServer");
                if (curWeb is not int cw || cw != 1)
                {
                    key.SetValue("WebServer", 1, RegistryValueKind.DWord);
                }

                var curLocal = key.GetValue("WebServerLocalhostOnly");
                if (curLocal is not int cl || cl != 1)
                {
                    key.SetValue("WebServerLocalhostOnly", 1, RegistryValueKind.DWord);
                }

                var curPort = key.GetValue("WebServerPort");
                if (curPort is not int cp || cp != targetPort)
                {
                    key.SetValue("WebServerPort", targetPort, RegistryValueKind.DWord);
                }
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[MpcWebTimelineTracker] Registry configuration error: {ex.Message}");
        }

        return targetPort;
    }

    /// <summary>
    /// Audit 2026-12-29 D: MPC INI files are commonly UTF-16LE (with BOM) or
    /// ANSI, and carry non-ASCII values (recent-file paths). The previous
    /// File.ReadAllText/File.WriteAllText pair re-encoded everything as
    /// UTF-8 without BOM — and replaced undecodable ANSI bytes with U+FFFD —
    /// corrupting the user's MPC settings on every launch that changed a
    /// key. Decode with the file's own encoding and write it back the same
    /// way; bytes that are not valid UTF-8 go through Latin1, which maps
    /// 0-255 one-to-one, so untouched lines round-trip byte-for-byte.
    /// </summary>
    internal static (string Content, System.Text.Encoding Encoding) ReadIniText(string iniPath)
    {
        var bytes = File.ReadAllBytes(iniPath);
        return DecodeIniBytes(bytes);
    }

    internal static (string Content, System.Text.Encoding Encoding) DecodeIniBytes(byte[] bytes)
    {
        // Audit 2026-12-30 D-S4: every BOM branch decodes strict
        // (throwOnInvalidBytes). The lenient defaults replaced invalid
        // sequences with U+FFFD, and WriteIniText then made that
        // corruption permanent on the first launch that changed a key.
        // A DecoderFallbackException propagates to ConfigureWebInterface,
        // which falls back to the registry without overwriting the INI.
        // UTF-32 BOMs are checked before UTF-16: FF FE 00 00 also matches
        // the UTF-16LE prefix and was previously decoded as garbage.
        if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00)
        {
            var encoding = new System.Text.UTF32Encoding(bigEndian: false, byteOrderMark: true, throwOnInvalidCharacters: true);
            return (encoding.GetString(bytes, 4, bytes.Length - 4), encoding);
        }

        if (bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF)
        {
            var encoding = new System.Text.UTF32Encoding(bigEndian: true, byteOrderMark: true, throwOnInvalidCharacters: true);
            return (encoding.GetString(bytes, 4, bytes.Length - 4), encoding);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            var encoding = new System.Text.UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true);
            return (encoding.GetString(bytes, 2, bytes.Length - 2), encoding);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            var encoding = new System.Text.UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true);
            return (encoding.GetString(bytes, 2, bytes.Length - 2), encoding);
        }

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            var encoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);
            return (encoding.GetString(bytes, 3, bytes.Length - 3), encoding);
        }

        try
        {
            var encoding = new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true);
            return (encoding.GetString(bytes), encoding);
        }
        catch (System.Text.DecoderFallbackException)
        {
            return (System.Text.Encoding.Latin1.GetString(bytes), System.Text.Encoding.Latin1);
        }
    }

    internal static void WriteIniText(string iniPath, string content, System.Text.Encoding encoding)
    {
        var preamble = encoding.GetPreamble();
        var body = encoding.GetBytes(content);
        var bytes = new byte[preamble.Length + body.Length];
        preamble.CopyTo(bytes, 0);
        body.CopyTo(bytes, preamble.Length);
        File.WriteAllBytes(iniPath, bytes);
    }

    private static bool TryReadPortFromSettingsSection(string iniContent, out int port)
    {
        port = 0;
        if (string.IsNullOrEmpty(iniContent))
        {
            return false;
        }

        var inSettings = false;
        var lines = iniContent.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                inSettings = string.Equals(trimmed, "[Settings]", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!inSettings || trimmed.Length == 0 || trimmed.StartsWith(';') || trimmed.StartsWith('#'))
            {
                continue;
            }

            var eqIdx = line.IndexOf('=');
            if (eqIdx <= 0)
            {
                continue;
            }

            var key = line[..eqIdx].Trim();
            if (string.Equals(key, "WebServerPort", StringComparison.OrdinalIgnoreCase))
            {
                var value = line[(eqIdx + 1)..].Trim();
                return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out port) && port > 0;
            }
        }

        return false;
    }

    internal static string UpdateIniSettingsSection(string iniContent, int port)
    {
        var effectivePort = port > 0 ? port : 13579;
        var lineEnding = iniContent.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

        var requiredEntries = new (string Key, string Value)[]
        {
            ("EnableWebServer", "1"),
            ("WebServer", "1"),
            ("WebServerLocalhostOnly", "1"),
            ("WebServerPort", effectivePort.ToString(CultureInfo.InvariantCulture))
        };

        if (string.IsNullOrEmpty(iniContent))
        {
            var freshLines = new List<string>(1 + requiredEntries.Length) { "[Settings]" };
            foreach (var (key, value) in requiredEntries)
            {
                freshLines.Add($"{key}={value}");
            }
            return string.Join(lineEnding, freshLines);
        }

        var lines = new List<string>(iniContent.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'));
        var settingsStart = -1;
        var settingsEnd = lines.Count;

        for (var i = 0; i < lines.Count; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                if (settingsStart == -1)
                {
                    if (string.Equals(trimmed, "[Settings]", StringComparison.OrdinalIgnoreCase))
                    {
                        settingsStart = i;
                    }
                }
                else
                {
                    settingsEnd = i;
                    break;
                }
            }
        }

        if (settingsStart == -1)
        {
            if (lines.Count > 0 && !string.IsNullOrWhiteSpace(lines[^1]))
            {
                lines.Add(string.Empty);
            }

            lines.Add("[Settings]");
            foreach (var (key, value) in requiredEntries)
            {
                lines.Add($"{key}={value}");
            }

            return string.Join(lineEnding, lines);
        }

        var foundKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = settingsStart + 1; i < settingsEnd; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith(';') || trimmed.StartsWith('#'))
            {
                continue;
            }

            var eqIdx = lines[i].IndexOf('=');
            if (eqIdx <= 0)
            {
                continue;
            }

            var key = lines[i][..eqIdx].Trim();
            foreach (var (reqKey, reqValue) in requiredEntries)
            {
                if (string.Equals(key, reqKey, StringComparison.OrdinalIgnoreCase))
                {
                    foundKeys.Add(reqKey);
                    lines[i] = $"{reqKey}={reqValue}";
                    break;
                }
            }
        }

        var insertIndex = settingsEnd;
        while (insertIndex > settingsStart + 1 && string.IsNullOrWhiteSpace(lines[insertIndex - 1]))
        {
            insertIndex--;
        }

        foreach (var (reqKey, reqValue) in requiredEntries)
        {
            if (!foundKeys.Contains(reqKey))
            {
                lines.Insert(insertIndex, $"{reqKey}={reqValue}");
                insertIndex++;
            }
        }

        return string.Join(lineEnding, lines);
    }

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        return ValueTask.CompletedTask;
    }

    [GeneratedRegex(@"<p\s+id=""position"">(\d+)</p>", RegexOptions.IgnoreCase)]
    private static partial Regex PositionRegex();

    [GeneratedRegex(@"<p\s+id=""duration"">(\d+)</p>", RegexOptions.IgnoreCase)]
    private static partial Regex DurationRegex();

    [GeneratedRegex(@"<p\s+id=""state"">(\d+)</p>", RegexOptions.IgnoreCase)]
    private static partial Regex StateRegex();
}
