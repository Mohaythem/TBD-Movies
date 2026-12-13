using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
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
        _port = port > 0 ? port : 13579;
        _url = $"http://127.0.0.1:{_port}/variables.html";
    }

    public async Task<PlayerTimelineSnapshot?> PollAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return null;

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromMilliseconds(800));

            var response = await SharedClient.GetStringAsync(_url, cts.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(response)) return null;

            return ParseVariablesHtml(response);
        }
        catch
        {
            return null;
        }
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

    public static int ConfigureWebInterface(string exePath)
    {
        var targetPort = 13579;

        // 1. Check and configure INI files (isolated in try-catch to prevent Program Files permission errors from stopping Registry write)
        try
        {
            var exeDir = Path.GetDirectoryName(exePath);
            if (!string.IsNullOrWhiteSpace(exeDir))
            {
                var iniFiles = new[] { "mpc-hc64.ini", "mpc-hc.ini", "mpc-be64.ini", "mpc-be.ini" };
                foreach (var iniName in iniFiles)
                {
                    var iniPath = Path.Combine(exeDir, iniName);
                    if (File.Exists(iniPath))
                    {
                        var content = File.ReadAllText(iniPath);
                        if (TryReadPortFromSettingsSection(content, out var parsedPort) && parsedPort > 0)
                        {
                            targetPort = parsedPort;
                        }

                        var updated = UpdateIniSettingsSection(content, targetPort);

                        if (!string.Equals(content, updated, StringComparison.Ordinal))
                        {
                            File.WriteAllText(iniPath, updated);
                        }
                        break;
                    }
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
            var regKeyPath = exePath.Contains("mpc-be", StringComparison.OrdinalIgnoreCase)
                ? @"Software\MPC-BE\Settings"
                : @"Software\MPC-HC\MPC-HC\Settings";

            using var key = Registry.CurrentUser.CreateSubKey(regKeyPath, writable: true);
            if (key != null)
            {
                var existingPort = key.GetValue("WebServerPort");
                if (existingPort is int p && p > 0)
                {
                    targetPort = p;
                }
                else if (existingPort is string s && int.TryParse(s, out var sp) && sp > 0)
                {
                    targetPort = sp;
                }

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
