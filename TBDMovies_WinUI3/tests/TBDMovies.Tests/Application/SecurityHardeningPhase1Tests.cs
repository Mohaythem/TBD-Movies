using System;
using System.IO;
using System.Linq;
using TBDMovies.Application.Services;
using TBDMovies.FileSystem.Playback;
using TBDMovies.FileSystem.Playback.Trackers;
using TBDMovies.Infrastructure.Persistence;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class SecurityHardeningPhase1Tests
{
    [Fact]
    public void UpdateIniSettingsSection_InsertsAndUpdatesAllKeysStrictlyInsideSettingsSection()
    {
        const string input =
            "[Settings]\r\n" +
            "EnableWebServer=0\r\n" +
            "KeepMe=true\r\n" +
            "\r\n" +
            "[Recent File List]\r\n" +
            "File1=C:\\Movies\\Example.mkv\r\n";

        var updated = MpcWebTimelineTracker.UpdateIniSettingsSection(input, 13579);

        var settingsIndex = updated.IndexOf("[Settings]", StringComparison.OrdinalIgnoreCase);
        var recentIndex = updated.IndexOf("[Recent File List]", StringComparison.OrdinalIgnoreCase);
        Assert.True(settingsIndex >= 0);
        Assert.True(recentIndex > settingsIndex);

        var settingsBlock = updated[settingsIndex..recentIndex];
        var trailingBlock = updated[recentIndex..];

        Assert.Contains("EnableWebServer=1", settingsBlock);
        Assert.Contains("WebServer=1", settingsBlock);
        Assert.Contains("WebServerLocalhostOnly=1", settingsBlock);
        Assert.Contains("WebServerPort=13579", settingsBlock);
        Assert.Contains("KeepMe=true", settingsBlock);
        Assert.DoesNotContain("EnableWebServer=0", settingsBlock);

        Assert.DoesNotContain("EnableWebServer=", trailingBlock);
        Assert.DoesNotContain("WebServer=", trailingBlock);
        Assert.DoesNotContain("WebServerLocalhostOnly=", trailingBlock);
        Assert.DoesNotContain("WebServerPort=", trailingBlock);
        Assert.Contains("File1=C:\\Movies\\Example.mkv", trailingBlock);
    }

    [Fact]
    public void UpdateIniSettingsSection_CreatesSettingsSectionWhenMissing()
    {
        const string input = "[Recent File List]\nFile1=C:\\Movies\\Example.mkv";

        var updated = MpcWebTimelineTracker.UpdateIniSettingsSection(input, 14500);

        var recentIndex = updated.IndexOf("[Recent File List]", StringComparison.OrdinalIgnoreCase);
        var settingsIndex = updated.IndexOf("[Settings]", StringComparison.OrdinalIgnoreCase);
        Assert.True(recentIndex >= 0);
        Assert.True(settingsIndex > recentIndex);

        var settingsBlock = updated[settingsIndex..];
        Assert.Contains("EnableWebServer=1", settingsBlock);
        Assert.Contains("WebServer=1", settingsBlock);
        Assert.Contains("WebServerLocalhostOnly=1", settingsBlock);
        Assert.Contains("WebServerPort=14500", settingsBlock);
    }

    [Fact]
    public void BuildCustomArguments_PreservesPlaceholderTokensInsideMediaPath()
    {
        const string mediaPath = @"C:\Movies\Clip_{seconds}_{time}_final.mkv";

        var argsUnquotedTemplate = PlayerProcessLauncher.BuildCustomArguments(
            "--start={seconds} --pos={time} {path}",
            mediaPath,
            125);

        Assert.Equal("--start=125 --pos=00:02:05 \"C:\\Movies\\Clip_{seconds}_{time}_final.mkv\"", argsUnquotedTemplate);

        var argsQuotedTemplate = PlayerProcessLauncher.BuildCustomArguments(
            "--start={seconds} \"{path}\" --pos={time}",
            mediaPath,
            125);

        Assert.Equal("--start=125 \"C:\\Movies\\Clip_{seconds}_{time}_final.mkv\" --pos=00:02:05", argsQuotedTemplate);
    }

    [Fact]
    public void QuoteCommandLineArgument_DoublesTrailingBackslashes()
    {
        Assert.Equal("\"C:\\\\\"", PlayerProcessLauncher.QuoteCommandLineArgument(@"C:\"));
        Assert.Equal("\"C:\\Movies\\clip.mkv\"", PlayerProcessLauncher.QuoteCommandLineArgument(@"C:\Movies\clip.mkv"));
    }

    [Fact]
    public void ExternalCsvListImportService_RejectsAdsDosDevicesAndOversizedCsv_WhileAllowingValidFile()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"tbd_sec_p1_{Guid.NewGuid():N}.db");
        var oversizedCsv = Path.Combine(Path.GetTempPath(), $"tbd_sec_p1_oversized_{Guid.NewGuid():N}.csv");
        var validCsv = Path.Combine(Path.GetTempPath(), $"tbd_sec_p1_valid_{Guid.NewGuid():N}.csv");
        Microsoft.Data.Sqlite.SqliteConnection? connection = null;

        try
        {
            var connStr = $"Data Source={dbPath}";
            new DatabaseMigrator(connStr).Migrate();
            connection = SqliteConnections.Open(connStr);

            using (var fkCmd = connection.CreateCommand())
            {
                fkCmd.CommandText = "PRAGMA foreign_keys;";
                Assert.Equal(1L, Convert.ToInt64(fkCmd.ExecuteScalar()));
            }

            var service = new ExternalCsvListImportService(
                new MovieRepository(connection),
                new TvShowRepository(connection),
                new PersonalLibraryRepository(connStr),
                new ShowPersonalLibraryRepository(connStr));

            // 1. Reject ADS path
            Assert.Throws<InvalidOperationException>(() => service.ImportFromFile(@"C:\temp\movies.csv:hidden"));

            // 2. Reject reserved DOS device name
            Assert.Throws<InvalidOperationException>(() => service.ImportFromFile(@"C:\temp\CON.csv"));

            // 3. Reject oversized CSV (> 25 MiB)
            using (var fs = new FileStream(oversizedCsv, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.SetLength((25L * 1024L * 1024L) + 1L);
            }

            Assert.Throws<InvalidOperationException>(() => service.ImportFromFile(oversizedCsv));

            // 4. Discriminating positive check: valid small CSV succeeds
            File.WriteAllText(validCsv, "Name,Year\r\nNonexistent Film,2024\r\n");
            var summary = service.ImportFromFile(validCsv);
            Assert.Equal(ExternalCsvSource.Letterboxd, summary.DetectedSource);
            Assert.Equal(1, summary.TotalRows);
            Assert.Equal(1, summary.Unmatched);
        }
        finally
        {
            connection?.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
            try { if (File.Exists(oversizedCsv)) File.Delete(oversizedCsv); } catch { }
            try { if (File.Exists(validCsv)) File.Delete(validCsv); } catch { }
        }
    }
}
