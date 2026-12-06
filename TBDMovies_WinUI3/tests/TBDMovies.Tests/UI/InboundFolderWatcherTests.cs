using TBDMovies.Application.Contracts;
using TBDMovies.Application.Dto;
using TBDMovies.Domain.Media.Discovery;
using TBDMovies.Domain.Media.Matcher;
using TBDMovies.Domain.Media.Parser;
using TBDMovies.Domain.Metadata.Contracts;
using TBDMovies.UI.Services;
using Xunit;

namespace TBDMovies.Tests.UI;

public sealed class InboundFolderWatcherTests : IDisposable
{
    private readonly string _tempDir;

    public InboundFolderWatcherTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"tbd_inbound_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public async Task TriggerScanAsync_defers_locked_skips_ignored_and_registered_and_imports_only_confident_matches()
    {
        var lockedPath = Path.Combine(_tempDir, "Downloading.Movie.2024.mkv");
        var ignoredPath = Path.Combine(_tempDir, "Ignored.Movie.2024.mkv");
        var registeredPath = Path.Combine(_tempDir, "Already.In.Library.2024.mkv");
        var confidentPath = Path.Combine(_tempDir, "Inception.2010.1080p.mkv");
        var ambiguousPath = Path.Combine(_tempDir, "Dune.2021.1080p.mkv");
        var errorPath = Path.Combine(_tempDir, "Corrupt.mkv");

        var items = new[]
        {
            MakeMovieItem(lockedPath, "Downloading Movie", 2024),
            MakeMovieItem(ignoredPath, "Ignored Movie", 2024),
            MakeMovieItem(registeredPath, "Already In Library", 2024),
            MakeMovieItem(confidentPath, "Inception", 2010),
            MakeMovieItem(ambiguousPath, "Dune", 2021),
            new DiscoveredMedia(errorPath, null, null, DiscoveryClassification.Error, new DiscoveryIssue(DiscoveryErrorCode.StatFailed, "Corrupt")),
        };

        var fake = new FakeImportUiActions(
            items,
            registeredPaths: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { registeredPath },
            previews: new Dictionary<string, ImportMetadataPreview>(StringComparer.OrdinalIgnoreCase)
            {
                [confidentPath] = new(
                    ImportItemStatus.Matched,
                    MatchStatus.Matched,
                    new MovieCandidate("TMDB", "27205", "Inception", null, 2010, null, null, null)),
                [ambiguousPath] = new(
                    ImportItemStatus.NeedsMatch,
                    MatchStatus.ReviewRequired),
            });

        using var watcher = new InboundMonitorService(
            fake,
            isIncomplete: path => string.Equals(path, lockedPath, StringComparison.OrdinalIgnoreCase),
            getIgnoredPaths: () => new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(ignoredPath) },
            debounceDelay: TimeSpan.FromMilliseconds(30),
            retryDelay: TimeSpan.FromMilliseconds(500));

        watcher.Configure(_tempDir, enabled: true, triggerInitialScan: false);
        var result = await watcher.TriggerScanAsync();

        Assert.True(result.Scanned);
        Assert.Equal(1, result.ImportedCount);
        Assert.Equal(1, result.LockedSkippedCount);
        Assert.Equal(1, result.NeedsReviewCount);
        Assert.Null(result.ErrorMessage);

