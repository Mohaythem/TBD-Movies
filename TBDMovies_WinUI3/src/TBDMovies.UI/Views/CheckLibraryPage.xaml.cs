using System.IO;
using TBDMovies.Application.Dto;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Library.Movies;
using TBDMovies.Domain.Media;
using TBDMovies.Domain.Media.Discovery;
using TBDMovies.Domain.Media.Matcher;
using TBDMovies.FileSystem.Safety;
using TBDMovies.UI.Models;
using TBDMovies.UI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TBDMovies.UI.Views;

/// <summary>The states the library check can be in.</summary>
public enum LibraryCheckState
{
    Idle,
    Checking,
    Complete,
    Cancelled,
    Failed,
}

/// <summary>
/// Check Library.
/// <para>
/// The check is the real reconciliation pass: every registered media file is stat'd on disk, a file
/// that has disappeared is marked missing (it stays registered - nothing is ever deleted), and each
/// movie's metadata is graded. It runs on a worker thread, reports live progress, and Cancel stops it
/// between files. Nothing starts it but this page: there is no scan at startup.
/// </para>
/// </summary>
public sealed partial class CheckLibraryPage : Page, ILocalizableView, IActivatableView, IDeactivatableView
{
    private LibraryCheckState _state = LibraryCheckState.Idle;
    private LibraryHealthProgress? _result;
    private string? _failure;
    private IReadOnlyList<Domain.Core.Operations.StaleTempFileInfo> _staleTemps = [];

    /// <summary>
    /// The registered files the last pass found missing, captured once when the pass ends. Refresh runs
    /// on every language change and every navigation, and re-reading the catalog from there would put a
    /// database query behind each of those.
    /// </summary>
    private IReadOnlyList<Domain.Library.Movies.MediaFile> _missing = [];

    /// <summary>
    /// Which of those missing files are episode files, resolved once when the pass ends so the rows and
    /// the counts do not each query the catalog again.
    /// </summary>
    private HashSet<int> _missingEpisodeFiles = [];
    private IReadOnlyDictionary<int, MissingEpisodeRelinkContext> _missingEpisodeContexts = new Dictionary<int, MissingEpisodeRelinkContext>();
    private HashSet<string> _offlineRoots = new(StringComparer.OrdinalIgnoreCase);
    private int _episodeTotal;
    private readonly HashSet<int> _expandedShowIds = [];
    private readonly HashSet<int> _resolvedIssueMovieIds = [];

    /// <summary>
    /// Cancellation for the running pass. A CancellationTokenSource is the safe way to hand a stop
    /// signal to a worker thread; a plain bool field is not guaranteed to be observed there.
    /// </summary>
    private CancellationTokenSource? _cancellation;
    private long _checkGeneration;
    private readonly List<UnregisteredReviewRow> _unregisteredRows = [];
    private readonly PostHandoffRequestLifetime _relinkRequests = new();
    private readonly PostHandoffRequestLifetime _actionRequests = new();
    private readonly PostHandoffRequestLifetime _cleanupRequests = new();
    private bool _hasCleanupScan;
    private bool _isScanningCleanup;
    private bool _hasDeepDuplicateScan;
    private bool _isScanningDeepDuplicates;
    private IReadOnlyList<OrphanedSubtitleInfo> _orphanedSubtitles = Array.Empty<OrphanedSubtitleInfo>();
    private IReadOnlyList<MediaFileStorageRow> _storageRows = Array.Empty<MediaFileStorageRow>();
    private IReadOnlyList<DuplicateGroup> _libraryDuplicates = Array.Empty<DuplicateGroup>();
    private IReadOnlyList<DuplicateGroup> _exactDuplicates = Array.Empty<DuplicateGroup>();
    private IReadOnlyList<DuplicateGroup> _mergedDuplicates = Array.Empty<DuplicateGroup>();
    private IReadOnlyList<SeasonEpisodeGap> _missingEpisodeGaps = Array.Empty<SeasonEpisodeGap>();
    private LibrarySnapshotToken? _lastStorageSnapshot;

    public CheckLibraryPage()
    {
        this.InitializeComponent();
        CheckSectionSelector.SelectedItem = CheckTabHealthItem;
        UpdateSectionTabVisibility("health");
        Unloaded += (_, _) => Deactivate();
        ApplyLocalization();
    }

    /// <summary>
    /// Raised when the user presses Review on a metadata-issue row. The argument is the movie id whose
    /// metadata needs attention; the shell opens that movie's details, which is where a movie's metadata
    /// is reviewed and rematched. Nothing on this page can change a movie's metadata directly.
    /// </summary>
    public event EventHandler<int>? MovieReviewRequested;
    public event EventHandler<int>? ShowReviewRequested;
    public event EventHandler? MediaRegistered;

    /// <summary>Navigating here must not start a check; only the button does.</summary>
    public void Activate()
    {
        var currentSnapshot = AppServices.LibrarySnapshot;
        if (!_lastStorageSnapshot.HasValue || _lastStorageSnapshot.Value != currentSnapshot)
        {
            ReloadStorageAnalysisFromCatalog();
            _missingEpisodeGaps = AppServices.IsAvailable
                ? AppServices.Tv.ListMissingEpisodeGaps()
                : Array.Empty<SeasonEpisodeGap>();
            _lastStorageSnapshot = currentSnapshot;
        }

        Refresh();
    }

    public void Deactivate()
    {
        _checkGeneration++;
        _cancellation?.Cancel();
        _relinkRequests.Cancel();
        _actionRequests.Cancel();
        _cleanupRequests.Cancel();
        if (_state == LibraryCheckState.Checking) _state = LibraryCheckState.Cancelled;
        CheckProgressBar.IsIndeterminate = false;
    }

    public void ApplyLocalization()
    {
        FlowDirection = LocalizationService.FlowDirection;
        PageTitleText.Text = LocalizationService.Text("CheckLibrary");
        DescriptionText.Text = LocalizationService.Text("CheckDescription");
        DragDropTipText.Text = LocalizationService.Text("DragDropTipText");
        OperationsLogButton.Content = LocalizationService.Text("OperationsLogHeaderAction");
        CheckTabHealthItem.Text = LocalizationService.Text("CheckTabHealth");
        CheckTabMissingEpisodesItem.Text = LocalizationService.Text("CheckTabMissingEpisodes");
        CheckTabSmartCleanupItem.Text = LocalizationService.Text("CheckTabSmartCleanup");
        AddFileButton.Content = LocalizationService.Text("AddFile");
        ScanUnregisteredButton.Content = LocalizationService.Text("ScanUnregistered");
        CancelCheckButton.Content = LocalizationService.Text("Cancel");
        PassedLabelText.Text = LocalizationService.Text("Passed");
        AttentionLabelText.Text = LocalizationService.Text("NeedsAttention");
        TotalLabelText.Text = LocalizationService.Text("Items");
        IssuesHeadingText.Text = LocalizationService.Text("IssuesHeading");
        UnregisteredHeadingText.Text = LocalizationService.Text("UnregisteredFilesHeading");
        RelinkFolderButtonText.Text = LocalizationService.Text("RelinkFromFolder");
        NoIssuesState.Title = LocalizationService.Text("NoIssues");
        NoIssuesState.Message = LocalizationService.Text("NoIssuesHelp");
        DeleteTempFilesButton.Content = LocalizationService.Text("DeleteTempFiles");
        SmartCleanupHeadingText.Text = LocalizationService.Text("SmartCleanup");
        SmartCleanupHelpText.Text = LocalizationService.Text("SmartCleanupHelp");
        OrphanedSubtitlesHeadingText.Text = LocalizationService.Text("OrphanedSubtitles");
        OrphanedSubtitlesEmptyText.Text = LocalizationService.Text("NoOrphanedSubtitles");
        DeleteOrphanedSubtitlesButton.Content = LocalizationService.Text("DeleteOrphanedSubtitles");
        DuplicateMediaHeadingText.Text = LocalizationService.Text("DuplicateMediaFiles");
        DuplicateMediaEmptyText.Text = LocalizationService.Text("NoDuplicateMediaFiles");
        MissingEpisodeGapsHeadingText.Text = LocalizationService.Text("MissingEpisodeGapsHeading");
        MissingEpisodeGapsHelpText.Text = LocalizationService.Text("MissingEpisodeGapsHelp");
        MissingEpisodeGapsEmptyText.Text = LocalizationService.Text("MissingEpisodeGapsEmpty");
        Refresh();
    }

