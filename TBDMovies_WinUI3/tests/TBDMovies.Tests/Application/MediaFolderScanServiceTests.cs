using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using TBDMovies.Application.Dto;
using TBDMovies.Application.External;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Media.Discovery;
using TBDMovies.Domain.Media.Parser;
using TBDMovies.Domain.Metadata.Contracts;
using TBDMovies.FileSystem.Discovery;
using TBDMovies.FileSystem.Inspection;
using TBDMovies.Infrastructure.Persistence.Migrations;
using TBDMovies.Infrastructure.Persistence.Repositories;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class MediaFolderScanServiceTests : IDisposable
{
    private readonly string _dbPath;
    private readonly string _connectionString;
    private readonly string _workspace;
    private readonly CatalogUnitOfWorkFactory _uowFactory;
    private readonly MemorySettingsRepository _settings;

    public MediaFolderScanServiceTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"tbdmovies_scan_{Guid.NewGuid():N}.db");
        _connectionString = $"Data Source={_dbPath}";
        new DatabaseMigrator(_connectionString).Migrate();
        _uowFactory = new CatalogUnitOfWorkFactory(_connectionString);
        _settings = new MemorySettingsRepository();

        _workspace = Path.Combine(Path.GetTempPath(), $"tbdmovies_scan_ws_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workspace);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath))
        {
            try { File.Delete(_dbPath); } catch { }
        }
        if (Directory.Exists(_workspace))
        {
            try { Directory.Delete(_workspace, recursive: true); } catch { }
        }
    }

    private sealed class MemorySettingsRepository : ISettingsRepository
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

        public string? Get(string key) => _values.TryGetValue(key, out var val) ? val : null;
        public void Set(string key, string value, DateTimeOffset updatedAt) => _values[key] = value;
        public void Delete(string key) => _values.Remove(key);
    }

    private sealed class StubMetadataProvider : IMetadataProvider
    {
        public string ProviderName => "TMDB";
        public bool IsConfigured => true;

        public Dictionary<string, IReadOnlyList<MovieCandidate>> MovieSearches { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, MovieMetadata> MoviesById { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, IReadOnlyList<TvCandidate>> TvSearches { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, TvShowMetadata> ShowsById { get; } = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyList<MovieCandidate> Search(MovieSearchQuery query) =>
            MovieSearches.TryGetValue(query.Title, out var hits) ? hits : Array.Empty<MovieCandidate>();

        public MovieMetadata? GetMovie(string externalId) =>
            MoviesById.TryGetValue(externalId, out var movie) ? movie : null;

        public Task<IReadOnlyList<TvCandidate>> SearchTvAsync(TvSearchQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<TvCandidate>>(
                TvSearches.TryGetValue(query.Title, out var hits) ? hits : Array.Empty<TvCandidate>());

        public Task<TvShowMetadata?> GetTvShowAsync(string externalId, CancellationToken cancellationToken = default) =>
            Task.FromResult(ShowsById.TryGetValue(externalId, out var show) ? show : null);
    }

    private (MediaFolderScanService Scan, ImportService Import, StubMetadataProvider Provider) CreateServices()
    {
        var provider = new StubMetadataProvider();
        var discovery = new MediaDiscoveryService();
        var validator = new ImportFileValidator();
        var matching = new MetadataMatchingService(_uowFactory, provider);
        var import = new ImportService(_uowFactory, provider, discovery, matching: matching, fileValidator: validator);
        var scan = new MediaFolderScanService(discovery, validator, import, matching, _settings);
        return (scan, import, provider);
    }

    private static string CreateDummyMediaFile(string directory, string fileName)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, fileName);
        File.WriteAllBytes(path, new byte[256]);
        return path;
    }

    [Theory]
    [InlineData(MediaFolderKind.Movies, true, false)]
    [InlineData(MediaFolderKind.Tv, false, true)]
    [InlineData(MediaFolderKind.Mixed, true, true)]
    [InlineData(MediaFolderKind.Auto, true, true)]
    public async Task ScanFolderAsync_Respects_MediaFolderKind_Without_Moving_Or_Deleting_Files(
        MediaFolderKind kind,
        bool expectMovie,
        bool expectTv)
    {
        var folder = Path.Combine(_workspace, "MixedRoot");
        var movieFile = CreateDummyMediaFile(folder, "Inception.2010.mkv");
        var tvFile = CreateDummyMediaFile(folder, "Breaking.Bad.S01E01.mkv");

        var (scan, _, _) = CreateServices();
        var result = await scan.ScanFolderAsync(new MediaFolderEntry(folder, kind, Enabled: true));

        var paths = result.UnregisteredFiles.Select(f => f.Path).ToArray();
        Assert.Equal(expectMovie, paths.Contains(movieFile, StringComparer.OrdinalIgnoreCase));
        Assert.Equal(expectTv, paths.Contains(tvFile, StringComparer.OrdinalIgnoreCase));

        // Read-only scan must never move or delete files.
        Assert.True(File.Exists(movieFile));
        Assert.True(File.Exists(tvFile));
    }

    [Fact]
    public async Task ScanEnabledFoldersAsync_Skips_Disabled_Folders()
    {
        var enabledDir = Path.Combine(_workspace, "Enabled");
        var disabledDir = Path.Combine(_workspace, "Disabled");
        var enabledFile = CreateDummyMediaFile(enabledDir, "The.Matrix.1999.mkv");
        var disabledFile = CreateDummyMediaFile(disabledDir, "Interstellar.2014.mkv");

        _settings.Set(
            "ui_media_folders",
            MediaFolderConfigCodec.Serialize(new[]
            {
                new MediaFolderEntry(enabledDir, MediaFolderKind.Movies, Enabled: true),
                new MediaFolderEntry(disabledDir, MediaFolderKind.Movies, Enabled: false)
            }),
            DateTimeOffset.UtcNow);

        var (scan, _, _) = CreateServices();
        var directDisabled = await scan.ScanFolderAsync(new MediaFolderEntry(disabledDir, MediaFolderKind.Movies, Enabled: false));
        Assert.Empty(directDisabled.UnregisteredFiles);

        var result = await scan.ScanEnabledFoldersAsync();
        Assert.Contains(enabledFile, result.UnregisteredFiles.Select(f => f.Path), StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(disabledFile, result.UnregisteredFiles.Select(f => f.Path), StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ScanFolderAsync_Separates_Confident_Matches_From_NeedsReview_And_Reports_Progress()
    {
        var folder = Path.Combine(_workspace, "Movies");
        var confidentFile = CreateDummyMediaFile(folder, "Inception.2010.mkv");
        var unknownFile = CreateDummyMediaFile(folder, "Mystery.Film.2024.mkv");

        var (scan, _, provider) = CreateServices();
        provider.MovieSearches["Inception"] = new[]
        {
            new MovieCandidate("TMDB", "27205", "Inception", "Inception", 2010, null, 8.8, null, popularity: 0.99)
        };

        var stages = new List<FolderScanStage>();
        var progress = new Progress<FolderScanProgress>(p => stages.Add(p.Stage));

        var result = await scan.ScanFolderAsync(
            new MediaFolderEntry(folder, MediaFolderKind.Movies, Enabled: true),
            progress: progress);

        Assert.Single(result.ConfidentMatches);
        Assert.Equal(confidentFile, result.ConfidentMatches[0].Item.Path, StringComparer.OrdinalIgnoreCase);

        Assert.Single(result.NeedsReview);
        Assert.Equal(unknownFile, result.NeedsReview[0].Item.Path, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(FolderScanStage.Completed, stages);
    }

    [Fact]
    public async Task ScanFolderAsync_Honors_CancellationToken()
    {
        var folder = Path.Combine(_workspace, "CancelRoot");
        CreateDummyMediaFile(folder, "Inception.2010.mkv");
        var (scan, _, _) = CreateServices();

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            scan.ScanFolderAsync(new MediaFolderEntry(folder, MediaFolderKind.Auto, Enabled: true), cancellationToken: cts.Token));
    }

    [Fact]
    public async Task ListUnregisteredFilesAsync_Excludes_Registered_And_Disabled_Files()
    {
        var enabledDir = Path.Combine(_workspace, "Enabled");
        var disabledDir = Path.Combine(_workspace, "Disabled");
        var registeredFile = CreateDummyMediaFile(enabledDir, "Dune.2021.mkv");
        var unregisteredFile = CreateDummyMediaFile(enabledDir, "Arrival.2016.mkv");
        var disabledFile = CreateDummyMediaFile(disabledDir, "Blade.Runner.1982.mkv");

        _settings.Set(
            "ui_media_folders",
            MediaFolderConfigCodec.Serialize(new[]
            {
                new MediaFolderEntry(enabledDir, MediaFolderKind.Movies, Enabled: true),
                new MediaFolderEntry(disabledDir, MediaFolderKind.Movies, Enabled: false)
            }),
            DateTimeOffset.UtcNow);

        var (scan, import, _) = CreateServices();
        import.RegisterMovieImport(new ConfirmMovieImportCommand(
            registeredFile,
            256,
            new ParsedMedia("Dune.2021.mkv", MediaType.Movie, "Dune", 2021, null, null, null, ".mkv"),
            DateTimeOffset.UtcNow));

        var unregistered = await scan.ListUnregisteredFilesAsync();
        var paths = unregistered.Select(u => u.Item.Path).ToArray();

        Assert.Contains(unregisteredFile, paths, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(registeredFile, paths, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(disabledFile, paths, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AddFilesManuallyAsync_Rejects_OutsideRoot_Registered_And_Incomplete_Files_And_Accepts_Valid()
    {
        var approvedDir = Path.Combine(_workspace, "Approved");
        var outsideDir = Path.Combine(_workspace, "Outside");
        var validFile = CreateDummyMediaFile(approvedDir, "Tenet.2020.mkv");
        var registeredFile = CreateDummyMediaFile(approvedDir, "Memento.2000.mkv");
        var incompleteFile = CreateDummyMediaFile(approvedDir, "Downloading.2024.mkv");
        File.WriteAllBytes(incompleteFile + ".part", new byte[8]);
        var outsideFile = CreateDummyMediaFile(outsideDir, "Outside.2022.mkv");

        _settings.Set(
            "ui_media_folders",
            MediaFolderConfigCodec.Serialize(new[]
            {
                new MediaFolderEntry(approvedDir, MediaFolderKind.Movies, Enabled: true)
            }),
            DateTimeOffset.UtcNow);

        var (scan, import, _) = CreateServices();
        import.RegisterMovieImport(new ConfirmMovieImportCommand(
            registeredFile,
            256,
            new ParsedMedia("Memento.2000.mkv", MediaType.Movie, "Memento", 2000, null, null, null, ".mkv"),
            DateTimeOffset.UtcNow));

        var results = await scan.AddFilesManuallyAsync(new[]
        {
            outsideFile,
            registeredFile,
            incompleteFile,
            validFile
        });

        Assert.Equal(4, results.Count);

        Assert.False(results[0].IsApproved);
        Assert.False(results[0].IsValid);

        Assert.True(results[1].IsApproved);
        Assert.True(results[1].IsAlreadyRegistered);
        Assert.False(results[1].IsValid);

        Assert.True(results[2].IsApproved);
        Assert.False(results[2].IsValid);

        Assert.True(results[3].IsApproved);
        Assert.False(results[3].IsAlreadyRegistered);
        Assert.True(results[3].IsValid);
        Assert.NotNull(results[3].Item);
    }

    [Fact]
    public async Task FixMatchAsync_Updates_Movie_Metadata_Without_Duplicate_File_Registration()
    {
        var folder = Path.Combine(_workspace, "Movies");
        var file = CreateDummyMediaFile(folder, "The.Batman.2022.mkv");

        var (scan, import, provider) = CreateServices();
        var registration = import.RegisterMovieImport(new ConfirmMovieImportCommand(
            file,
            256,
            new ParsedMedia("The.Batman.2022.mkv", MediaType.Movie, "The Batman", 2022, null, null, null, ".mkv"),
            DateTimeOffset.UtcNow));

        provider.MoviesById["414906"] = new MovieMetadata(
            "TMDB", "414906", "The Batman", "The Batman", 2022,
            "Gotham mystery.", ImmutableArray.Create("Crime", "Mystery"), 176, 7.7, null);

        var updated = await scan.FixMatchAsync(
            registration.Movie.Id,
            new MovieCandidate("TMDB", "414906", "The Batman", "The Batman", 2022, null, 7.7, null, popularity: 1.0));

        Assert.Equal("414906", updated.ExternalId);
        Assert.Equal("The Batman", updated.Title);
        Assert.Equal(MetadataStatus.Ready, updated.MetadataStatus);

        using var readUow = _uowFactory.BeginReadOnly();
        var allFiles = readUow.MediaFiles.ListAll();
        var fileRow = Assert.Single(allFiles);
        Assert.Equal(registration.Movie.Id, fileRow.MovieId);
    }

    [Fact]
    public async Task FixMatchAsync_Updates_TvShow_Metadata_Without_Duplicate_Episode_Registration()
    {
        var folder = Path.Combine(_workspace, "Shows");
        var file = CreateDummyMediaFile(folder, "Dark.S01E01.mkv");

        var (scan, import, provider) = CreateServices();
        var epReg = import.RegisterEpisodeImport(new ConfirmEpisodeImportCommand(
            file,
            256,
            new ParsedMedia("Dark.S01E01.mkv", MediaType.TvEpisode, "Dark", null, null, null, null, ".mkv", seasonNumber: 1, episodeNumber: 1),
            DateTimeOffset.UtcNow));

        provider.ShowsById["70523"] = new TvShowMetadata(
            "TMDB", "70523", "Dark", "Dark", 2017,
            "Time travel mystery.", ImmutableArray.Create("Sci-Fi", "Mystery"), 8.4, null, null,
            ImmutableArray<TvSeasonMetadata>.Empty);

        var updatedShow = await scan.FixMatchAsync(
            epReg.Show.Id,
            new TvCandidate("TMDB", "70523", "Dark", "Dark", 2017, null, 8.4, null, Popularity: 1.0),
            fetchEpisodes: false);

        Assert.Equal("70523", updatedShow.Data.ExternalId);
        Assert.Equal("Dark", updatedShow.Title);
        Assert.Equal(MetadataStatus.Ready, updatedShow.MetadataStatus);

        using var readUow = _uowFactory.BeginReadOnly();
        var allFiles = readUow.MediaFiles.ListAll();
        var fileRow = Assert.Single(allFiles);
        Assert.Equal(file, fileRow.CurrentPath, StringComparer.OrdinalIgnoreCase);
    }
}