        Assert.Single(fake.ImportedPaths);
        Assert.Equal(confidentPath, fake.ImportedPaths[0]);
        Assert.DoesNotContain(lockedPath, fake.PreviewedPaths);
        Assert.DoesNotContain(ignoredPath, fake.PreviewedPaths);
        Assert.DoesNotContain(registeredPath, fake.PreviewedPaths);
        Assert.DoesNotContain(errorPath, fake.PreviewedPaths);
    }

    [Fact]
    public async Task Watcher_retries_after_locked_download_completes_and_auto_imports_in_background()
    {
        var filePath = Path.Combine(_tempDir, "Arrival.2016.mkv");
        File.WriteAllBytes(filePath, [1, 2, 3]);
        var isStillDownloading = true;

        var fake = new FakeImportUiActions(
            [MakeMovieItem(filePath, "Arrival", 2016)],
            registeredPaths: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            previews: new Dictionary<string, ImportMetadataPreview>(StringComparer.OrdinalIgnoreCase)
            {
                [filePath] = new(
                    ImportItemStatus.Matched,
                    MatchStatus.Matched,
                    new MovieCandidate("TMDB", "329865", "Arrival", null, 2016, null, null, null)),
            });

        using var importedSignal = new SemaphoreSlim(0, 4);
        using var watcher = new InboundMonitorService(
            fake,
            isIncomplete: _ => Volatile.Read(ref isStillDownloading),
            getIgnoredPaths: () => new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            debounceDelay: TimeSpan.FromMilliseconds(30),
            retryDelay: TimeSpan.FromMilliseconds(60));

        watcher.ScanCompleted += (_, res) =>
        {
            if (res.ImportedCount > 0)
            {
                importedSignal.Release();
            }
        };

        watcher.Configure(_tempDir, enabled: true, triggerInitialScan: false);
        var first = await watcher.TriggerScanAsync();
        Assert.Equal(0, first.ImportedCount);
        Assert.Equal(1, first.LockedSkippedCount);

        Volatile.Write(ref isStillDownloading, false);
        var completed = await importedSignal.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(completed, "Background watcher should retry and auto-import after download completes.");
        Assert.Single(fake.ImportedPaths);
        Assert.Equal(filePath, fake.ImportedPaths[0]);
    }

    [Fact]
    public async Task TriggerScanAsync_returns_unscanned_when_disabled_or_missing()
    {
        var fake = new FakeImportUiActions([], new HashSet<string>(), new Dictionary<string, ImportMetadataPreview>());
        using var watcher = new InboundMonitorService(fake, isIncomplete: _ => false);

        watcher.Configure(_tempDir, enabled: false);
        var disabledResult = await watcher.TriggerScanAsync();
        Assert.False(disabledResult.Scanned);
        Assert.Equal(0, disabledResult.ImportedCount);
        Assert.False(watcher.IsWatching);

        watcher.Configure(Path.Combine(_tempDir, "missing_folder"), enabled: true);
        var missingResult = await watcher.TriggerScanAsync();
        Assert.False(missingResult.Scanned);
        Assert.False(watcher.IsWatching);
    }

    [Fact]
    public void AppServices_InitializesFlagBeforeConfiguringInboundWatcher()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "TBDMovies.UI")))
        {
            dir = dir.Parent;
        }
        Assert.NotNull(dir);
        var appServices = File.ReadAllText(Path.Combine(dir!.FullName, "src", "TBDMovies.UI", "Services", "AppServices.cs"));
        var initIdx = appServices.LastIndexOf("_initialized = true;", StringComparison.Ordinal);
        var configureIdx = appServices.LastIndexOf("_inboundWatcher.Configure(", StringComparison.Ordinal);
        Assert.True(initIdx > 0 && configureIdx > initIdx, "AppServices must set _initialized = true before configuring _inboundWatcher.");
    }

    [Fact]
    public async Task Configure_Watches_AdditionalFolders_And_Imports_Files_Across_Roots()
    {
        var inboundDir = Path.Combine(_tempDir, "Inbound");
        var extraDir = Path.Combine(_tempDir, "Movies");
        Directory.CreateDirectory(inboundDir);
        Directory.CreateDirectory(extraDir);

        var fileA = Path.Combine(inboundDir, "Inception.2010.mkv");
        var fileB = Path.Combine(extraDir, "Interstellar.2014.mkv");

        var byRoot = new Dictionary<string, IReadOnlyList<DiscoveredMedia>>(StringComparer.OrdinalIgnoreCase)
        {
            [inboundDir] = new[] { MakeMovieItem(fileA, "Inception", 2010) },
            [extraDir] = new[] { MakeMovieItem(fileB, "Interstellar", 2014) }
        };
        var previews = new Dictionary<string, ImportMetadataPreview>(StringComparer.OrdinalIgnoreCase)
        {
            [fileA] = new(ImportItemStatus.Matched, MatchStatus.Matched,
                MovieCandidate: new MovieCandidate("TMDB", "27205", "Inception", "Inception", 2010, null, 8.8, null)),
            [fileB] = new(ImportItemStatus.Matched, MatchStatus.Matched,
                MovieCandidate: new MovieCandidate("TMDB", "157336", "Interstellar", "Interstellar", 2014, null, 8.7, null))
        };

        var fake = new FakeImportUiActions(
            Array.Empty<DiscoveredMedia>(),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            previews,
            root => byRoot.TryGetValue(root, out var list) ? list : Array.Empty<DiscoveredMedia>());

        using var watcher = new InboundMonitorService(fake, isIncomplete: _ => false);
        watcher.Configure(inboundDir, enabled: true, triggerInitialScan: false, additionalFolders: new[] { extraDir });

        var result = await watcher.TriggerScanAsync();

        Assert.True(watcher.IsWatching);
        Assert.True(result.Scanned);
        Assert.Equal(2, result.ImportedCount);
        Assert.Contains(fileA, fake.ImportedPaths, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(fileB, fake.ImportedPaths, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Configure_Deduplicates_Primary_And_AdditionalFolders()
    {
        var inboundDir = Path.Combine(_tempDir, "Inbound");
        Directory.CreateDirectory(inboundDir);
        var fileA = Path.Combine(inboundDir, "Inception.2010.mkv");

        var reviewCalls = 0;
        var previews = new Dictionary<string, ImportMetadataPreview>(StringComparer.OrdinalIgnoreCase)
        {
            [fileA] = new(ImportItemStatus.Matched, MatchStatus.Matched,
                MovieCandidate: new MovieCandidate("TMDB", "27205", "Inception", "Inception", 2010, null, 8.8, null))
        };

        var fake = new FakeImportUiActions(
            new[] { MakeMovieItem(fileA, "Inception", 2010) },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            previews,
            _ =>
            {
                reviewCalls++;
                return new[] { MakeMovieItem(fileA, "Inception", 2010) };
            });

        using var watcher = new InboundMonitorService(fake, isIncomplete: _ => false);
        watcher.Configure(
            inboundDir,
            enabled: true,
            triggerInitialScan: false,
            additionalFolders: new[] { inboundDir, inboundDir.ToUpperInvariant() });

        var result = await watcher.TriggerScanAsync();

        Assert.True(result.Scanned);
        Assert.Equal(1, reviewCalls);
        Assert.Equal(1, result.ImportedCount);
        Assert.Single(fake.ImportedPaths);
    }

    [Fact]
    public async Task Configure_Skips_Missing_AdditionalFolders_Without_Crashing()
    {
        var inboundDir = Path.Combine(_tempDir, "Inbound");
        Directory.CreateDirectory(inboundDir);
        var missingDir = Path.Combine(_tempDir, "DoesNotExist");
        var fileA = Path.Combine(inboundDir, "Inception.2010.mkv");

        var previews = new Dictionary<string, ImportMetadataPreview>(StringComparer.OrdinalIgnoreCase)
        {
            [fileA] = new(ImportItemStatus.Matched, MatchStatus.Matched,
                MovieCandidate: new MovieCandidate("TMDB", "27205", "Inception", "Inception", 2010, null, 8.8, null))
        };

        var fake = new FakeImportUiActions(
            Array.Empty<DiscoveredMedia>(),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            previews,
            root => string.Equals(root, inboundDir, StringComparison.OrdinalIgnoreCase)
                ? new[] { MakeMovieItem(fileA, "Inception", 2010) }
                : Array.Empty<DiscoveredMedia>());

        using var watcher = new InboundMonitorService(fake, isIncomplete: _ => false);
        watcher.Configure(inboundDir, enabled: true, triggerInitialScan: false, additionalFolders: new[] { missingDir });

        Assert.True(watcher.IsWatching);
        var result = await watcher.TriggerScanAsync();
        Assert.True(result.Scanned);
        Assert.Equal(1, result.ImportedCount);

        watcher.Configure(null, enabled: true, triggerInitialScan: false, additionalFolders: new[] { missingDir });
        Assert.False(watcher.IsWatching);
        var noRootsResult = await watcher.TriggerScanAsync();
        Assert.False(noRootsResult.Scanned);
    }

    private static DiscoveredMedia MakeMovieItem(string path, string title, int year) =>
        new(
            path,
            1024,
            new ParsedMedia(Path.GetFileName(path), MediaType.Movie, title, year, null, null, null, ".mkv"),
            DiscoveryClassification.MovieCandidate,
            null);

    private sealed class FakeImportUiActions(
        IReadOnlyList<DiscoveredMedia> items,
        HashSet<string> registeredPaths,
        IReadOnlyDictionary<string, ImportMetadataPreview> previews,
        Func<string, IReadOnlyList<DiscoveredMedia>>? itemsByRoot = null) : IImportUiActions
    {
        public List<string> PreviewedPaths { get; } = [];
        public List<string> ImportedPaths { get; } = [];

        public bool IsMediaFileRegistered(string filePath) => registeredPaths.Contains(filePath);

        public ImportReviewSession PrepareImportReview(
            string rootPath,
            bool recursive,
            Action<ImportReviewProgress>? progress = null,
            Func<bool>? isCancelled = null)
            => new(itemsByRoot is not null ? itemsByRoot(rootPath) : items);

        public Task<ImportMetadataPreview> PreviewMetadataAsync(DiscoveredMedia item, CancellationToken cancellationToken = default)
        {
            PreviewedPaths.Add(item.Path);
            return Task.FromResult(previews[item.Path]);
        }

        public Task<ImportMetadataPreview> RetryMetadataAsync(DiscoveredMedia item, CancellationToken cancellationToken = default)
            => PreviewMetadataAsync(item, cancellationToken);

        public Task<ImportBatchResult> ImportSelectedAsync(
            IReadOnlyList<ImportSelection> selections,
            CancellationToken cancellationToken = default,
            Action<ImportProgress>? progress = null)
        {
            var outcomes = new List<ImportItemResult>(selections.Count);
            foreach (var selection in selections)
            {
                ImportedPaths.Add(selection.Item.Path);
                registeredPaths.Add(selection.Item.Path);
                outcomes.Add(new ImportItemResult(
                    selection.Item.Path,
                    selection.Item.Classification,
                    Registered: true,
                    AutoMatched: true,
                    MatchStatus: MatchStatus.Matched,
                    Status: ImportItemStatus.Matched));
            }

            return Task.FromResult(new ImportBatchResult(outcomes));
        }

        public MovieFileIngestionResult ConfirmMovieImport(ConfirmMovieImportCommand command) => throw new NotSupportedException();
        public MovieFileIngestionResult RegisterMovieImport(ConfirmMovieImportCommand command) => throw new NotSupportedException();
        public MovieFileIngestionResult EnrichMovieImport(ConfirmMovieImportCommand command, MovieFileIngestionResult registration) => throw new NotSupportedException();
        public Task<ManualMovieSearchResult> ManualMovieSearchAsync(string title, string? year = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public EpisodeFileIngestionResult RegisterEpisodeImport(ConfirmEpisodeImportCommand command) => throw new NotSupportedException();
    }
}