    private void CheckSectionSelector_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (sender.SelectedItem is SelectorBarItem { Tag: string tag })
        {
            UpdateSectionTabVisibility(tag);
        }
    }

    public void OpenSectionTab(string tabTag)
    {
        var (tag, item) = tabTag switch
        {
            "missing" => ("missing", CheckTabMissingEpisodesItem),
            "cleanup" => ("cleanup", CheckTabSmartCleanupItem),
            _ => ("health", CheckTabHealthItem),
        };
        CheckSectionSelector.SelectedItem = item;
        UpdateSectionTabVisibility(tag);
    }

    private void UpdateSectionTabVisibility(string activeTag)
    {
        HealthCheckTabPanel.Visibility = activeTag == "health" ? Visibility.Visible : Visibility.Collapsed;
        MissingEpisodesTabPanel.Visibility = activeTag == "missing" ? Visibility.Visible : Visibility.Collapsed;
        SmartCleanupTabPanel.Visibility = activeTag == "cleanup" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OperationsLogButton_Click(object sender, RoutedEventArgs e)
    {
        AppToastService.Navigate("operations-log");
    }

    private void Refresh()
    {
        var isChecking = _state == LibraryCheckState.Checking;

        CheckHeadingText.Text = LocalizationService.Text(isChecking ? "CheckingLibrary" : "LibraryCheck");
        CheckHelpText.Text = _state switch
        {
            LibraryCheckState.Checking => LocalizationService.Text("CheckingHelp"),
            LibraryCheckState.Cancelled => LocalizationService.Text("CheckCancelledHelp"),
            LibraryCheckState.Failed => _failure ?? LocalizationService.Text("Failed"),
            _ => LocalizationService.Text("LibraryCheckHelp"),
        };

        RunCheckButton.Content = LocalizationService.Text(
            _state is LibraryCheckState.Complete or LibraryCheckState.Cancelled or LibraryCheckState.Failed
                ? "RunAgain"
                : "StartCheck");
        RunCheckButton.IsEnabled = !isChecking;
        AddFileButton.IsEnabled = !isChecking;
        ScanUnregisteredButton.IsEnabled = !isChecking;
        RunCheckButton.Visibility = isChecking ? Visibility.Collapsed : Visibility.Visible;
        CancelCheckButton.Visibility = isChecking ? Visibility.Visible : Visibility.Collapsed;
        CancelCheckButton.IsEnabled = isChecking && _cancellation is { IsCancellationRequested: false };
        CheckProgressPanel.Visibility = isChecking ? Visibility.Visible : Visibility.Collapsed;

        RefreshMissingEpisodeGapsSection();
        RefreshUnregisteredSection();
        RefreshSmartCleanupSection();

        var hasResult = _state == LibraryCheckState.Complete && _result is not null;
        CheckSummaryPanel.Visibility = hasResult ? Visibility.Visible : Visibility.Collapsed;
        CrashTempInfo.IsOpen = hasResult && _staleTemps.Count > 0;
        CrashTempInfo.Title = LocalizationService.Text("CrashTempTitle");
        CrashTempInfo.Message = LocalizationService.Format("CrashTempHelp", _staleTemps.Count);
        CrashTempPaths.Text = string.Join(Environment.NewLine, _staleTemps.Select(file => file.FilePath));
        DeleteTempFilesButton.IsEnabled = _staleTemps.Count > 0;

        if (!hasResult)
        {
            OfflineDrivesInfo.IsOpen = false;
            OfflineDriveRootsText.Text = string.Empty;
            OfflineDriveRootsText.Visibility = Visibility.Collapsed;
            IssuesRepeater.ItemsSource = null;
            TvShowRelinkRepeater.ItemsSource = null;
            IssuesSurface.Visibility = Visibility.Collapsed;
            TvShowRelinkRepeater.Visibility = Visibility.Collapsed;
            IssuesSection.Visibility = Visibility.Collapsed;
            NoIssuesState.Visibility = Visibility.Collapsed;
            return;
        }

        var result = _result!;
        var flatIssues = BuildFlatIssues(result);
        var showGroups = BuildShowGroups();

        // The unit is the movie, not the movie plus its file: counting both made a four-movie library
        // report eight items. A movie needs attention when its file is gone or its metadata is thin,
        // and the file figures are reported separately in the help line under the heading.
        var attention = AttentionItemCount(result);
        var total = Math.Max(result.TotalMovies + EpisodeTotal(), attention);
        var passed = Math.Max(0, total - attention);

        SummaryHeadingText.Text = LocalizationService.Text("CheckComplete");
        // Storage that could not be reached is reported explicitly. A scan that skipped an unavailable
        // root must never read as "everything is available".
        var storageUnavailable = result.FileProgress.StorageUnavailableFiles;
        var offlineMissingCount = _missing.Count(file => IsPathOnOfflineRoot(file.CurrentPath));
        var totalOfflineFiles = Math.Max(storageUnavailable, offlineMissingCount);
        var hasOfflineStorage = _offlineRoots.Count > 0 || storageUnavailable > 0;
        OfflineDrivesInfo.IsOpen = hasOfflineStorage;
        OfflineDrivesInfo.Title = LocalizationService.Text("OfflineDrivesBannerTitle");
        OfflineDrivesInfo.Message = totalOfflineFiles > 0
            ? LocalizationService.Format("OfflineDrivesBannerHelpFormat", totalOfflineFiles)
            : LocalizationService.Text("OfflineDrivesBannerSimpleHelp");
        OfflineDriveRootsText.Text = _offlineRoots.Count > 0
            ? string.Join(Environment.NewLine, _offlineRoots.OrderBy(r => r, StringComparer.OrdinalIgnoreCase))
            : string.Empty;
        OfflineDriveRootsText.Visibility = _offlineRoots.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        string help;
        if (attention == 0 && storageUnavailable == 0)
        {
            help = LocalizationService.Text("CheckHealthyHelp");
        }
        else
        {
            help = attention == 0
                ? LocalizationService.Format(
                    "FilesCheckedFormat", result.FileProgress.CheckedFiles, result.FileProgress.MissingFiles)
                : LocalizationService.Format("CheckIssuesFormat", attention, total)
                    + " "
                    + LocalizationService.Format(
                        "FilesCheckedFormat", result.FileProgress.CheckedFiles, result.FileProgress.MissingFiles);
            if (storageUnavailable > 0)
            {
                help += " " + LocalizationService.Format("FilesStorageUnavailableFormat", storageUnavailable);
            }
        }

        SummaryHelpText.Text = help;
        PassedValueText.Text = LocalizationService.Number(passed);
        AttentionValueText.Text = LocalizationService.Number(attention);
        TotalValueText.Text = LocalizationService.Number(total);

        IssuesRepeater.ItemsSource = flatIssues;
        TvShowRelinkRepeater.ItemsSource = showGroups;
        IssuesSurface.Visibility = flatIssues.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        TvShowRelinkRepeater.Visibility = showGroups.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        RelinkFolderButton.Visibility = _missing.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        IssuesSection.Visibility = (flatIssues.Length > 0 || showGroups.Length > 0) ? Visibility.Visible : Visibility.Collapsed;
        NoIssuesState.Visibility = (flatIssues.Length == 0 && showGroups.Length == 0 && _staleTemps.Count == 0 && !hasOfflineStorage)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>
    /// How many movies need attention. A movie with both a missing file and thin metadata is one movie
    /// with a problem, so the two sources are unioned by movie id rather than added up.
    /// </summary>
    private int AttentionItemCount(LibraryHealthProgress result)
    {
        var movies = new HashSet<int>();
        var episodes = new HashSet<int>();

        foreach (var missing in _missing)
        {
            if (missing.MovieId is int movieId)
            {
                movies.Add(movieId);
            }
            else if (_missingEpisodeContexts.TryGetValue(missing.Id, out var episodeContext))
            {
                episodes.Add(episodeContext.EpisodeId);
            }
            else if (_missingEpisodeFiles.Contains(missing.Id))
            {
                // Context-absent episode file fallback: count uniquely without querying SQLite on the UI thread.
                episodes.Add(-missing.Id);
            }
        }

        foreach (var item in result.CurrentIssues)
        {
            if (_resolvedIssueMovieIds.Contains(item.MovieId))
            {
                continue;
            }
            movies.Add(item.MovieId);
        }

        return movies.Count + episodes.Count;
    }

    /// <summary>The episode a registered file belongs to, or null when it is not an episode file.</summary>
    private static int? EpisodeForFile(int mediaFileId)
    {
        try
        {
            return AppServices.Tv.FindEpisodeForMediaFile(mediaFileId);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>How many episodes the catalog holds, cached from the last background check pass.</summary>
    private int EpisodeTotal() => _episodeTotal;

    private static int EpisodeTotalFromCatalog()
    {
        try
        {
            return AppServices.Tv.ListShows().Sum(show => show.EpisodeCount);
        }
        catch (Exception)
        {
            return 0;
        }
    }

    /// <summary>
    /// Flat issue rows: movies whose metadata is incomplete, missing movie files, and any missing
    /// episode file whose show/season context could not be resolved.
    /// </summary>
    private LibraryIssueDisplayRecord[] BuildFlatIssues(LibraryHealthProgress result)
    {
        var rows = new List<LibraryIssueDisplayRecord>();

        foreach (var item in result.CurrentIssues)
        {
            if (_resolvedIssueMovieIds.Contains(item.MovieId))
            {
                continue;
            }
            rows.Add(new LibraryIssueDisplayRecord(
                item.Title,
                LocalizationService.Text("IssueMetadataReview"),
                LocalizationService.Text("Review"),
                MovieId: item.MovieId));
        }

        var offlineRows = new List<LibraryIssueDisplayRecord>();
        foreach (var missing in _missing)
        {
            if (_missingEpisodeContexts.ContainsKey(missing.Id))
            {
                continue;
            }

            if (IsPathOnOfflineRoot(missing.CurrentPath))
            {
                var root = ExtractStorageRoot(missing.CurrentPath) ?? missing.CurrentPath;
                offlineRows.Add(new LibraryIssueDisplayRecord(
                    Path.GetFileName(missing.CurrentPath),
                    LocalizationService.Format("IssueDriveOfflineFormat", root),
                    LocalizationService.Text("ViewAction"),
                    missing.Id,
                    LocalizationService.Text("Relink")));
                continue;
            }

            rows.Add(new LibraryIssueDisplayRecord(
                Path.GetFileName(missing.CurrentPath),
                LocalizationService.Text(
                    _missingEpisodeFiles.Contains(missing.Id) ? "IssueEpisodeFileMissing" : "IssueMovieMissing"),
                LocalizationService.Text("ViewAction"),
                missing.Id,
                LocalizationService.Text("Relink")));
        }

        rows.AddRange(offlineRows);
        return rows.ToArray();
    }

    private TvShowRelinkGroupRecord[] BuildShowGroups()
    {
        var inputs = new List<CheckLibraryEpisodeInput>();
        var showOfflineCounts = new Dictionary<int, int>();

        foreach (var missing in _missing)
        {
            if (!_missingEpisodeContexts.TryGetValue(missing.Id, out var context))
            {
                continue;
            }

            if (IsPathOnOfflineRoot(missing.CurrentPath))
            {
                showOfflineCounts[context.ShowId] = showOfflineCounts.TryGetValue(context.ShowId, out var prev) ? prev + 1 : 1;
            }

            inputs.Add(new CheckLibraryEpisodeInput(
                context.MediaFileId,
                context.EpisodeId,
                context.ShowId,
                context.ShowTitle,
                context.SeasonNumber,
                context.EpisodeNumber,
                context.EpisodeTitle,
                Path.GetFileName(missing.CurrentPath)));
        }

        var groups = CheckLibraryGroupingPolicy.BuildShowGroups(inputs, _expandedShowIds);
        CheckLibraryGroupingPolicy.PruneExpandedShowIds(_expandedShowIds, groups);

        var relinkLabel = LocalizationService.Text("Relink");
        var viewLabel = LocalizationService.Text("ViewAction");
        var offlineBadge = LocalizationService.Text("DriveOfflineBadge");

        return groups
            .Select(group =>
            {
                var count = group.Episodes.Count;
                var countText = count == 1
                    ? LocalizationService.Text("MissingEpisodeSingle")
                    : LocalizationService.Format("MissingEpisodesCountFormat", count);
                if (showOfflineCounts.TryGetValue(group.ShowId, out var offlineCount) && offlineCount > 0)
                {
                    countText = $"{countText} · {offlineBadge}";
                }
                var episodeRows = group.Episodes
                    .Select(episode => new TvEpisodeRelinkRow(episode, relinkLabel))
                    .ToArray();

                return new TvShowRelinkGroupRecord(
                    group.ShowId,
                    group.ShowTitle,
                    countText,
                    viewLabel,
                    group.IsExpanded,
                    episodeRows);
            })
            .ToArray();
    }

    /// <summary>
    /// Reads the missing files straight from the catalog, which is where the pass just recorded them.
    /// Called once per pass; every later redraw uses the captured list.
    /// </summary>
    private static IReadOnlyList<Domain.Library.Movies.MediaFile> MissingFiles()
    {
        try
        {
            var missing = AppServices.MissingMediaFiles();
            return missing.Where(file =>
            {
                if (EpisodeForFile(file.Id) is int episodeId)
                {
                    var epFiles = AppServices.Tv.ListEpisodeFiles(episodeId);
                    return !epFiles.Any(f => f.Id != file.Id && f.Status == MediaFileStatus.Present);
                }
                else if (file.MovieId is int movieId)
                {
                    var movieFiles = AppServices.MediaFilesForMovie(movieId);
                    return !movieFiles.Any(f => f.Id != file.Id && f.Status == MediaFileStatus.Present);
                }
                return true;
            }).ToList();
        }
        catch (Exception)
        {
            return [];
        }
    }

    /// <summary>Scans a configured media folder path and surfaces confident/needs-review results.</summary>
    public async Task ScanFolderPathAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !AppServices.IsAvailable)
        {
            return;
        }

        var trimmed = path.Trim();
        var entry = AppSettingsStore.ConfiguredMediaFolderEntries
            .FirstOrDefault(e => string.Equals(e.Path, trimmed, StringComparison.OrdinalIgnoreCase))
            ?? new MediaFolderEntry(trimmed, MediaFolderKind.Auto, Enabled: true);

        await RunFolderScanAsync(entry);
    }

    /// <summary>Handles dropped files (via manual file validation) and dropped folders (via folder scan).</summary>
    public async Task ImportDroppedPathsAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0 || !AppServices.IsAvailable)
        {
            return;
        }

        var (filePaths, folderPaths) = await Task.Run(() => PartitionDroppedPaths(paths));
        if (filePaths.Count > 0)
        {
            await ProcessManualFilesAsync(filePaths);
        }

        foreach (var folder in folderPaths)
        {
            await ScanFolderPathAsync(folder);
        }
    }

    private async void AddFileButton_Click(object sender, RoutedEventArgs e)
    {
        if (!AppServices.IsAvailable)
        {
            return;
        }

        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, MainWindow.WindowHandle);
            var files = await picker.PickMultipleFilesAsync();
            if (files is null || files.Count == 0)
            {
                return;
            }

            var paths = files
                .Select(file => file.Path)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .ToArray();

            if (paths.Length > 0)
            {
                await ProcessManualFilesAsync(paths);
            }
        }
        catch (Exception error)
        {
            await ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
    }

    private async void ScanUnregisteredButton_Click(object sender, RoutedEventArgs e)
    {
        if (!AppServices.IsAvailable)
        {
            return;
        }

        var (generation, token) = BeginBackgroundOperation();
        try
        {
            var progress = CreateFolderScanProgress(generation, token);
            var entries = await AppServices.MediaFolderScanner
                .ListUnregisteredFilesAsync(recursive: true, progress: progress, cancellationToken: token);

            token.ThrowIfCancellationRequested();
            _unregisteredRows.Clear();
            foreach (var entry in entries)
            {
                _unregisteredRows.Add(CreateUnregisteredRow(entry.Item, LocalizationService.Text("NeedsMatch")));
            }

            _state = LibraryCheckState.Idle;
            if (_unregisteredRows.Count == 0)
            {
                ShowScanStatus(InfoBarSeverity.Informational, LocalizationService.Text("FolderScanNothingNew"));
            }
        }
        catch (OperationCanceledException)
        {
            if (IsCurrentRun(generation, token))
            {
                _state = LibraryCheckState.Cancelled;
            }
        }
        catch (Exception error)
        {
            if (IsCurrentRun(generation, token))
            {
                _failure = MetadataErrorText.For(error);
                _state = LibraryCheckState.Failed;
            }
        }
        finally
        {
            EndBackgroundOperation(generation, token);
        }
    }

    private async void FixUnregisteredMatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: UnregisteredReviewRow row } || !AppServices.IsAvailable)
        {
            return;
        }

        try
        {
            var preview = await ShowMatchDialogForItemAsync(row.Item);
            if (preview is null)
            {
                return;
            }

            var selection = new ImportSelection(
                row.Item,
                preview,
                ExistingShowId: null,
                OriginalLocalTitle: null,
                IsExcluded: false,
                LocalOnly: false);

            var batch = await AppServices.Import.ImportSelectedAsync(new[] { selection }, CancellationToken.None);
            if (batch.AddedCount > 0)
            {
                _unregisteredRows.Remove(row);
                RefreshUnregisteredSection();
                MediaRegistered?.Invoke(this, EventArgs.Empty);
                AppToastService.Show(LocalizationService.Format("AddedToLibraryToastFormat", batch.AddedCount), InfoBarSeverity.Success);
            }
        }
        catch (Exception error)
        {
            await ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
    }

    private void SkipUnregistered_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: UnregisteredReviewRow row })
        {
            _unregisteredRows.Remove(row);
            RefreshUnregisteredSection();
        }
    }

    private async void FixIssueMatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: LibraryIssueDisplayRecord { MovieId: int movieId } record } || !AppServices.IsAvailable)
        {
            return;
        }

        try
        {
            var candidate = await MatchMediaDialog.ShowForMovieAsync(this, record.Item, initialYear: null);
            if (candidate is null)
            {
                return;
            }

            await AppServices.MediaFolderScanner.FixMatchAsync(movieId, candidate, reviewMatch: false, CancellationToken.None);
            _resolvedIssueMovieIds.Add(movieId);
            Refresh();
            ShowScanStatus(InfoBarSeverity.Success, LocalizationService.Text("FixMatchUpdated"));
            MediaRegistered?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception error)
        {
            await ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
    }

    private async Task RunFolderScanAsync(MediaFolderEntry entry)
    {
        var (generation, token) = BeginBackgroundOperation();
        try
        {
            var progress = CreateFolderScanProgress(generation, token);
            var scanResult = await AppServices.MediaFolderScanner
                .ScanFolderAsync(entry, recursive: true, progress: progress, cancellationToken: token);

            token.ThrowIfCancellationRequested();

            var registeredCount = 0;
            if (scanResult.ConfidentMatches.Count > 0)
            {
                var selections = scanResult.ConfidentMatches
                    .Select(item => new ImportSelection(
                        item.Item,
                        item.Preview,
                        ExistingShowId: null,
                        OriginalLocalTitle: null,
                        IsExcluded: false,
                        LocalOnly: false))
                    .ToArray();

                var batch = await AppServices.Import.ImportSelectedAsync(selections, token);
                registeredCount = batch.AddedCount;
                if (registeredCount > 0)
                {
                    MediaRegistered?.Invoke(this, EventArgs.Empty);
                    AppToastService.Show(LocalizationService.Format("AddedToLibraryToastFormat", registeredCount), InfoBarSeverity.Success);
                }
            }

            _unregisteredRows.Clear();
            foreach (var item in scanResult.NeedsReview)
            {
                var reason = string.IsNullOrWhiteSpace(item.ValidationError)
                    ? LocalizationService.Text("NeedsMatch")
                    : item.ValidationError;
                _unregisteredRows.Add(CreateUnregisteredRow(item.Item, reason));
            }

            _state = LibraryCheckState.Idle;
            if (registeredCount == 0 && _unregisteredRows.Count == 0 && scanResult.DiscoveryErrors.Count == 0)
            {
                ShowScanStatus(InfoBarSeverity.Informational, LocalizationService.Text("FolderScanNothingNew"));
            }
            else
            {
                ShowScanStatus(
                    _unregisteredRows.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success,
                    LocalizationService.Format(
                        "FolderScanSummaryFormat",
                        registeredCount,
                        _unregisteredRows.Count,
                        scanResult.DiscoveryErrors.Count));
            }
        }
        catch (OperationCanceledException)
        {
            if (IsCurrentRun(generation, token))
            {
                _state = LibraryCheckState.Cancelled;
            }
        }
        catch (Exception error)
        {
            if (IsCurrentRun(generation, token))
            {
                _failure = MetadataErrorText.For(error);
                _state = LibraryCheckState.Failed;
            }
        }
        finally
        {
            EndBackgroundOperation(generation, token);
        }
    }

    private async Task ProcessManualFilesAsync(IReadOnlyList<string> filePaths)
    {
        var (generation, token) = BeginBackgroundOperation();
        try
        {
            var prepared = await AppServices.MediaFolderScanner
                .AddFilesManuallyAsync(filePaths, approvedRootsOverride: null, cancellationToken: token);

            var outsideRootsCount = prepared.Count(item => !item.IsApproved);
            var alreadyRegisteredCount = prepared.Count(item => item.IsAlreadyRegistered);
            var rejectedCount = prepared.Count(item => item.IsApproved && !item.IsAlreadyRegistered && !item.IsValid);
            var validItems = prepared.Where(item => item.IsValid && item.Item is not null).Select(item => item.Item!).ToArray();

            var confidentSelections = new List<ImportSelection>();
            var needsMatchRows = new List<UnregisteredReviewRow>();

            foreach (var item in validItems)
            {
                token.ThrowIfCancellationRequested();
                var preview = await AppServices.Import.PreviewMetadataAsync(item, token);
                if (preview.Status == ImportItemStatus.AlreadyInLibrary)
                {
                    alreadyRegisteredCount++;
                }
                else if (preview.Status == ImportItemStatus.Matched && preview.MatchStatus == MatchStatus.Matched)
                {
                    confidentSelections.Add(new ImportSelection(item, preview, null, null, false, false));
                }
                else
                {
                    needsMatchRows.Add(CreateUnregisteredRow(item, LocalizationService.Text("NeedsMatch")));
                }
            }

            var addedCount = 0;
            if (confidentSelections.Count > 0)
            {
                var batch = await AppServices.Import.ImportSelectedAsync(confidentSelections, token);
                addedCount = batch.AddedCount;
                if (addedCount > 0)
                {
                    MediaRegistered?.Invoke(this, EventArgs.Empty);
                    AppToastService.Show(LocalizationService.Format("AddedToLibraryToastFormat", addedCount), InfoBarSeverity.Success);
                }
            }

            foreach (var row in needsMatchRows)
            {
                if (_unregisteredRows.All(existing => !string.Equals(existing.FilePath, row.FilePath, StringComparison.OrdinalIgnoreCase)))
                {
                    _unregisteredRows.Add(row);
                }
            }

            _state = LibraryCheckState.Idle;
            if (outsideRootsCount > 0 && addedCount == 0 && needsMatchRows.Count == 0 && alreadyRegisteredCount == 0)
            {
                ShowScanStatus(
                    InfoBarSeverity.Warning,
                    LocalizationService.Format("AddFilesOutsideRootsFormat", outsideRootsCount));
            }
            else
            {
                ShowScanStatus(
                    outsideRootsCount > 0 || rejectedCount > 0 || needsMatchRows.Count > 0
                        ? InfoBarSeverity.Warning
                        : InfoBarSeverity.Success,
                    LocalizationService.Format(
                        "AddFilesResultFormat",
                        addedCount,
                        needsMatchRows.Count,
                        alreadyRegisteredCount,
                        outsideRootsCount + rejectedCount));
            }
        }
        catch (OperationCanceledException)
        {
            if (IsCurrentRun(generation, token))
            {
                _state = LibraryCheckState.Cancelled;
            }
        }
        catch (Exception error)
        {
            if (IsCurrentRun(generation, token))
            {
                _failure = MetadataErrorText.For(error);
                _state = LibraryCheckState.Failed;
            }
        }
        finally
        {
            EndBackgroundOperation(generation, token);
        }
    }

    private (long Generation, CancellationToken Token) BeginBackgroundOperation()
    {
        _checkGeneration++;
        var generation = _checkGeneration;
        _relinkRequests.Cancel();
        _cancellation?.Cancel();
        _cancellation?.Dispose();
        _cancellation = new CancellationTokenSource();
        var token = _cancellation.Token;

        _state = LibraryCheckState.Checking;
        _failure = null;
        CheckSectionSelector.SelectedItem = CheckTabHealthItem;
        UpdateSectionTabVisibility("health");
        CheckProgressBar.IsIndeterminate = true;
        CheckProgressText.Text = LocalizationService.Format("CheckedCountFormat", 0);
        Refresh();
        return (generation, token);
    }

    private void EndBackgroundOperation(long generation, CancellationToken token)
    {
        if (IsCurrentRun(generation, token))
        {
            CheckProgressBar.IsIndeterminate = false;
            Refresh();
        }
    }

    private IProgress<FolderScanProgress> CreateFolderScanProgress(long generation, CancellationToken token) =>
        new Progress<FolderScanProgress>(update =>
        {
            if (!IsCurrentCheck(generation, token))
            {
                return;
            }

            DispatcherQueue.TryEnqueue(() =>
            {
                if (IsCurrentCheck(generation, token))
                {
                    CheckProgressText.Text = LocalizationService.Format(
                        "ScanningFolderProgressFormat",
                        update.FolderPath,
                        update.Processed,
                        update.Total);
                }
            });
        });

    private async Task<ImportMetadataPreview?> ShowMatchDialogForItemAsync(DiscoveredMedia item)
    {
        var title = item.ParsedMedia?.Title ?? Path.GetFileNameWithoutExtension(item.Path);
        var year = item.ParsedMedia?.Year;
        if (item.Classification == DiscoveryClassification.TvEpisodeCandidate)
        {
            var show = await MatchMediaDialog.ShowForTvShowAsync(this, title, year);
            return show is null
                ? null
                : new ImportMetadataPreview(ImportItemStatus.Matched, MatchStatus.Matched, TvCandidate: show, IsManual: true);
        }

        var movie = await MatchMediaDialog.ShowForMovieAsync(this, title, year);
        return movie is null
            ? null
            : new ImportMetadataPreview(ImportItemStatus.Matched, MatchStatus.Matched, MovieCandidate: movie, IsManual: true);
    }

    private static UnregisteredReviewRow CreateUnregisteredRow(DiscoveredMedia item, string statusText)
    {
        var displayTitle = item.ParsedMedia?.Title ?? Path.GetFileNameWithoutExtension(item.Path);
        return new UnregisteredReviewRow(
            item,
            displayTitle,
            item.Path,
            statusText,
            LocalizationService.Text("FixMatch"),
            LocalizationService.Text("SkipItem"));
    }

    private void RefreshUnregisteredSection()
    {
        UnregisteredRepeater.ItemsSource = _unregisteredRows.Count == 0
            ? Array.Empty<UnregisteredReviewRow>()
            : _unregisteredRows.ToArray();
        UnregisteredSection.Visibility = _unregisteredRows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowScanStatus(InfoBarSeverity severity, string message, bool autoDismiss = false)
    {
        _ = autoDismiss;
        AppToastService.Show(message, severity);
    }

    private static (List<string> Files, List<string> Folders) PartitionDroppedPaths(IReadOnlyList<string> paths)
    {
        var files = new List<string>();
        var folders = new List<string>();
        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var trimmed = raw.Trim();
            if (Directory.Exists(trimmed))
            {
                folders.Add(trimmed);
            }
            else if (File.Exists(trimmed))
            {
                files.Add(trimmed);
            }
        }
        return (files, folders);
    }

    /// <summary>Runs the pass on a worker thread; the UI thread only draws progress.</summary>
    private async void RunCheckButton_Click(object sender, RoutedEventArgs e)
    {
        _checkGeneration++;
        var generation = _checkGeneration;
        _relinkRequests.Cancel();
        _cancellation?.Cancel();
        _cancellation?.Dispose();
        _cancellation = new CancellationTokenSource();
        var token = _cancellation.Token;

        _state = LibraryCheckState.Checking;
        _failure = null;
        _result = null;
        _missing = [];
        _missingEpisodeFiles = [];
        _missingEpisodeContexts = new Dictionary<int, MissingEpisodeRelinkContext>();
        _offlineRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _episodeTotal = 0;
        _expandedShowIds.Clear();
        _resolvedIssueMovieIds.Clear();
        _staleTemps = [];
        CheckProgressBar.IsIndeterminate = true;
        CheckProgressText.Text = LocalizationService.Format("CheckedCountFormat", 0);
        Refresh();

        try
        {
            var result = await Task.Run(() => AppServices.Reconciliation.CheckLibrary(
                progress: update =>
                {
                    if (!IsCurrentCheck(generation, token)) return;
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (IsCurrentCheck(generation, token)) ReportProgress(update);
                    });
                },
                isCancelled: () => token.IsCancellationRequested));

            token.ThrowIfCancellationRequested();
            _staleTemps = await Task.Run(() => AppServices.DetectStaleTempFiles(token: token), token);
            token.ThrowIfCancellationRequested();
            _result = result;
            var configuredFolderPaths = AppSettingsStore.ConfiguredMediaFolderEntries
                .Select(entry => entry.Path)
                .ToArray();
            var (missing, missingEpFiles, missingEpContexts, episodeTotal, offlineRoots) = await Task.Run(() =>
            {
                var m = MissingFiles();
                var contexts = AppServices.Tv.GetMissingEpisodeRelinkContexts(m.Select(file => file.Id));
                HashSet<int> epFiles = [.. m
                    .Where(file => contexts.ContainsKey(file.Id) || EpisodeForFile(file.Id) is not null)
                    .Select(file => file.Id)];
                var epTotal = EpisodeTotalFromCatalog();
                var offline = ProbeOfflineRoots(m.Select(file => file.CurrentPath).Concat(configuredFolderPaths));
                return (m, epFiles, contexts, epTotal, offline);
            }, token);

            token.ThrowIfCancellationRequested();
            _missing = missing;
            _missingEpisodeFiles = missingEpFiles;
            _missingEpisodeContexts = missingEpContexts;
            _offlineRoots = offlineRoots;
            _episodeTotal = episodeTotal;
            _state = LibraryCheckState.Complete;
            _lastStorageSnapshot = null;
        }
        catch (OperationCanceledException)
        {
            if (IsCurrentRun(generation, token))
            {
                _state = LibraryCheckState.Cancelled;
                CheckProgressBar.IsIndeterminate = false;
                Refresh();
            }
        }
        catch (Exception error)
        {
            if (IsCurrentRun(generation, token))
            {
                _failure = MetadataErrorText.For(error);
                _state = LibraryCheckState.Failed;
            }
        }
        finally
        {
            if (IsCurrentRun(generation, token))
            {
                CheckProgressBar.IsIndeterminate = false;
                Refresh();
            }
        }
    }

    private bool IsCurrentCheck(long generation, CancellationToken token) =>
        generation == _checkGeneration && _cancellation?.Token == token && !token.IsCancellationRequested;

    private bool IsCurrentRun(long generation, CancellationToken token) =>
        generation == _checkGeneration && _cancellation?.Token == token;

    private void ReportProgress(LibraryHealthProgress update) =>
        CheckProgressText.Text = LocalizationService.Format(
            "CheckedCountFormat",
            update.FileProgress.CheckedFiles);

    private void CancelCheckButton_Click(object sender, RoutedEventArgs e)
    {
        _cancellation?.Cancel();
        CancelCheckButton.IsEnabled = false;
    }

    private async void RelinkAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: int mediaFileId })
        {
            return;
        }

        var missing = _missing.FirstOrDefault(file => file.Id == mediaFileId);
        if (missing is null)
        {
            return;
        }

        var request = _relinkRequests.Begin();
        TBDMovies.Application.Dto.RelinkPreview? preview = null;
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            foreach (var extension in MediaFormatPolicy.SupportedVideoExtensions)
            {
                picker.FileTypeFilter.Add(extension);
            }
            WinRT.Interop.InitializeWithWindow.Initialize(picker, MainWindow.WindowHandle);

            var picked = await picker.PickSingleFileAsync();
            if (picked is null || !request.IsCurrent)
            {
                return;
            }

            var candidatePath = picked.Path;

            // 1. Validate candidate before mutation
            var prepared = await Task.Run(
                () => AppServices.Reconciliation.PrepareMediaRelink(mediaFileId, candidatePath,
                    () => request.Token.IsCancellationRequested), request.Token);
            preview = prepared;
            if (!request.IsCurrent)
            {
                AppServices.Reconciliation.DiscardMediaRelinkPreview(prepared.PreviewId);
                preview = null;
                return;
            }

            // 2. Show confirmation dialog
            var message = LocalizationService.Format(
                "RelinkConfirmMessage",
                missing.CurrentPath,
                candidatePath,
                missing.FileSize);

            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                RequestedTheme = ThemeService.ElementTheme,
                FlowDirection = LocalizationService.FlowDirection,
                Title = LocalizationService.Text("RelinkTitle"),
                Content = message,
                PrimaryButtonText = LocalizationService.Text("Confirm"),
                CloseButtonText = LocalizationService.Text("Cancel"),
                DefaultButton = ContentDialogButton.Primary,
            };

            var dialogResult = await ContentDialogCoordinator.ShowAsync(dialog);
            if (dialogResult != ContentDialogResult.Primary || !request.IsCurrent)
            {
                AppServices.Reconciliation.DiscardMediaRelinkPreview(prepared.PreviewId);
                preview = null;
                return;
            }

            // 3. Confirm relink (updates SQLite record, does not move/delete candidate file)
            await Task.Run(
                () => AppServices.Reconciliation.ConfirmMediaRelink(prepared.PreviewId,
                    () => request.Token.IsCancellationRequested), request.Token);
            preview = null;
            if (!request.IsCurrent) return;

            // 4. Immediate UI update
            _missing = _missing.Where(file => file.Id != mediaFileId).ToList();
            _missingEpisodeFiles.Remove(mediaFileId);
            _lastStorageSnapshot = null;

            Refresh();

            ShowScanStatus(
                InfoBarSeverity.Success,
                LocalizationService.Text("RelinkSuccess"),
                autoDismiss: true);
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (request.IsCurrent)
            {
                await ShowMessageAsync(
                    LocalizationService.Text("Failed"),
                    LocalizationService.Text("RelinkFailedHelp"));
            }
        }
        finally
        {
            if (preview is not null)
            {
                AppServices.Reconciliation.DiscardMediaRelinkPreview(preview.PreviewId);
            }
        }
    }

    private async void RelinkFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (_missing.Count == 0)
        {
            return;
        }

        var request = _relinkRequests.Begin();
        string? previewId = null;
        RelinkFolderButton.IsEnabled = false;
        try
        {
            var picker = new Windows.Storage.Pickers.FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, MainWindow.WindowHandle);

            var folder = await picker.PickSingleFolderAsync();
            if (folder is null || !request.IsCurrent)
            {
                return;
            }

            var preview = await Task.Run(
                () => AppServices.Reconciliation.PrepareBatchFolderRelink(
                    folder.Path,
                    () => request.Token.IsCancellationRequested),
                request.Token);

            previewId = preview.PreviewId;
            if (!request.IsCurrent)
            {
                return;
            }

            if (preview.Matches.Count == 0)
            {
                ShowScanStatus(
                    InfoBarSeverity.Informational,
                    LocalizationService.Text("BatchRelinkNoMatches"),
                    autoDismiss: true);
                return;
            }

            var message = LocalizationService.Format(
                "BatchRelinkConfirmMessage",
                preview.Matches.Count,
                folder.Path,
                preview.UnmatchedMissingCount,
                preview.SkippedAmbiguousCount);

            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                RequestedTheme = ThemeService.ElementTheme,
                FlowDirection = LocalizationService.FlowDirection,
                Title = LocalizationService.Text("BatchRelinkTitle"),
                Content = message,
                PrimaryButtonText = LocalizationService.Text("Confirm"),
                CloseButtonText = LocalizationService.Text("Cancel"),
                DefaultButton = ContentDialogButton.Primary,
            };

            var dialogResult = await ContentDialogCoordinator.ShowAsync(dialog);
            if (dialogResult != ContentDialogResult.Primary || !request.IsCurrent)
            {
                return;
            }

            var result = await Task.Run(
                () => AppServices.Reconciliation.ConfirmBatchFolderRelink(
                    preview.PreviewId,
                    () => request.Token.IsCancellationRequested),
                request.Token);
            previewId = null;

            if (!request.IsCurrent)
            {
                return;
            }

            if (result.RelinkedMediaFileIds.Count > 0)
            {
                var relinkedSet = result.RelinkedMediaFileIds.ToHashSet();
                _missing = _missing.Where(file => !relinkedSet.Contains(file.Id)).ToList();
                foreach (var id in result.RelinkedMediaFileIds)
                {
                    _missingEpisodeFiles.Remove(id);
                }
                _missingEpisodeContexts = _missingEpisodeContexts
                    .Where(kv => !relinkedSet.Contains(kv.Key))
                    .ToDictionary(kv => kv.Key, kv => kv.Value);
                _lastStorageSnapshot = null;
                Refresh();
            }

            ShowScanStatus(
                InfoBarSeverity.Success,
                LocalizationService.Format("BatchRelinkSuccess", result.RelinkedCount),
                autoDismiss: true);
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (request.IsCurrent)
            {
                await ShowMessageAsync(
                    LocalizationService.Text("Failed"),
                    LocalizationService.Text("RelinkFailedHelp"));
            }
        }
        finally
        {
            RelinkFolderButton.IsEnabled = true;
            if (!string.IsNullOrWhiteSpace(previewId))
            {
                AppServices.Reconciliation.DiscardBatchFolderRelinkPreview(previewId);
            }
        }
    }

    /// <summary>
    /// The row action button. A metadata-issue row opens the movie's details so the user can review and
    /// rematch its metadata, which is the one place a movie's metadata can be changed. A missing-file row
    /// instead opens the folder the file used to live in, which is the one thing that can be done about it
    /// without a relink candidate. The button carries its whole record, so the id kind that is present
    /// decides the action and two missing files that share a name are still told apart by media-file id.
    /// </summary>
    private async void IssueAction_Click(object sender, RoutedEventArgs e)
    {
        await Task.CompletedTask;
        if (sender is not Button { Tag: LibraryIssueDisplayRecord record })
        {
            return;
        }

        // Metadata review: hand the movie id to the shell, which navigates to the movie's details.
        if (record.MovieId is int movieId)
        {
            MovieReviewRequested?.Invoke(this, movieId);
            return;
        }

        // Missing file: navigate to the item's details (Movie or TV Show), resolved by media-file id.
        if (record.MediaFileId is not int mediaFileId)
        {
            return;
        }

        var missing = _missing.FirstOrDefault(file => file.Id == mediaFileId);
        if (missing is null)
        {
            return;
        }

        if (missing.MovieId is int movieTargetId)
        {
            MovieReviewRequested?.Invoke(this, movieTargetId);
            return;
        }

        var showId = AppServices.Tv.FindShowForMediaFile(mediaFileId);
        if (showId is int validShowId)
        {
            ShowReviewRequested?.Invoke(this, validShowId);
        }
    }

    private void ShowGroupToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: TvShowRelinkGroupRecord group })
        {
            return;
        }

        group.IsExpanded = !group.IsExpanded;
        if (group.IsExpanded)
        {
            _expandedShowIds.Add(group.ShowId);
        }
        else
        {
            _expandedShowIds.Remove(group.ShowId);
        }
    }

    private void ShowGroupView_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: int showId })
        {
            return;
        }

        ShowReviewRequested?.Invoke(this, showId);
    }

    private async Task ShowMessageAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ThemeService.ElementTheme,
            FlowDirection = LocalizationService.FlowDirection,
            Title = title,
            Content = message,
            CloseButtonText = LocalizationService.Text("Close"),
        };

        await ContentDialogCoordinator.ShowAsync(dialog);
    }

    private void ReloadStorageAnalysisFromCatalog()
    {
        var (_, libraryDuplicates, rows) = AppServices.GetStorageAnalysisSnapshot();
        _storageRows = rows;
        _libraryDuplicates = libraryDuplicates;
        RebuildMergedDuplicates();
    }

    private void RebuildMergedDuplicates()
    {
        _mergedDuplicates = _exactDuplicates.Count == 0
            ? _libraryDuplicates
            : MergeDuplicateGroups(_libraryDuplicates, _exactDuplicates);
    }

    private static IReadOnlyList<DuplicateGroup> MergeDuplicateGroups(
        IReadOnlyList<DuplicateGroup> libraryGroups,
        IReadOnlyList<DuplicateGroup> exactGroups)
    {
        if (exactGroups.Count == 0)
        {
            return libraryGroups;
        }

        var libraryPathSets = libraryGroups
            .Select(g => new HashSet<string>(
                g.Files.Select(f => NormalizePathForCompare(f.FilePath)).Where(p => !string.IsNullOrEmpty(p)),
                StringComparer.OrdinalIgnoreCase))
            .ToArray();

        var merged = new List<DuplicateGroup>(libraryGroups.Count + exactGroups.Count);
        merged.AddRange(libraryGroups);

        foreach (var exact in exactGroups)
        {
            if (exact.Files.Count < 2)
            {
                continue;
            }

            var exactPaths = exact.Files
                .Select(f => NormalizePathForCompare(f.FilePath))
                .Where(p => !string.IsNullOrEmpty(p))
                .ToArray();

            if (exactPaths.Length < 2)
            {
                continue;
            }

            var alreadyCovered = libraryPathSets.Any(set => exactPaths.All(set.Contains));
            if (!alreadyCovered)
            {
                merged.Add(exact);
            }
        }

        return merged
            .OrderByDescending(g => g.ReclaimableBytes)
            .ThenBy(g => g.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.Kind)
            .ToArray();
    }

    private static string NormalizePathForCompare(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        return path.Trim().Replace('/', '\\');
    }

    private void PruneDeletedFromExactDuplicates(IReadOnlyList<string> deletedPaths)
    {
        if (_exactDuplicates.Count == 0 || deletedPaths.Count == 0)
        {
            return;
        }

        var deletedSet = new HashSet<string>(
            deletedPaths.Select(NormalizePathForCompare).Where(p => !string.IsNullOrEmpty(p)),
            StringComparer.OrdinalIgnoreCase);

        if (deletedSet.Count == 0)
        {
            return;
        }

        var updated = new List<DuplicateGroup>(_exactDuplicates.Count);
        foreach (var group in _exactDuplicates)
        {
            var remaining = group.Files
                .Where(f => !deletedSet.Contains(NormalizePathForCompare(f.FilePath)))
                .ToArray();

            if (remaining.Length < 2)
            {
                continue;
            }

            // Ensure at least one file remains recommended to keep.
            if (!remaining.Any(f => f.IsRecommendedToKeep))
            {
                remaining[0] = remaining[0] with { IsRecommendedToKeep = true };
            }

            long totalBytes = 0;
            long reclaimableBytes = 0;
            foreach (var file in remaining)
            {
                var size = Math.Max(0L, file.FileSizeBytes);
                totalBytes += size;
                if (!file.IsRecommendedToKeep)
                {
                    reclaimableBytes += size;
                }
            }

            updated.Add(group with
            {
                TotalBytes = totalBytes,
                ReclaimableBytes = reclaimableBytes,
                Files = remaining,
            });
        }

        _exactDuplicates = updated.ToArray();
    }

    private DuplicateFileCandidate[] CollectReclaimableDuplicateFiles()
    {
        var keepPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in _mergedDuplicates)
        {
            foreach (var file in group.Files)
            {
                if (file.IsRecommendedToKeep && !string.IsNullOrWhiteSpace(file.FilePath))
                {
                    keepPaths.Add(NormalizePathForCompare(file.FilePath));
                }
            }
        }

        var extras = new List<DuplicateFileCandidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in _mergedDuplicates)
        {
            foreach (var file in group.Files)
            {
                if (file.IsRecommendedToKeep || !file.IsPresent || string.IsNullOrWhiteSpace(file.FilePath))
                {
                    continue;
                }

                var key = NormalizePathForCompare(file.FilePath);
                if (!keepPaths.Contains(key) && seen.Add(key))
                {
                    extras.Add(file);
                }
            }
        }

        return extras.ToArray();
    }

    private void RefreshMissingEpisodeGapsSection()
    {
        if (_missingEpisodeGaps.Count == 0)
        {
            MissingEpisodeGapsSummaryText.Visibility = Visibility.Collapsed;
            MissingEpisodeGapsEmptyText.Visibility = Visibility.Visible;
            MissingEpisodeGapsSurface.Visibility = Visibility.Collapsed;
            MissingEpisodeGapsRepeater.ItemsSource = Array.Empty<MissingEpisodeGapRow>();
            return;
        }

        MissingEpisodeGapsSummaryText.Text = LocalizationService.Format("MissingEpisodeGapsSummaryFormat", _missingEpisodeGaps.Count);
        MissingEpisodeGapsSummaryText.Visibility = Visibility.Visible;
        MissingEpisodeGapsEmptyText.Visibility = Visibility.Collapsed;
        MissingEpisodeGapsSurface.Visibility = Visibility.Visible;

        var openDetailsLabel = LocalizationService.Text("OpenDetails");
        var rows = _missingEpisodeGaps
            .Select(gap => new MissingEpisodeGapRow(
                gap.ShowId,
                LocalizationService.Digits($"{gap.ShowTitle} · S{gap.SeasonNumber:D2}"),
                LocalizationService.Format(
                    "SeasonMissingEpisodesMessageFormat",
                    TvEpisodeGapDetector.FormatMissingEpisodes(gap.MissingEpisodeNumbers)),
                openDetailsLabel))
            .ToArray();

        MissingEpisodeGapsRepeater.ItemsSource = rows;
    }

    private void RefreshSmartCleanupSection()
    {
        var isBusy = _isScanningCleanup || _isScanningDeepDuplicates;
        ScanCleanupButton.IsEnabled = !isBusy;
        ScanCleanupButton.Content = LocalizationService.Text(_isScanningCleanup ? "ScanningCleanup" : "ScanCleanup");
        DeepDuplicateScanButton.IsEnabled = !isBusy;
        DeepDuplicateScanButton.Content = LocalizationService.Text(_isScanningDeepDuplicates ? "DeepExactScanning" : "DeepExactScan");
        SmartCleanupProgressBar.Visibility = isBusy ? Visibility.Visible : Visibility.Collapsed;

        var openFolderLabel = LocalizationService.Text("OpenFolder");
        var openDetailsLabel = LocalizationService.Text("OpenDetails");

        if (_hasCleanupScan)
        {
            OrphanedSubtitlesSection.Visibility = Visibility.Visible;
            var orphanRows = _orphanedSubtitles
                .Select(item => new OrphanedSubtitleRow(
                    item.FileName,
                    item.FilePath,
                    FormatParentDirectory(item.FilePath),
                    openFolderLabel))
                .ToArray();
            OrphanedSubtitlesRepeater.ItemsSource = orphanRows;
            OrphanedSubtitlesSurface.Visibility = orphanRows.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            OrphanedSubtitlesEmptyText.Visibility = orphanRows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            DeleteOrphanedSubtitlesButton.Visibility = orphanRows.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            DeleteOrphanedSubtitlesButton.IsEnabled = orphanRows.Length > 0 && !isBusy;
        }
        else
        {
            OrphanedSubtitlesSection.Visibility = Visibility.Collapsed;
            OrphanedSubtitlesRepeater.ItemsSource = Array.Empty<OrphanedSubtitleRow>();
            OrphanedSubtitlesSurface.Visibility = Visibility.Collapsed;
            OrphanedSubtitlesEmptyText.Visibility = Visibility.Collapsed;
            DeleteOrphanedSubtitlesButton.Visibility = Visibility.Collapsed;
        }

        var showDuplicateSection = _mergedDuplicates.Count > 0 || _hasCleanupScan || _hasDeepDuplicateScan;
        SmartCleanupResultsPanel.Visibility = (_hasCleanupScan || showDuplicateSection)
            ? Visibility.Visible
            : Visibility.Collapsed;

        var reclaimableExtras = CollectReclaimableDuplicateFiles();
        var reclaimableBytes = reclaimableExtras.Sum(f => Math.Max(0L, f.FileSizeBytes));
        var canCleanRecommended = reclaimableExtras.Length > 0 && reclaimableBytes > 0;
        CleanRecommendedDuplicatesButton.Visibility = canCleanRecommended
            ? Visibility.Visible
            : Visibility.Collapsed;
        CleanRecommendedDuplicatesButton.IsEnabled = canCleanRecommended && !isBusy;
        CleanRecommendedDuplicatesButton.Content = reclaimableBytes > 0
            ? LocalizationService.Format("CleanRecommendedDuplicatesFormat", StorageAnalysisService.FormatBytes(reclaimableBytes))
            : LocalizationService.Text("CleanRecommendedDuplicates");

        if (!showDuplicateSection)
        {
            DuplicateMediaRepeater.ItemsSource = Array.Empty<DuplicateGroupRow>();
            DuplicateMediaRepeater.Visibility = Visibility.Collapsed;
            DuplicateMediaEmptyText.Visibility = Visibility.Collapsed;
            return;
        }

        var rowsByPath = new Dictionary<string, MediaFileStorageRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in _storageRows)
        {
            var normalized = NormalizePathForCompare(row.FilePath);
            if (!string.IsNullOrEmpty(normalized))
            {
                rowsByPath[normalized] = row;
            }
        }

        var keepBestLabel = LocalizationService.Text("KeepBestBadge");
        var missingLabel = LocalizationService.Text("DuplicateFileMissingBadge");
        var recycleLabel = LocalizationService.Text("RecycleAction");
        var deleteLabel = LocalizationService.Text("Delete");

        var duplicateGroupRows = _mergedDuplicates
            .Select(group =>
            {
                var kindLabel = group.Kind switch
                {
                    DuplicateGroupKind.MultiFileMovie => LocalizationService.Text("DuplicateKindMultiFileMovie"),
                    DuplicateGroupKind.MultiFileEpisode => LocalizationService.Text("DuplicateKindMultiFileEpisode"),
                    DuplicateGroupKind.SameExternalIdMovie => LocalizationService.Text("DuplicateKindSameExternalId"),
                    DuplicateGroupKind.ExactBinaryMatch => LocalizationService.Text("DuplicateKindExactCopy"),
                    _ => LocalizationService.Text("DuplicateKindMultiFileMovie"),
                };

                var summaryBase = LocalizationService.Format(
                    "DuplicateGroupSummaryFormat",
                    group.Files.Count,
                    StorageAnalysisService.FormatBytes(group.TotalBytes),
                    StorageAnalysisService.FormatBytes(group.ReclaimableBytes));
                var summaryText = $"{kindLabel} · {summaryBase}";

                var primaryFile = group.Files.FirstOrDefault();
                MediaFileStorageRow? primaryRow = null;
                if (primaryFile is not null)
                {
                    rowsByPath.TryGetValue(NormalizePathForCompare(primaryFile.FilePath), out primaryRow);
                }

                var isShow = group.Kind == DuplicateGroupKind.MultiFileEpisode
                    || (group.Kind == DuplicateGroupKind.ExactBinaryMatch
                        && primaryRow is { ShowId: > 0, MovieId: null });

                var canOpenDetails = group.PrimaryItemId is > 0
                    && (group.Kind != DuplicateGroupKind.ExactBinaryMatch
                        || primaryRow is { MovieId: > 0 } or { ShowId: > 0 });

                var fileRows = group.Files
                    .Select(file =>
                    {
                        var fileName = Path.GetFileName(file.FilePath);
                        if (string.IsNullOrWhiteSpace(fileName))
                        {
                            fileName = file.FilePath;
                        }

                        var metaParts = new List<string>(5)
                        {
                            LocalizationService.Digits(StorageAnalysisService.FormatBytes(file.FileSizeBytes)),
                        };
                        if (!string.IsNullOrWhiteSpace(file.Resolution))
                        {
                            metaParts.Add(LocalizationService.Digits(file.Resolution));
                        }
                        if (!string.IsNullOrWhiteSpace(file.Codec))
                        {
                            metaParts.Add(file.Codec);
                        }
                        if (!string.IsNullOrWhiteSpace(file.Source))
                        {
                            metaParts.Add(file.Source);
                        }
                        if (!file.IsPresent)
                        {
                            metaParts.Add(missingLabel);
                        }

                        var supportsRecycle = RecycleBinFileDeleter.IsRecycleBinSupportedPath(file.FilePath);
                        var showActions = !file.IsRecommendedToKeep && file.IsPresent;
                        return new DuplicateFileRow(
                            file.MediaFileId,
                            fileName,
                            file.FilePath,
                            FormatParentDirectory(file.FilePath),
                            file.FileSizeBytes,
                            string.Join(" · ", metaParts),
                            file.IsRecommendedToKeep,
                            keepBestLabel,
                            file.IsRecommendedToKeep ? Visibility.Visible : Visibility.Collapsed,
                            openFolderLabel,
                            supportsRecycle ? recycleLabel : deleteLabel,
                            showActions ? Visibility.Visible : Visibility.Collapsed);
                    })
                    .ToArray();

                return new DuplicateGroupRow(
                    group.Kind,
                    group.PrimaryItemId,
                    isShow,
                    group.Title,
                    summaryText,
                    openDetailsLabel,
                    canOpenDetails ? Visibility.Visible : Visibility.Collapsed,
                    fileRows);
            })
            .ToArray();

        DuplicateMediaRepeater.ItemsSource = duplicateGroupRows;
        DuplicateMediaRepeater.Visibility = duplicateGroupRows.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        DuplicateMediaEmptyText.Visibility = duplicateGroupRows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void DeleteTempFilesButton_Click(object sender, RoutedEventArgs e)
    {
        if (_staleTemps.Count == 0)
        {
            return;
        }

        var request = _cleanupRequests.Begin();
        try
        {
            var targets = _staleTemps.Select(t => t.FilePath).ToArray();
            var allSupportRecycleBin = targets.All(RecycleBinFileDeleter.IsRecycleBinSupportedPath);

            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                RequestedTheme = ThemeService.ElementTheme,
                FlowDirection = LocalizationService.FlowDirection,
                Title = LocalizationService.Text("DeleteTempFiles"),
                Content = allSupportRecycleBin
                    ? LocalizationService.Format("MoveTempFilesToRecycleBinConfirm", targets.Length)
                    : LocalizationService.Format("DeleteTempFilesConfirm", targets.Length)
                      + "\n\n"
                      + LocalizationService.Text("DeleteNetworkPermanentNote"),
                PrimaryButtonText = LocalizationService.Text(allSupportRecycleBin ? "MoveToRecycleBin" : "Delete"),
                CloseButtonText = LocalizationService.Text("Cancel"),
                DefaultButton = ContentDialogButton.Close,
            };

            var dialogResult = await ContentDialogCoordinator.ShowAsync(dialog);
            if (dialogResult != ContentDialogResult.Primary || !request.IsCurrent)
            {
                return;
            }

            DeleteTempFilesButton.IsEnabled = false;
            var stagingRoot = string.IsNullOrWhiteSpace(AppServices.DataFolder)
                ? null
                : Path.Combine(AppServices.DataFolder, "staging");
            var approvedRoots = await Task.Run(
                () => ApprovedRootsReader.ResolveApprovedRoots(
                    AppServices.SettingsStore,
                    dataFolder: stagingRoot,
                    verifyDirectoryExists: true),
                request.Token);

            var result = allSupportRecycleBin
                ? await SmartCleanupService.DeleteFilesSafelyAsync(
                    targets,
                    approvedRoots,
                    RecycleBinFileDeleter.RecycleFiles,
                    request.Token)
                : await SmartCleanupService.DeleteFilesSafelyAsync(
                    targets,
                    approvedRoots,
                    request.Token);
            if (!request.IsCurrent)
            {
                return;
            }

            var deletedSet = new HashSet<string>(result.DeletedPaths, StringComparer.OrdinalIgnoreCase);
            _staleTemps = _staleTemps.Where(t => !deletedSet.Contains(t.FilePath)).ToArray();
            _lastStorageSnapshot = null;
            Refresh();

            var status = LocalizationService.Format(
                allSupportRecycleBin ? "TempFilesRecycled" : "TempFilesDeleted",
                result.DeletedCount);
            if (result.Errors.Count > 0)
            {
                status += " " + LocalizationService.Format("CleanupErrorsFormat", result.Errors.Count);
            }

            ShowScanStatus(
                result.Errors.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success,
                status);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (request.IsCurrent)
            {
                ShowScanStatus(InfoBarSeverity.Error, error.Message);
            }
        }
    }

    private async void ScanCleanupButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isScanningCleanup || _isScanningDeepDuplicates)
        {
            return;
        }

        var request = _cleanupRequests.Begin();
        _isScanningCleanup = true;
        RefreshSmartCleanupSection();

        try
        {
            var approvedRoots = await Task.Run(
                () => ApprovedRootsReader.ResolveApprovedRoots(
                    AppServices.SettingsStore,
                    dataFolder: null,
                    verifyDirectoryExists: true),
                request.Token);

            IReadOnlyList<OrphanedSubtitleInfo> orphans =
                await SmartCleanupService.FindOrphanedSubtitlesAsync(approvedRoots, request.Token);

            var (_, libraryDuplicates, rows) = await Task.Run(
                () => AppServices.GetStorageAnalysisSnapshot(),
                request.Token);

            if (!request.IsCurrent)
            {
                return;
            }

            _orphanedSubtitles = orphans;
            _storageRows = rows;
            _libraryDuplicates = libraryDuplicates;
            _hasCleanupScan = true;
            RebuildMergedDuplicates();
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (request.IsCurrent)
            {
                ShowScanStatus(InfoBarSeverity.Error, error.Message);
            }
        }
        finally
        {
            if (request.IsCurrent)
            {
                _isScanningCleanup = false;
                RefreshSmartCleanupSection();
            }
        }
    }

    private async void DeepDuplicateScanButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isScanningCleanup || _isScanningDeepDuplicates)
        {
            return;
        }

        var request = _cleanupRequests.Begin();
        _isScanningDeepDuplicates = true;
        RefreshSmartCleanupSection();

        try
        {
            var approvedRoots = await Task.Run(
                () => ApprovedRootsReader.ResolveApprovedRoots(
                    AppServices.SettingsStore,
                    dataFolder: null,
                    verifyDirectoryExists: true),
                request.Token);

            var (_, libraryDuplicates, rows) = await Task.Run(
                () => AppServices.GetStorageAnalysisSnapshot(),
                request.Token);

            var registeredByPath = new Dictionary<string, MediaFileStorageRow>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
            {
                if (!string.IsNullOrWhiteSpace(row.FilePath))
                {
                    registeredByPath[row.FilePath] = row;
                }
                if (!string.IsNullOrWhiteSpace(row.PathKey))
                {
                    registeredByPath[row.PathKey] = row;
                }
            }

            var exactGroups = await StorageAnalysisService.FindExactBinaryDuplicatesAsync(
                approvedRoots,
                registeredByPath,
                request.Token);

            if (!request.IsCurrent)
            {
                return;
            }

            _storageRows = rows;
            _libraryDuplicates = libraryDuplicates;
            _exactDuplicates = exactGroups;
            _hasDeepDuplicateScan = true;
            RebuildMergedDuplicates();

            var addedExactCount = _mergedDuplicates.Count(g => g.Kind == DuplicateGroupKind.ExactBinaryMatch);
            ShowScanStatus(
                addedExactCount > 0 ? InfoBarSeverity.Informational : InfoBarSeverity.Success,
                addedExactCount > 0
                    ? LocalizationService.Format("DeepExactScanCompleteFormat", addedExactCount)
                    : LocalizationService.Text("DeepExactScanNoneFound"),
                autoDismiss: true);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (request.IsCurrent)
            {
                ShowScanStatus(InfoBarSeverity.Error, error.Message);
            }
        }
        finally
        {
            if (request.IsCurrent)
            {
                _isScanningDeepDuplicates = false;
                RefreshSmartCleanupSection();
            }
        }
    }

    private async void CleanRecommendedDuplicatesButton_Click(object sender, RoutedEventArgs e)
    {
        var extras = CollectReclaimableDuplicateFiles();
        if (extras.Length == 0)
        {
            return;
        }

        var request = _cleanupRequests.Begin();
        try
        {
            var targets = extras.Select(f => f.FilePath).ToArray();
            var totalBytes = extras.Sum(f => Math.Max(0L, f.FileSizeBytes));
            var formattedSize = StorageAnalysisService.FormatBytes(totalBytes);
            var allSupportRecycleBin = targets.All(RecycleBinFileDeleter.IsRecycleBinSupportedPath);

            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                RequestedTheme = ThemeService.ElementTheme,
                FlowDirection = LocalizationService.FlowDirection,
                Title = LocalizationService.Text("CleanDuplicatesTitle"),
                Content = allSupportRecycleBin
                    ? LocalizationService.Format("CleanDuplicatesRecycleConfirmFormat", targets.Length, formattedSize)
                    : LocalizationService.Format("CleanDuplicatesPermanentConfirmFormat", targets.Length, formattedSize)
                      + "\n\n"
                      + LocalizationService.Text("DeleteNetworkPermanentNote"),
                PrimaryButtonText = LocalizationService.Text(allSupportRecycleBin ? "MoveToRecycleBin" : "Delete"),
                CloseButtonText = LocalizationService.Text("Cancel"),
                DefaultButton = ContentDialogButton.Close,
            };

            var dialogResult = await ContentDialogCoordinator.ShowAsync(dialog);
            if (dialogResult != ContentDialogResult.Primary || !request.IsCurrent)
            {
                return;
            }

            CleanRecommendedDuplicatesButton.IsEnabled = false;
            var approvedRoots = await Task.Run(
                () => ApprovedRootsReader.ResolveApprovedRoots(
                    AppServices.SettingsStore,
                    dataFolder: null,
                    verifyDirectoryExists: true),
                request.Token);

            var result = allSupportRecycleBin
                ? await SmartCleanupService.DeleteFilesSafelyAsync(
                    targets,
                    approvedRoots,
                    RecycleBinFileDeleter.RecycleFiles,
                    request.Token)
                : await SmartCleanupService.DeleteFilesSafelyAsync(
                    targets,
                    approvedRoots,
                    request.Token);

            if (result.DeletedPaths.Count > 0)
            {
                await Task.Run(
                    () => AppServices.RemoveDeletedMediaFilesFromCatalog(result.DeletedPaths),
                    CancellationToken.None);
            }

            if (!request.IsCurrent)
            {
                return;
            }

            PruneDeletedFromExactDuplicates(result.DeletedPaths);
            _lastStorageSnapshot = null;
            ReloadStorageAnalysisFromCatalog();
            RefreshSmartCleanupSection();

            if (result.DeletedCount > 0)
            {
                MediaRegistered?.Invoke(this, EventArgs.Empty);
            }

            var status = LocalizationService.Format(
                allSupportRecycleBin ? "DuplicatesRecycledStatusFormat" : "DuplicatesDeletedStatusFormat",
                result.DeletedCount);
            if (result.Errors.Count > 0)
            {
                status += " " + LocalizationService.Format("CleanupErrorsFormat", result.Errors.Count);
            }

            ShowScanStatus(
                result.Errors.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success,
                status);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (request.IsCurrent)
            {
                ShowScanStatus(InfoBarSeverity.Error, error.Message);
            }
        }
    }

    private async void RecycleSingleDuplicate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: DuplicateFileRow row } || string.IsNullOrWhiteSpace(row.FilePath))
        {
            return;
        }

        var request = _cleanupRequests.Begin();
        try
        {
            var supportsRecycleBin = RecycleBinFileDeleter.IsRecycleBinSupportedPath(row.FilePath);
            var formattedSize = StorageAnalysisService.FormatBytes(Math.Max(0L, row.FileSizeBytes));

            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                RequestedTheme = ThemeService.ElementTheme,
                FlowDirection = LocalizationService.FlowDirection,
                Title = LocalizationService.Text("RecycleSingleDuplicateTitle"),
                Content = supportsRecycleBin
                    ? LocalizationService.Format("RecycleSingleDuplicateConfirmFormat", row.FileName, formattedSize)
                    : LocalizationService.Format("DeleteSingleDuplicateConfirmFormat", row.FileName, formattedSize)
                      + "\n\n"
                      + LocalizationService.Text("DeleteNetworkPermanentNote"),
                PrimaryButtonText = LocalizationService.Text(supportsRecycleBin ? "MoveToRecycleBin" : "Delete"),
                CloseButtonText = LocalizationService.Text("Cancel"),
                DefaultButton = ContentDialogButton.Close,
            };

            var dialogResult = await ContentDialogCoordinator.ShowAsync(dialog);
            if (dialogResult != ContentDialogResult.Primary || !request.IsCurrent)
            {
                return;
            }

            var approvedRoots = await Task.Run(
                () => ApprovedRootsReader.ResolveApprovedRoots(
                    AppServices.SettingsStore,
                    dataFolder: null,
                    verifyDirectoryExists: true),
                request.Token);

            var targets = new[] { row.FilePath };
            var result = supportsRecycleBin
                ? await SmartCleanupService.DeleteFilesSafelyAsync(
                    targets,
                    approvedRoots,
                    RecycleBinFileDeleter.RecycleFiles,
                    request.Token)
                : await SmartCleanupService.DeleteFilesSafelyAsync(
                    targets,
                    approvedRoots,
                    request.Token);

            if (result.DeletedPaths.Count > 0)
            {
                await Task.Run(
                    () => AppServices.RemoveDeletedMediaFilesFromCatalog(result.DeletedPaths),
                    CancellationToken.None);
            }

            if (!request.IsCurrent)
            {
                return;
            }

            PruneDeletedFromExactDuplicates(result.DeletedPaths);
            _lastStorageSnapshot = null;
            ReloadStorageAnalysisFromCatalog();
            RefreshSmartCleanupSection();

            if (result.DeletedCount > 0)
            {
                MediaRegistered?.Invoke(this, EventArgs.Empty);
            }

            var status = LocalizationService.Format(
                supportsRecycleBin ? "DuplicatesRecycledStatusFormat" : "DuplicatesDeletedStatusFormat",
                result.DeletedCount);
            if (result.Errors.Count > 0)
            {
                status += " " + LocalizationService.Format("CleanupErrorsFormat", result.Errors.Count);
            }

            ShowScanStatus(
                result.Errors.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success,
                status);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (request.IsCurrent)
            {
                ShowScanStatus(InfoBarSeverity.Error, error.Message);
            }
        }
    }

    private async void DeleteOrphanedSubtitlesButton_Click(object sender, RoutedEventArgs e)
    {
        if (_orphanedSubtitles.Count == 0)
        {
            return;
        }

        var request = _cleanupRequests.Begin();
        try
        {
            var targets = _orphanedSubtitles.Select(s => s.FilePath).ToArray();
            var allSupportRecycleBin = targets.All(RecycleBinFileDeleter.IsRecycleBinSupportedPath);

            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                RequestedTheme = ThemeService.ElementTheme,
                FlowDirection = LocalizationService.FlowDirection,
                Title = LocalizationService.Text("DeleteOrphanedSubtitles"),
                Content = allSupportRecycleBin
                    ? LocalizationService.Format("MoveOrphanedSubtitlesToRecycleBinConfirm", targets.Length)
                    : LocalizationService.Format("DeleteOrphanedSubtitlesConfirm", targets.Length)
                      + "\n\n"
                      + LocalizationService.Text("DeleteNetworkPermanentNote"),
                PrimaryButtonText = LocalizationService.Text(allSupportRecycleBin ? "MoveToRecycleBin" : "Delete"),
                CloseButtonText = LocalizationService.Text("Cancel"),
                DefaultButton = ContentDialogButton.Close,
            };

            var dialogResult = await ContentDialogCoordinator.ShowAsync(dialog);
            if (dialogResult != ContentDialogResult.Primary || !request.IsCurrent)
            {
                return;
            }

            DeleteOrphanedSubtitlesButton.IsEnabled = false;
            var approvedRoots = await Task.Run(
                () => ApprovedRootsReader.ResolveApprovedRoots(
                    AppServices.SettingsStore,
                    dataFolder: null,
                    verifyDirectoryExists: true),
                request.Token);

            var result = allSupportRecycleBin
                ? await SmartCleanupService.DeleteFilesSafelyAsync(
                    targets,
                    approvedRoots,
                    RecycleBinFileDeleter.RecycleFiles,
                    request.Token)
                : await SmartCleanupService.DeleteFilesSafelyAsync(
                    targets,
                    approvedRoots,
                    request.Token);
            if (!request.IsCurrent)
            {
                return;
            }

            var deletedSet = new HashSet<string>(result.DeletedPaths, StringComparer.OrdinalIgnoreCase);
            _orphanedSubtitles = _orphanedSubtitles.Where(s => !deletedSet.Contains(s.FilePath)).ToArray();
            _lastStorageSnapshot = null;
            RefreshSmartCleanupSection();

            var status = LocalizationService.Format(
                allSupportRecycleBin ? "OrphanedSubtitlesRecycled" : "OrphanedSubtitlesDeleted",
                result.DeletedCount);
            if (result.Errors.Count > 0)
            {
                status += " " + LocalizationService.Format("CleanupErrorsFormat", result.Errors.Count);
            }

            ShowScanStatus(
                result.Errors.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success,
                status);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (request.IsCurrent)
            {
                ShowScanStatus(InfoBarSeverity.Error, error.Message);
            }
        }
    }

    private async void CleanupOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string filePath } || string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        var request = _actionRequests.Begin();
        try
        {
            await AppServices.MediaFileActions.OpenContainingFolderAsync(filePath, request.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (request.IsCurrent)
            {
                ShowScanStatus(InfoBarSeverity.Error, error.Message);
            }
        }
    }

    private void DuplicateOpenDetails_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: DuplicateGroupRow row } || row.PrimaryItemId is not int itemId || itemId <= 0)
        {
            return;
        }

        if (row.IsShow)
        {
            ShowReviewRequested?.Invoke(this, itemId);
        }
        else
        {
            MovieReviewRequested?.Invoke(this, itemId);
        }
    }

    private void MissingEpisodeGapOpenDetails_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: int showId } || showId <= 0)
        {
            return;
        }

        ShowReviewRequested?.Invoke(this, showId);
    }

    private bool IsPathOnOfflineRoot(string? path)
    {
        if (_offlineRoots.Count == 0)
        {
            return false;
        }

        var root = ExtractStorageRoot(path);
        return !string.IsNullOrEmpty(root) && _offlineRoots.Contains(root);
    }

    private static HashSet<string> ProbeOfflineRoots(IEnumerable<string?> paths)
    {
        var candidateRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            var root = ExtractStorageRoot(path);
            if (!string.IsNullOrEmpty(root))
            {
                candidateRoots.Add(root);
            }
        }

        var offline = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in candidateRoots)
        {
            if (!IsStorageRootReachable(root))
            {
                offline.Add(root);
            }
        }

        return offline;
    }

    private static string? ExtractStorageRoot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            var root = Path.GetPathRoot(path.Trim());
            return string.IsNullOrWhiteSpace(root) ? null : root;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static bool IsStorageRootReachable(string root)
    {
        try
        {
            return Directory.Exists(root);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string FormatParentDirectory(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return string.Empty;
        }

        var parent = Path.GetDirectoryName(filePath);
        return string.IsNullOrWhiteSpace(parent) ? filePath : parent;
    }
}

public sealed record MissingEpisodeGapRow(
    int ShowId,
    string Title,
    string MissingLabel,
    string OpenDetailsLabel);

public sealed record OrphanedSubtitleRow(
    string FileName,
    string FilePath,
    string ParentDirectory,
    string OpenFolderLabel);

public sealed record DuplicateFileRow(
    int? MediaFileId,
    string FileName,
    string FilePath,
    string ParentDirectory,
    long FileSizeBytes,
    string MetadataSummary,
    bool IsRecommendedToKeep,
    string KeepLabel,
    Visibility KeepLabelVisibility,
    string OpenFolderLabel,
    string DeleteActionLabel,
    Visibility ActionsVisibility);

public sealed record DuplicateGroupRow(
    DuplicateGroupKind Kind,
    int? PrimaryItemId,
    bool IsShow,
    string Title,
    string SummaryText,
    string OpenDetailsLabel,
    Visibility OpenDetailsVisibility,
    DuplicateFileRow[] Files);
