using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Services;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class ApprovedRootsReaderTests : IDisposable
{
    private readonly string _testRoot;
    private readonly string _folderA;
    private readonly string _folderB;

    public ApprovedRootsReaderTests()
    {
        _testRoot = Path.Combine(Path.GetTempPath(), "tbdmovies_roots_test_" + Guid.NewGuid().ToString("N"));
        _folderA = Path.Combine(_testRoot, "FolderA");
        _folderB = Path.Combine(_testRoot, "FolderB");
        Directory.CreateDirectory(_folderA);
        Directory.CreateDirectory(_folderB);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_testRoot))
                Directory.Delete(_testRoot, recursive: true);
        }
        catch { }
    }

    private sealed class MemorySettingsRepository : ISettingsRepository
    {
        private readonly Dictionary<string, string> _dict = new(StringComparer.OrdinalIgnoreCase);

        public string? Get(string key) => _dict.TryGetValue(key, out var val) ? val : null;
        public void Set(string key, string value, DateTimeOffset updatedAt) => _dict[key] = value;
        public void Delete(string key) => _dict.Remove(key);
    }

    [Fact]
    public void Reads_Newline_Separated_Media_Folders()
    {
        var settings = new MemorySettingsRepository();
        settings.Set("ui_media_folders", $"{_folderA}\n{_folderB}", DateTimeOffset.UtcNow);

        var roots = ApprovedRootsReader.ResolveApprovedRoots(settings, dataFolder: null, skipNetworkPaths: false, verifyDirectoryExists: true);

        Assert.Contains(_folderA, roots, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(_folderB, roots, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void Reads_Json_Array_Formatted_Media_Folders_Defensively()
    {
        var settings = new MemorySettingsRepository();
        // Emulating historical test fixture format: ["pathA", "pathB"]
        var json = System.Text.Json.JsonSerializer.Serialize(new[] { _folderA, _folderB });
        settings.Set("ui_media_folders", json, DateTimeOffset.UtcNow);

        var roots = ApprovedRootsReader.ResolveApprovedRoots(settings, dataFolder: null, skipNetworkPaths: false, verifyDirectoryExists: true);

        Assert.Contains(_folderA, roots, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(_folderB, roots, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void Falls_Back_To_Legacy_Movie_And_Show_Folders()
    {
        var settings = new MemorySettingsRepository();
        settings.Set("ui_movie_folder", _folderA, DateTimeOffset.UtcNow);
        settings.Set("ui_show_folder", _folderB, DateTimeOffset.UtcNow);

        var roots = ApprovedRootsReader.ResolveApprovedRoots(settings, dataFolder: null, skipNetworkPaths: false, verifyDirectoryExists: true);

        Assert.Contains(_folderA, roots, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(_folderB, roots, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void Rejects_Relative_Paths()
    {
        var settings = new MemorySettingsRepository();
        settings.Set("ui_media_folders", "relative/path\n..\\another\\relative", DateTimeOffset.UtcNow);

        var roots = ApprovedRootsReader.ResolveApprovedRoots(settings, dataFolder: null, skipNetworkPaths: false, verifyDirectoryExists: false);

        Assert.Empty(roots);
    }

    [Fact]
    public void Skips_Network_Paths_When_Requested()
    {
        var settings = new MemorySettingsRepository();
        var uncPath = @"\\nas\movies";
        var uncDevice = @"\\?\UNC\server\share\movies";
        settings.Set("ui_media_folders", $"{_folderA}\n{uncPath}\n{uncDevice}", DateTimeOffset.UtcNow);

        var roots = ApprovedRootsReader.ResolveApprovedRoots(settings, dataFolder: null, skipNetworkPaths: true, verifyDirectoryExists: false);

        Assert.Contains(_folderA, roots, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(uncPath, roots, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(uncDevice, roots, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void Includes_DataFolder_Even_When_Settings_Is_Null()
    {
        var roots = ApprovedRootsReader.ResolveApprovedRoots(settings: null, dataFolder: _folderA, skipNetworkPaths: false, verifyDirectoryExists: true);

        Assert.Single(roots);
        Assert.Equal(_folderA, roots[0], ignoreCase: true);
    }

    [Fact]
    public void Single_Malformed_Path_Does_Not_Abort_Reading_Remaining_Valid_Directories()
    {
        var settings = new MemorySettingsRepository();
        // Path with invalid characters in Windows
        var malformed = "C:\\invalid|folder*name";
        settings.Set("ui_media_folders", $"{malformed}\n{_folderA}", DateTimeOffset.UtcNow);

        var roots = ApprovedRootsReader.ResolveApprovedRoots(settings, dataFolder: null, skipNetworkPaths: false, verifyDirectoryExists: false);

        Assert.Contains(_folderA, roots, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void Invokes_OnError_When_Encountering_Malformed_Data()
    {
        var settings = new MemorySettingsRepository();
        settings.Set("ui_media_folders", "[not,valid,json]", DateTimeOffset.UtcNow);

        var errors = new List<Exception>();
        var roots = ApprovedRootsReader.ResolveApprovedRoots(
            settings,
            dataFolder: null,
            skipNetworkPaths: false,
            verifyDirectoryExists: false,
            onError: ex => errors.Add(ex));

        Assert.NotEmpty(errors);
    }

    [Fact]
    public void ResolveApprovedRoots_Excludes_Disabled_Media_Folders_And_Includes_Enabled()
    {
        var settings = new MemorySettingsRepository();
        var serialized = MediaFolderConfigCodec.Serialize(new[]
        {
            new MediaFolderEntry(_folderA, MediaFolderKind.Movies, Enabled: false),
            new MediaFolderEntry(_folderB, MediaFolderKind.Tv, Enabled: true)
        });
        settings.Set("ui_media_folders", serialized, DateTimeOffset.UtcNow);

        var roots = ApprovedRootsReader.ResolveApprovedRoots(settings, dataFolder: null, skipNetworkPaths: false, verifyDirectoryExists: true);

        Assert.DoesNotContain(_folderA, roots, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(_folderB, roots, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void Codec_Parse_Handles_Structured_Json_CaseInsensitively_With_Defaults()
    {
        const string json = """
            [
              {"Path":"  /media/auto  ","KIND":"AUTO","Enabled":true},
              {"path":"/media/movies","kind":"movies","enabled":false},
              {"PATH":"/media/tv","KiNd":"Tv"},
              {"path":"/media/mixed","kind":"mIxEd","enabled":"not-a-bool"},
              {"path":"/media/unknown","kind":"unknown_kind"},
              {"path":"   ","kind":"movies","enabled":true}
            ]
            """;

        var entries = MediaFolderConfigCodec.Parse(json);

        Assert.Equal(5, entries.Count);
        Assert.Equal(new MediaFolderEntry("/media/auto", MediaFolderKind.Auto, true), entries[0]);
        Assert.Equal(new MediaFolderEntry("/media/movies", MediaFolderKind.Movies, false), entries[1]);
        Assert.Equal(new MediaFolderEntry("/media/tv", MediaFolderKind.Tv, true), entries[2]);
        // A non-bool "enabled" fails closed: the folder must not stay an approved root.
        Assert.Equal(new MediaFolderEntry("/media/mixed", MediaFolderKind.Mixed, false), entries[3]);
        Assert.Equal(new MediaFolderEntry("/media/unknown", MediaFolderKind.Auto, true), entries[4]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \r\n  ")]
    public void Codec_Parse_Returns_Empty_For_Null_Or_Whitespace(string? raw)
    {
        var entries = MediaFolderConfigCodec.Parse(raw);

        Assert.Empty(entries);
    }

    [Fact]
    public void Codec_Parse_Handles_Legacy_Json_String_Array_And_Newline_Formats()
    {
        var jsonEntries = MediaFolderConfigCodec.Parse("[\"  /media/a  \", \"\", \"/media/b\"]");
        var lineEntries = MediaFolderConfigCodec.Parse("  /media/a  \r\n\n/media/b\n");

        Assert.Equal(
            new[]
            {
                new MediaFolderEntry("/media/a", MediaFolderKind.Auto, true),
                new MediaFolderEntry("/media/b", MediaFolderKind.Auto, true)
            },
            jsonEntries);
        Assert.Equal(jsonEntries, lineEntries);
    }

    [Fact]
    public void Codec_Parse_Deduplicates_CaseInsensitively_Merging_Duplicates()
    {
        const string json = """
            [
              {"path":"/Media/Movies","kind":"movies","enabled":false},
              {"path":"/media/movies","kind":"tv","enabled":true},
              {"path":"/Media/Shows","kind":"tv","enabled":true}
            ]
            """;

        var entries = MediaFolderConfigCodec.Parse(json);

        Assert.Equal(2, entries.Count);
        // Duplicates merge: first path/kind win, enabled fails closed (disabled copy wins).
        Assert.Equal(new MediaFolderEntry("/Media/Movies", MediaFolderKind.Movies, false), entries[0]);
        Assert.Equal(new MediaFolderEntry("/Media/Shows", MediaFolderKind.Tv, true), entries[1]);
    }

    [Theory]
    [InlineData("[/media/one\n/media/two]")]
    [InlineData("[{\"path\":\"/media/one\"")]
    [InlineData("{\"path\":\"/media/one\"")]
    public void Codec_Parse_Invokes_OnError_And_Returns_Empty_On_Malformed_Json(string malformedJson)
    {
        var errors = new List<Exception>();
        var entries = MediaFolderConfigCodec.Parse(malformedJson, ex => errors.Add(ex));

        Assert.Single(errors);
        Assert.Empty(entries);
    }

    [Fact]
    public void Codec_Serialize_Trims_And_Deduplicates_CaseInsensitively_For_Idempotent_RoundTrip()
    {
        var entries = new[]
        {
            new MediaFolderEntry("  /Media/Movies  ", MediaFolderKind.Movies, true),
            new MediaFolderEntry("/media/movies", MediaFolderKind.Tv, false),
            new MediaFolderEntry("   ", MediaFolderKind.Auto, true),
            new MediaFolderEntry("/Media/Shows", MediaFolderKind.Tv, true)
        };

        var json = MediaFolderConfigCodec.Serialize(entries);
        var parsed = MediaFolderConfigCodec.Parse(json);

        Assert.Equal(2, parsed.Count);
        Assert.Equal(new MediaFolderEntry("/Media/Movies", MediaFolderKind.Movies, false), parsed[0]);
        Assert.Equal(new MediaFolderEntry("/Media/Shows", MediaFolderKind.Tv, true), parsed[1]);
        Assert.Equal(json, MediaFolderConfigCodec.Serialize(parsed));
    }

    [Fact]
    public void ResolveApprovedRoots_Skips_Network_DataFolder_When_Requested()
    {
        var roots = ApprovedRootsReader.ResolveApprovedRoots(
            settings: null,
            dataFolder: @"\\nas\appdata",
            skipNetworkPaths: true,
            verifyDirectoryExists: false);

        Assert.Empty(roots);
    }

    [Fact]
    public void ResolveApprovedRoots_Normalizes_Trailing_Separators_Without_Duplicates()
    {
        var settings = new MemorySettingsRepository();
        settings.Set("ui_media_folders", $"{_folderA}/\n{_folderA}", DateTimeOffset.UtcNow);
        settings.Set("ui_movie_folder", $"{_folderA}{Path.DirectorySeparatorChar}", DateTimeOffset.UtcNow);

        var roots = ApprovedRootsReader.ResolveApprovedRoots(
            settings,
            dataFolder: $"{_folderA}{Path.DirectorySeparatorChar}",
            skipNetworkPaths: false,
            verifyDirectoryExists: true);

        Assert.Single(roots);
        Assert.Equal(_folderA, roots[0], ignoreCase: true);
    }

    [Fact]
    public void Codec_Serialize_Returns_Empty_String_For_Empty_List_And_RoundTrips()
    {
        Assert.Equal(string.Empty, MediaFolderConfigCodec.Serialize(Array.Empty<MediaFolderEntry>()));

        var original = new[]
        {
            new MediaFolderEntry("/media/auto", MediaFolderKind.Auto, true),
            new MediaFolderEntry("/media/movies", MediaFolderKind.Movies, false),
            new MediaFolderEntry("/media/tv", MediaFolderKind.Tv, true),
            new MediaFolderEntry("/media/mixed", MediaFolderKind.Mixed, false)
        };

        var json = MediaFolderConfigCodec.Serialize(original);

        Assert.Contains("\"path\":", json);
        Assert.Contains("\"kind\":\"movies\"", json);
        Assert.Contains("\"enabled\":false", json);
        Assert.Equal(original, MediaFolderConfigCodec.Parse(json));
    }
}
