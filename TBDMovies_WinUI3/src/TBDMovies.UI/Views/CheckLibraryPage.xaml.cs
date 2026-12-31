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
    private readonly PostHandoffRequestLifetime _relinkRequests = new();
    private readonly PostHandoffRequestLifetime _actionRequests = new();
    private readonly PostHandoffRequestLifetime _cleanupRequests = new();
    private bool _hasCleanupScan;
    private bool _isScanningCleanup;
    private bool _isRemappingRoot;
    // A confirmed cleanup delete in flight. All cleanup scans/deletes share _cleanupRequests,
    // whose Begin() cancels the previous request, so without this flag starting a scan or a
    // second delete mid-delete cancelled the delete token halfway: partial deletion and, for
    // duplicates, no catalog prune for files already gone.
    private bool _isDeletingCleanup;
    private long _cleanupScanGeneration;
    private bool _hasDeepDuplicateScan;
    private bool _isScanningDeepDuplicates;
    private long _deepDuplicateScanGeneration;
    private IReadOnlyList<OrphanedSubtitleInfo> _orphanedSubtitles = Array.Empty<OrphanedSubtitleInfo>();
    private IReadOnlyList<MediaFileStorageRow> _storageRows = Array.Empty<MediaFileStorageRow>();
    private IReadOnlyList<DuplicateGroup> _libraryDuplicates = Array.Empty<DuplicateGroup>();
    private IReadOnlyList<DuplicateGroup> _exactDuplicates = Array.Empty<DuplicateGroup>();
    private IReadOnlyList<DuplicateGroup> _mergedDuplicates = Array.Empty<DuplicateGroup>();
    private IReadOnlyList<SeasonEpisodeGap> _missingEpisodeGaps = Array.Empty<SeasonEpisodeGap>();
    private LibrarySnapshotToken? _lastStorageSnapshot;
    // Library state the cleanup scan results were computed against. If the library changes
    // after a scan (import, delete, relink elsewhere), the orphan/duplicate lists can name
    // files that are no longer orphans/duplicates, so they are discarded and a rescan is
    // required before anything is deleted from them.
    private LibrarySnapshotToken? _cleanupScanSnapshot;
    private LibrarySnapshotToken? _deepScanSnapshot;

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
            // Discard stale scan results first: invalidating after the reload
            // wiped the just-reloaded catalog duplicates along with them.
            DiscardStaleCleanupScan();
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
        _cleanupScanGeneration++;
        _deepDuplicateScanGeneration++;
        _cancellation?.Cancel();
        _relinkRequests.Cancel();
        _actionRequests.Cancel();
        _cleanupRequests.Cancel();
        var wasScanningCleanup = _isScanningCleanup || _isScanningDeepDuplicates;
        _isScanningCleanup = false;
        _isScanningDeepDuplicates = false;
        if (_state == LibraryCheckState.Checking) _state = LibraryCheckState.Cancelled;
        CheckProgressBar.IsIndeterminate = false;
        SmartCleanupProgressBar.Visibility = Visibility.Collapsed;
        if (wasScanningCleanup)
        {
            RefreshSmartCleanupSection();
        }
    }

    // Only the Catalog revision matters here: Personal/Playback bumps (ratings,
    // watch progress, Trakt sync) do not change which files are orphans or
    // duplicates, and comparing the whole token discarded finished scans
    // whenever a background sync landed.
    private bool CleanupScanIsStale(bool deep)
    {
        var snapshot = deep ? _deepScanSnapshot : _cleanupScanSnapshot;
        var hasScan = deep ? _hasDeepDuplicateScan : _hasCleanupScan;
        return hasScan && snapshot.HasValue
            && snapshot.Value.Catalog != AppServices.LibrarySnapshot.Catalog;
    }

    /// <summary>Clears one scan kind's results without touching the other kind.</summary>
    private void DiscardCleanupScanKind(bool deep)
    {
        if (deep)
        {
            _hasDeepDuplicateScan = false;
            _deepScanSnapshot = null;
            _exactDuplicates = Array.Empty<DuplicateGroup>();
        }
        else
        {
            _hasCleanupScan = false;
            _cleanupScanSnapshot = null;
            _orphanedSubtitles = Array.Empty<OrphanedSubtitleInfo>();
        }
    }

    /// <summary>
    /// Discards whichever scan's results no longer match the catalog (per kind, so a
    /// fresh deep scan survives a stale cleanup scan and vice versa), reloads the
    /// catalog duplicates fresh, and returns true when a checked kind was discarded.
    /// A delete handler is only blocked by staleness of the kind it acts on: the
    /// orphan delete passes <paramref name="checkDeep"/> false so a stale deep scan
    /// (discarded here, but not blocking) cannot silently eat its first click
    /// (slice C CheckLibrary M2). <paramref name="notify"/> surfaces the discard
    /// at click/claim time instead of silently doing nothing after the user
    /// confirmed a destructive dialog (M1).
    /// </summary>
    private bool DiscardStaleCleanupScan(
        bool notify = false,
        bool checkCleanup = true,
        bool checkDeep = true)
    {
        if (_isDeletingCleanup)
        {
            return false;
        }

        var discardedChecked = false;
        var discardedAny = false;
        if (CleanupScanIsStale(deep: false))
        {
            DiscardCleanupScanKind(deep: false);
            discardedAny = true;
            discardedChecked |= checkCleanup;
        }

        if (CleanupScanIsStale(deep: true))
        {
            DiscardCleanupScanKind(deep: true);
            discardedAny = true;
            discardedChecked |= checkDeep;
        }

        if (!discardedAny)
        {
            return false;
        }

        ReloadStorageAnalysisFromCatalog();
        RefreshSmartCleanupSection();
        if (notify && discardedChecked)
        {
            ShowScanStatus(InfoBarSeverity.Warning,
                LocalizationService.FlowDirection == FlowDirection.RightToLeft
                    ? "اتغيّرت المكتبة من آخر فحص، فاتلغت النتيجة القديمة. اعمل فحص تاني قبل الحذف."
                    : "The library changed since the last scan, so the stale results were discarded. Scan again before deleting.");
        }
        return discardedChecked;
    }

    /// <summary>
    /// Catalog revision captured when a cleanup delete claimed its slot, used
    /// to attribute the revision delta after the delete (see
    /// <see cref="PruneDeletedAndRebaselineAsync"/>).
    /// </summary>
    private long? _catalogRevisionAtDeleteClaim;

    /// <summary>
    /// Prunes deleted duplicate files from the catalog and re-baselines the
    /// scan snapshots ONLY when the whole catalog-revision delta since the
    /// delete claimed its slot is attributable to this prune. The prune
    /// bumps Catalog exactly once when it removes rows and not at all
    /// otherwise, so any other delta means something else changed the
    /// catalog during the delete window (an import registering an "orphan"
    /// subtitle as a sidecar, a relink, another scan): re-baselining then
    /// would stamp stale orphan/duplicate lists fresh and make a
    /// now-registered file deletable as an orphan (audit 2026-12-28
    /// CheckLibrary H1). In that case both scans are discarded instead and
    /// a rescan is required. Returns the pruned row count (-1 when the
    /// prune threw) so the caller can surface a deleted-vs-pruned mismatch
    /// instead of reporting plain success (M4).
    /// </summary>
    private async Task<int> PruneDeletedAndRebaselineAsync(IReadOnlyList<string> deletedPaths)
    {
        var claimRevision = _catalogRevisionAtDeleteClaim;
        _catalogRevisionAtDeleteClaim = null;
        var revisionBeforePrune = AppServices.LibrarySnapshot.Catalog;
        var removed = 0;
        var pruneFailed = false;
        if (deletedPaths.Count > 0)
        {
            try
            {
                removed = await Task.Run(
                    () => AppServices.RemoveDeletedMediaFilesFromCatalog(deletedPaths),
                    CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                pruneFailed = true;
                removed = -1;
                System.Diagnostics.Trace.WriteLine(
                    $"[CheckLibraryPage.Prune] {ex.GetType().Name}: {ex.Message.Replace('\r', ' ').Replace('\n', ' ')}");
            }
        }

        // Stamp with this exact snapshot (review 2026-12-28 R1): re-reading
        // LibrarySnapshot after the attribution check let a catalog bump
        // landing between the two reads stamp stale orphan/duplicate lists
        // fresh — the H1 false-accept in a narrow window. A bump after this
        // read instead makes the scans stale, which is the safe direction.
        var snapshotAfterPrune = AppServices.LibrarySnapshot;
        var revisionAfterPrune = snapshotAfterPrune.Catalog;
        var expectedOwnDelta = removed > 0 ? 1 : 0;
        var attributable = !pruneFailed
            && claimRevision.HasValue
            && revisionBeforePrune == claimRevision.Value
            && revisionAfterPrune - revisionBeforePrune == expectedOwnDelta;
        if (attributable)
        {
            if (_hasCleanupScan)
            {
                _cleanupScanSnapshot = snapshotAfterPrune;
            }

            if (_hasDeepDuplicateScan)
            {
                _deepScanSnapshot = snapshotAfterPrune;
            }
        }
        else if (_hasCleanupScan || _hasDeepDuplicateScan)
        {
            // Unattributed catalog change during the delete: the scan lists
            // may name files that are no longer orphans/duplicates. Discard
            // them rather than stamping them fresh.
            DiscardCleanupScanKind(deep: false);
            DiscardCleanupScanKind(deep: true);
        }

        return removed;
    }

    /// <summary>
    /// Claims the single cleanup-delete slot after the confirm dialog. Two handlers can both
    /// pass the entry guard and await dialogs; only the first to confirm may delete, and the
    /// scan results are re-checked for staleness at claim time, not just at click time.
    /// </summary>
    private bool TryClaimCleanupDelete(
        bool requireFreshScan,
        bool checkCleanup = true,
        bool checkDeep = true)
    {
        if (_isDeletingCleanup || _isScanningCleanup || _isScanningDeepDuplicates)
        {
            return false;
        }

        if (requireFreshScan
            && DiscardStaleCleanupScan(notify: true, checkCleanup, checkDeep))
        {
            return false;
        }

        _isDeletingCleanup = true;
        _catalogRevisionAtDeleteClaim = AppServices.LibrarySnapshot.Catalog;
        return true;
    }

    /// <summary>
    /// Appends the cleanup error count and the first error's reason to a
    /// status line. Count-only reporting left the user unable to tell
    /// keep-protection from an offline root or a permission failure — the
    /// distinction that decides whether to rescan or reconnect (M11).
    /// </summary>
    private static string AppendCleanupErrors(string status, IReadOnlyList<string> errors)
    {
        if (errors.Count == 0)
        {
            return status;
        }

        var first = errors[0].Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (first.Length > 160)
        {
            first = first[..160] + "…";
        }
        return status + " " + LocalizationService.Format("CleanupErrorsFormat", errors.Count)
            + " " + first;
    }

    public void ApplyLocalization()
    {
        FlowDirection = LocalizationService.FlowDirection;
        PageTitleText.Text = LocalizationService.Text("CheckLibrary");
        DescriptionText.Text = LocalizationService.Text("CheckDescription");
        OperationsLogButton.Content = LocalizationService.Text("OperationsLogHeaderAction");
        CheckTabHealthItem.Text = LocalizationService.Text("CheckTabHealth");
        CheckTabMissingEpisodesItem.Text = LocalizationService.Text("CheckTabMissingEpisodes");
        CheckTabSmartCleanupItem.Text = LocalizationService.Text("CheckTabSmartCleanup");
        CancelCheckButton.Content = LocalizationService.Text("Cancel");
        PassedLabelText.Text = LocalizationService.Text("Passed");
        AttentionLabelText.Text = LocalizationService.Text("NeedsAttention");
        TotalLabelText.Text = LocalizationService.Text("Items");
        IssuesHeadingText.Text = LocalizationService.Text("IssuesHeading");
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
        var backToTopLabel = LocalizationService.Text("BackToTop");
        ToolTipService.SetToolTip(ScrollToTopButton, backToTopLabel);
        ScrollToTopButton.SetValue(Microsoft.UI.Xaml.Automation.AutomationProperties.NameProperty, backToTopLabel);
        Refresh();
    }

    private void Root_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        var target = Root.VerticalOffset > 320.0 ? Visibility.Visible : Visibility.Collapsed;
        if (ScrollToTopButton.Visibility != target)
        {
            ScrollToTopButton.Visibility = target;
        }
    }

    private void ScrollToTopButton_Click(object sender, RoutedEventArgs e)
    {
        Root.ChangeView(horizontalOffset: null, verticalOffset: 0.0, zoomFactor: null, disableAnimation: false);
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

    private int _activeCheckTabIndex;

    private void UpdateSectionTabVisibility(string activeTag)
    {
        var newIndex = activeTag switch
        {
            "missing" => 1,
            "cleanup" => 2,
            _ => 0,
        };
        var direction = newIndex >= _activeCheckTabIndex ? 1 : -1;
        if (LocalizationService.FlowDirection == FlowDirection.RightToLeft) direction = -direction;
        var tabChanged = newIndex != _activeCheckTabIndex;
        _activeCheckTabIndex = newIndex;

        HealthCheckTabPanel.Visibility = activeTag == "health" ? Visibility.Visible : Visibility.Collapsed;
        MissingEpisodesTabPanel.Visibility = activeTag == "missing" ? Visibility.Visible : Visibility.Collapsed;
        SmartCleanupTabPanel.Visibility = activeTag == "cleanup" ? Visibility.Visible : Visibility.Collapsed;

        if (tabChanged)
        {
            UIElement activePanel = activeTag switch
            {
                "missing" => MissingEpisodesTabPanel,
                "cleanup" => SmartCleanupTabPanel,
                _ => HealthCheckTabPanel,
            };
            TBDMovies.UI.Helpers.MotionHelper.AnimateTabSlide(activePanel, direction);
        }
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
        RunCheckButton.Visibility = isChecking ? Visibility.Collapsed : Visibility.Visible;
        CancelCheckButton.Visibility = isChecking ? Visibility.Visible : Visibility.Collapsed;
        CancelCheckButton.IsEnabled = isChecking && _cancellation is { IsCancellationRequested: false };
        CheckProgressPanel.Visibility = isChecking ? Visibility.Visible : Visibility.Collapsed;

        RefreshMissingEpisodeGapsSection();
        RefreshSmartCleanupSection();

        var hasResult = _state == LibraryCheckState.Complete && _result is not null;
        CheckSummaryPanel.Visibility = hasResult ? Visibility.Visible : Visibility.Collapsed;
        CrashTempInfo.IsOpen = hasResult && _staleTemps.Count > 0;
        CrashTempInfo.Title = LocalizationService.Text("CrashTempTitle");
        CrashTempInfo.Message = LocalizationService.Format("CrashTempHelp", _staleTemps.Count);
        CrashTempPaths.Text = string.Join(Environment.NewLine, _staleTemps.Select(file => file.FilePath));
        DeleteTempFilesButton.IsEnabled = _staleTemps.Count > 0 && !_isDeletingCleanup;

        if (!hasResult)
        {
            OfflineDrivesInfo.IsOpen = false;
            OfflineDriveRootsRepeater.ItemsSource = Array.Empty<OfflineDriveRootRow>();
            OfflineDriveRootsRepeater.Visibility = Visibility.Collapsed;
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
        var relocateLabel = LocalizationService.Text("RelocateOfflineRootAction");
        var offlineRootRows = _offlineRoots
            .OrderBy(r => r, StringComparer.OrdinalIgnoreCase)
            .Select(root => new OfflineDriveRootRow(root, relocateLabel, !_isRemappingRoot))
            .ToArray();
        OfflineDriveRootsRepeater.ItemsSource = offlineRootRows;
        OfflineDriveRootsRepeater.Visibility = offlineRootRows.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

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

    private bool _isFixingMatch;

    private async void FixIssueMatch_Click(object sender, RoutedEventArgs e)
    {
        // One fix-match at a time, routed through the action request
        // lifetime Deactivate cancels: previously two clicks queued two
        // dialogs applying sequentially, and navigating away mid-match
        // still applied and announced from the hidden page (M6).
        if (_isFixingMatch
            || sender is not Button { Tag: LibraryIssueDisplayRecord { MovieId: int movieId } record }
            || !AppServices.IsAvailable)
        {
            return;
        }

        _isFixingMatch = true;
        var request = _actionRequests.Begin();
        try
        {
            var candidate = await MatchMediaDialog.ShowForMovieAsync(this, record.Item, initialYear: null);
            if (candidate is null || !request.IsCurrent)
            {
                return;
            }

            await AppServices.MediaFolderScanner.FixMatchAsync(movieId, candidate, reviewMatch: false, CancellationToken.None);
            _resolvedIssueMovieIds.Add(movieId);
            MediaRegistered?.Invoke(this, EventArgs.Empty);
            if (request.IsCurrent)
            {
                Refresh();
                ShowScanStatus(InfoBarSeverity.Success, LocalizationService.Text("FixMatchUpdated"));
            }
        }
        catch (Exception error)
        {
            if (request.IsCurrent)
            {
                await ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
            }
        }
        finally
        {
            _isFixingMatch = false;
        }
    }

    private void ShowScanStatus(InfoBarSeverity severity, string message)
    {
        AppToastService.Show(message, severity);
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
        RemapResultInfo.IsOpen = false;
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
                LocalizationService.Text("RelinkSuccess"));
        }
        catch (OperationCanceledException) { }
        catch (RelinkValidationException ex)
        {
            if (request.IsCurrent)
            {
                await ShowMessageAsync(
                    LocalizationService.Text("Failed"),
                    FormatRelinkValidationError(ex));
            }
        }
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

    private static string FormatRelinkValidationError(RelinkValidationException ex) => ex.Kind switch
    {
        RelinkFailureKind.AlreadyLinked when !string.IsNullOrWhiteSpace(ex.OwningTitle) =>
            LocalizationService.Format("RelinkAlreadyLinkedFormat", ex.OwningTitle),
        RelinkFailureKind.SizeMismatch when ex.ExpectedSize is long expected && ex.ActualSize is long actual =>
            LocalizationService.Format(
                "RelinkSizeMismatchFormat",
                LocalizationService.Digits(StorageAnalysisService.FormatBytes(expected)),
                LocalizationService.Digits(StorageAnalysisService.FormatBytes(actual))),
        RelinkFailureKind.FileInaccessible =>
            LocalizationService.Text("RelinkInaccessibleHelp"),
        _ => LocalizationService.Text("RelinkFailedHelp"),
    };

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
                    LocalizationService.Text("BatchRelinkNoMatches"));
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

            // Partial/total failure must not read as success (M3).
            if (result.FailedCount > 0)
            {
                ShowScanStatus(
                    InfoBarSeverity.Warning,
                    LocalizationService.Format("BatchRelinkSuccess", result.RelinkedCount)
                    + " " + (LocalizationService.FlowDirection == FlowDirection.RightToLeft
                        ? $"وفشل ربط {result.FailedCount} ملف."
                        : $"{result.FailedCount} file(s) could not be relinked."));
            }
            else
            {
                ShowScanStatus(
                    InfoBarSeverity.Success,
                    LocalizationService.Format("BatchRelinkSuccess", result.RelinkedCount));
            }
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

    private async void RelocateOfflineRootButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string oldRoot }
            || string.IsNullOrWhiteSpace(oldRoot)
            || !AppServices.IsAvailable
            || _isRemappingRoot)
        {
            return;
        }

        var request = _relinkRequests.Begin();
        _isRemappingRoot = true;
        Refresh();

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

            var newRoot = folder.Path;
            var uowFactory = new TBDMovies.Infrastructure.Persistence.Repositories.CatalogUnitOfWorkFactory(
                AppServices.LibraryConnectionString(),
                tracker: AppServices.RevisionTracker);

            var preview = await Task.Run(
                () => OfflineRootRemapService.PreviewRemap(oldRoot, newRoot, uowFactory),
                request.Token);

            if (!request.IsCurrent)
            {
                return;
            }

            if (preview.MatchedItems.Count == 0)
            {
                RemapResultInfo.Severity = InfoBarSeverity.Informational;
                RemapResultInfo.Title = LocalizationService.Text("RelocateOfflineRootTitle");
                RemapResultInfo.Message = LocalizationService.Format(
                    "RelocateOfflineRootNoMatchesFormat",
                    preview.OldRoot,
                    preview.NewRoot,
                    preview.TotalUnderOldRoot,
                    preview.UnmatchedCount,
                    preview.ConflictCount);
                RemapResultInfo.IsOpen = true;
                return;
            }

            var contentPanel = new StackPanel { Spacing = 12 };
            contentPanel.Children.Add(new TextBlock
            {
                Text = LocalizationService.Format(
                    "RelocateOfflineRootConfirmSummaryFormat",
                    preview.MatchedItems.Count,
                    preview.OldRoot,
                    preview.NewRoot,
                    preview.UnmatchedCount,
                    preview.ConflictCount),
                TextWrapping = TextWrapping.Wrap,
            });

            if (preview.SamplePairs.Count > 0)
            {
                contentPanel.Children.Add(new TextBlock
                {
                    Text = LocalizationService.Text("RelocateOfflineRootSamplesHeading"),
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                });

                var sampleLines = preview.SamplePairs
                    .Select(pair => $"{pair.OldPath} → {pair.NewPath}")
                    .ToArray();
                contentPanel.Children.Add(new TextBlock
                {
                    Text = string.Join(Environment.NewLine, sampleLines),
                    FlowDirection = FlowDirection.LeftToRight,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true,
                    Opacity = 0.82,
                });
            }

            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                RequestedTheme = ThemeService.ElementTheme,
                FlowDirection = LocalizationService.FlowDirection,
                Title = LocalizationService.Text("RelocateOfflineRootTitle"),
                Content = contentPanel,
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
                () => OfflineRootRemapService.ExecuteRemap(preview, uowFactory, AppServices.SettingsStore),
                CancellationToken.None);

            if (!request.IsCurrent)
            {
                return;
            }

            if (result.UpdatedFolderConfigCount > 0)
            {
                AppServices.RefreshInboundWatcher();
            }

            var remappedSet = result.RemappedMediaFileIds.ToHashSet();
            _missing = _missing.Where(file => !remappedSet.Contains(file.Id)).ToList();
            foreach (var id in result.RemappedMediaFileIds)
            {
                _missingEpisodeFiles.Remove(id);
            }
            _missingEpisodeContexts = _missingEpisodeContexts
                .Where(kv => !remappedSet.Contains(kv.Key))
                .ToDictionary(kv => kv.Key, kv => kv.Value);

            var configuredFolderPaths = AppSettingsStore.ConfiguredMediaFolderEntries
                .Select(entry => entry.Path)
                .ToArray();
            var remainingMissingPaths = _missing.Select(file => file.CurrentPath).ToArray();
            var (updatedOfflineRoots, libraryDuplicates, storageRows) = await Task.Run(() =>
            {
                var offline = ProbeOfflineRoots(remainingMissingPaths.Concat(configuredFolderPaths));
                var (_, dups, rows) = AppServices.GetStorageAnalysisSnapshot();
                return (offline, dups, rows);
            }, CancellationToken.None);

            if (!request.IsCurrent)
            {
                return;
            }

            _offlineRoots = updatedOfflineRoots;
            _storageRows = storageRows;
            _libraryDuplicates = libraryDuplicates;
            RebuildMergedDuplicates();
            _lastStorageSnapshot = null;

            // D6: a non-empty Warning means the catalog remap committed but
            // part of the folder-config update was skipped/failed — surface
            // partial success, never unconditional Success.
            var remapWarning = string.IsNullOrWhiteSpace(result.Warning) ? null : result.Warning;
            RemapResultInfo.Severity = remapWarning is null
                ? InfoBarSeverity.Success
                : InfoBarSeverity.Warning;
            RemapResultInfo.Title = LocalizationService.Text("RelocateOfflineRootSuccessTitle");
            var remapMessage = result.UpdatedFolderConfigCount > 0
                ? LocalizationService.Format(
                    "RelocateOfflineRootSuccessWithFoldersFormat",
                    result.RemappedCount,
                    result.UpdatedFolderConfigCount)
                : LocalizationService.Format("RelocateOfflineRootSuccessFormat", result.RemappedCount);
            RemapResultInfo.Message = remapWarning is null
                ? remapMessage
                : remapMessage + "\n" + remapWarning;
            RemapResultInfo.IsOpen = true;

            MediaRegistered?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            TBDMovies.Application.Diagnostics.SecurityDiagnostics.Record(
                "CheckLibraryPage.RelocateOfflineRoot", error, AppServices.DataFolder);
            if (request.IsCurrent)
            {
                RemapResultInfo.Severity = InfoBarSeverity.Error;
                RemapResultInfo.Title = LocalizationService.Text("Failed");
                RemapResultInfo.Message = LocalizationService.Text("RelinkFailedHelp");
                RemapResultInfo.IsOpen = true;
            }
        }
        finally
        {
            _isRemappingRoot = false;
            Refresh();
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

    // Cleanup deletes go through DeleteCandidatesSafelyAsync with the identity the
    // scan recorded, so a file replaced between scan and delete (same path,
    // different content) is refused instead of deleted. Bare-path
    // DeleteFilesSafelyAsync would skip that check entirely.
    private static SmartCleanupService.CleanupCandidate OrphanCleanupCandidate(OrphanedSubtitleInfo subtitle) =>
        new(
            subtitle.FilePath,
            // Scan stat failure records SizeBytes=0 with no mtime; mapping that
            // sentinel to a real size would refuse every non-empty file whose
            // stat failed. A genuinely empty subtitle has an mtime and keeps 0.
            subtitle.SizeBytes == 0 && subtitle.LastWriteTimeUtc is null ? null : subtitle.SizeBytes,
            subtitle.LastWriteTimeUtc);

    private static SmartCleanupService.CleanupCandidate TempCleanupCandidate(
        Domain.Core.Operations.StaleTempFileInfo temp) =>
        new(temp.FilePath, temp.SizeBytes, temp.LastModifiedUtc.UtcDateTime);

    private static SmartCleanupService.CleanupCandidate DuplicateCleanupCandidate(DuplicateFileCandidate file) =>
        // Duplicates carry no scan mtime, so size is the identity. A non-positive
        // catalog size means "unknown", not a real empty media file.
        new(file.FilePath, file.FileSizeBytes > 0 ? file.FileSizeBytes : null);

    private static SmartCleanupService.CleanupCandidate DuplicateCleanupCandidate(DuplicateFileRow row) =>
        new(row.FilePath, row.FileSizeBytes > 0 ? row.FileSizeBytes : null);

    /// <summary>
    /// Revalidates duplicate extras at delete time: an extra is only deletable
    /// while every group containing it still has a recommended-keep file on
    /// disk AND that keep is still the scanned copy (size matches the
    /// recorded <see cref="DuplicateFileCandidate.FileSizeBytes"/>; a
    /// truncated/replaced keep must not let the last intact extras be
    /// deleted — audit 2026-12-28 CheckLibrary H2). An extra that is itself
    /// the recommended keep of another (merged) group is never deleted by
    /// the single-row path (D-A4), and an extra with no recorded size has no
    /// identity to check, so it is refused instead of deleting whatever now
    /// sits at its path. Runs off the UI thread (File.Exists on a dead share
    /// can block). Group membership is indexed once by normalized path
    /// instead of rescanning every group per extra (D-A7).
    /// </summary>
    private static (SmartCleanupService.CleanupCandidate[] Candidates, string[] SkippedErrors)
        KeepOnlyExtrasWithSurvivingKeep(
            IReadOnlyList<DuplicateGroup> groups,
            IReadOnlyList<SmartCleanupService.CleanupCandidate> extras)
    {
        // normalized path -> (containing group indices, is keep in any group)
        var membership = new Dictionary<string, (List<int> Groups, bool IsKeep)>(
            StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < groups.Count; i++)
        {
            foreach (var file in groups[i].Files)
            {
                var key = NormalizePathForCompare(file.FilePath);
                if (key.Length == 0)
                {
                    continue;
                }
                if (!membership.TryGetValue(key, out var entry))
                {
                    entry = (new List<int>(), false);
                    membership[key] = entry;
                }
                if (!entry.Groups.Contains(i))
                {
                    entry.Groups.Add(i);
                }
                if (file.IsRecommendedToKeep && !entry.IsKeep)
                {
                    membership[key] = (entry.Groups, true);
                }
            }
        }

        var keepSurvives = new bool?[groups.Count];
        bool GroupKeepSurvives(int index)
        {
            if (keepSurvives[index] is { } cached)
            {
                return cached;
            }

            var survives = groups[index].Files.Any(file =>
                file.IsRecommendedToKeep
                && file.IsPresent
                && !string.IsNullOrWhiteSpace(file.FilePath)
                && KeepFileMatchesScan(file));
            keepSurvives[index] = survives;
            return survives;
        }

        var candidates = new List<SmartCleanupService.CleanupCandidate>();
        var skippedErrors = new List<string>();
        foreach (var extra in extras)
        {
            var key = NormalizePathForCompare(extra.Path);
            if (!membership.TryGetValue(key, out var entry) || entry.Groups.Count == 0)
            {
                skippedErrors.Add(
                    $"Keep file no longer exists, duplicate not deleted: {extra.Path}");
                continue;
            }

            if (entry.IsKeep)
            {
                skippedErrors.Add(
                    $"File is the recommended keep of another duplicate group, not deleted: {extra.Path}");
                continue;
            }

            if (extra.SizeBytes is null)
            {
                skippedErrors.Add(
                    $"Duplicate size was not recorded at scan time, identity cannot be verified, not deleted: {extra.Path}");
                continue;
            }

            if (entry.Groups.Any(groupIndex => !GroupKeepSurvives(groupIndex)))
            {
                skippedErrors.Add(
                    $"Keep file no longer exists or no longer matches the scan, duplicate not deleted: {extra.Path}");
                continue;
            }

            candidates.Add(extra);
        }

        return (candidates.ToArray(), skippedErrors.ToArray());
    }

    /// <summary>
    /// The keep copy still is the scanned copy: it exists and its current
    /// length equals the size recorded at scan time. A non-positive recorded
    /// size means the scan never knew the keep's identity, so survival
    /// cannot be proven and the extras stay.
    /// </summary>
    private static bool KeepFileMatchesScan(DuplicateFileCandidate keep)
    {
        if (keep.FileSizeBytes <= 0)
        {
            return false;
        }

        try
        {
            var info = new FileInfo(keep.FilePath);
            return info.Exists && info.Length == keep.FileSizeBytes;
        }
        catch
        {
            // Unreachable/invalid keep path counts as not surviving: skip the
            // extras rather than risk deleting the last copy.
            return false;
        }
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
        var isBusy = _isScanningCleanup || _isScanningDeepDuplicates || _isDeletingCleanup;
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
        if (_isDeletingCleanup || _isScanningCleanup || _isScanningDeepDuplicates || _staleTemps.Count == 0)
        {
            return;
        }

        var request = _cleanupRequests.Begin();
        var claimedDelete = false;
        try
        {
            var targets = _staleTemps.Select(t => t.FilePath).ToArray();
            var candidates = _staleTemps.Select(TempCleanupCandidate).ToArray();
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

            if (!TryClaimCleanupDelete(requireFreshScan: false))
            {
                return;
            }

            claimedDelete = true;
            DeleteTempFilesButton.IsEnabled = false;
            RefreshSmartCleanupSection();
            var stagingRoot = string.IsNullOrWhiteSpace(AppServices.DataFolder)
                ? null
                : Path.Combine(AppServices.DataFolder, "staging");
            var approvedRoots = await Task.Run(
                () => ApprovedRootsReader.ResolveApprovedRoots(
                    AppServices.SettingsStore,
                    dataFolder: stagingRoot,
                    verifyDirectoryExists: true),
                request.Token);

            Func<IReadOnlyList<string>, SmartCleanupDeleteResult>? batchDeleter =
                allSupportRecycleBin ? RecycleBinFileDeleter.RecycleFiles : null;
            var result = await SmartCleanupService.DeleteCandidatesSafelyAsync(
                candidates,
                approvedRoots,
                batchDeleter,
                CancellationToken.None);

            // In-memory pruning is page state, not UI: apply it even when
            // the user navigated away mid-delete, or already-deleted temps
            // are listed (and re-deletable) on return (M5).
            var deletedSet = new HashSet<string>(result.DeletedPaths, StringComparer.OrdinalIgnoreCase);
            _staleTemps = _staleTemps.Where(t => !deletedSet.Contains(t.FilePath)).ToArray();
            _lastStorageSnapshot = null;
            if (!request.IsCurrent)
            {
                return;
            }
            Refresh();

            var status = AppendCleanupErrors(
                LocalizationService.Format(
                    allSupportRecycleBin ? "TempFilesRecycled" : "TempFilesDeleted",
                    result.DeletedCount),
                result.Errors);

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
        finally
        {
            if (claimedDelete)
            {
                _isDeletingCleanup = false;
                Refresh();
            }
        }
    }

    private async void ScanCleanupButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isScanningCleanup || _isScanningDeepDuplicates || _isDeletingCleanup)
        {
            return;
        }

        var scanGeneration = ++_cleanupScanGeneration;
        var snapshotAtStart = AppServices.LibrarySnapshot;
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

            if (!request.IsCurrent || snapshotAtStart.Catalog != AppServices.LibrarySnapshot.Catalog)
            {
                // Library changed while scanning: results describe a library that no
                // longer exists, so they are discarded rather than shown as fresh.
                return;
            }

            _orphanedSubtitles = orphans;
            _storageRows = rows;
            _libraryDuplicates = libraryDuplicates;
            _hasCleanupScan = true;
            _cleanupScanSnapshot = snapshotAtStart;
            // A stale deep scan must not merge its exact groups into this
            // fresh result as if current (M2).
            if (CleanupScanIsStale(deep: true))
            {
                DiscardCleanupScanKind(deep: true);
            }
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
            if (scanGeneration == _cleanupScanGeneration)
            {
                _isScanningCleanup = false;
                RefreshSmartCleanupSection();
            }
        }
    }

    private async void DeepDuplicateScanButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isScanningCleanup || _isScanningDeepDuplicates || _isDeletingCleanup)
        {
            return;
        }

        var scanGeneration = ++_deepDuplicateScanGeneration;
        var snapshotAtStart = AppServices.LibrarySnapshot;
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

            if (!request.IsCurrent || snapshotAtStart.Catalog != AppServices.LibrarySnapshot.Catalog)
            {
                return;
            }

            _storageRows = rows;
            _libraryDuplicates = libraryDuplicates;
            _exactDuplicates = exactGroups;
            _hasDeepDuplicateScan = true;
            _deepScanSnapshot = snapshotAtStart;
            if (CleanupScanIsStale(deep: false))
            {
                DiscardCleanupScanKind(deep: false);
            }
            RebuildMergedDuplicates();

            var addedExactCount = _mergedDuplicates.Count(g => g.Kind == DuplicateGroupKind.ExactBinaryMatch);
            ShowScanStatus(
                addedExactCount > 0 ? InfoBarSeverity.Informational : InfoBarSeverity.Success,
                addedExactCount > 0
                    ? LocalizationService.Format("DeepExactScanCompleteFormat", addedExactCount)
                    : LocalizationService.Text("DeepExactScanNoneFound"));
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
            if (scanGeneration == _deepDuplicateScanGeneration)
            {
                _isScanningDeepDuplicates = false;
                RefreshSmartCleanupSection();
            }
        }
    }

    private async void CleanRecommendedDuplicatesButton_Click(object sender, RoutedEventArgs e)
    {
        if (DiscardStaleCleanupScan(notify: true))
        {
            return;
        }

        if (_isDeletingCleanup || _isScanningCleanup || _isScanningDeepDuplicates)
        {
            return;
        }

        var extras = CollectReclaimableDuplicateFiles();
        if (extras.Length == 0)
        {
            return;
        }

        var request = _cleanupRequests.Begin();
        var claimedDelete = false;
        try
        {
            // Run the keep-survival/identity filter BEFORE the confirm dialog
            // so its count/size describe what will actually be deleted, not
            // extras the delete step will definitely skip (M9). The delete
            // step revalidates again after the dialog.
            var groupsAtClick = _mergedDuplicates;
            var (surviving, skippedAtClick) = await Task.Run(
                () => KeepOnlyExtrasWithSurvivingKeep(
                    groupsAtClick,
                    extras.Select(DuplicateCleanupCandidate).ToArray()),
                CancellationToken.None);
            if (!request.IsCurrent)
            {
                return;
            }
            var survivingPaths = surviving
                .Select(c => NormalizePathForCompare(c.Path))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var deletableExtras = extras
                .Where(f => survivingPaths.Contains(NormalizePathForCompare(f.FilePath)))
                .ToArray();
            if (deletableExtras.Length == 0)
            {
                ShowScanStatus(InfoBarSeverity.Warning,
                    AppendCleanupErrors(
                        LocalizationService.Format("DuplicatesDeletedStatusFormat", 0),
                        skippedAtClick));
                return;
            }

            var targets = deletableExtras.Select(f => f.FilePath).ToArray();
            var totalBytes = deletableExtras.Sum(f => Math.Max(0L, f.FileSizeBytes));
            var formattedSize = StorageAnalysisService.FormatBytes(totalBytes);
            var allSupportRecycleBin = targets.All(RecycleBinFileDeleter.IsRecycleBinSupportedPath);
            var skippedNote = skippedAtClick.Length == 0
                ? string.Empty
                : "\n\n" + (LocalizationService.FlowDirection == FlowDirection.RightToLeft
                    ? $"هيتخطّى {skippedAtClick.Length} ملف لأن نسخة الحفظ بتاعته مش موجودة أو اتغيّرت."
                    : $"{skippedAtClick.Length} file(s) will be skipped because their keep copy is missing or changed.");

            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                RequestedTheme = ThemeService.ElementTheme,
                FlowDirection = LocalizationService.FlowDirection,
                Title = LocalizationService.Text("CleanDuplicatesTitle"),
                Content = (allSupportRecycleBin
                    ? LocalizationService.Format("CleanDuplicatesRecycleConfirmFormat", targets.Length, formattedSize)
                    : LocalizationService.Format("CleanDuplicatesPermanentConfirmFormat", targets.Length, formattedSize)
                      + "\n\n"
                      + LocalizationService.Text("DeleteNetworkPermanentNote"))
                    + skippedNote,
                PrimaryButtonText = LocalizationService.Text(allSupportRecycleBin ? "MoveToRecycleBin" : "Delete"),
                CloseButtonText = LocalizationService.Text("Cancel"),
                DefaultButton = ContentDialogButton.Close,
            };

            var dialogResult = await ContentDialogCoordinator.ShowAsync(dialog);
            if (dialogResult != ContentDialogResult.Primary || !request.IsCurrent)
            {
                return;
            }

            if (!TryClaimCleanupDelete(requireFreshScan: true))
            {
                return;
            }

            claimedDelete = true;
            CleanRecommendedDuplicatesButton.IsEnabled = false;
            RefreshSmartCleanupSection();
            var approvedRoots = await Task.Run(
                () => ApprovedRootsReader.ResolveApprovedRoots(
                    AppServices.SettingsStore,
                    dataFolder: null,
                    verifyDirectoryExists: true),
                request.Token);

            // Identity-checked candidates, minus extras whose group's keep copy
            // no longer exists on disk (revalidated now, off the UI thread).
            var groupsSnapshot = _mergedDuplicates;
            var (candidates, skippedErrors) = await Task.Run(
                () => KeepOnlyExtrasWithSurvivingKeep(
                    groupsSnapshot,
                    deletableExtras.Select(DuplicateCleanupCandidate).ToArray()),
                CancellationToken.None);
            Func<IReadOnlyList<string>, SmartCleanupDeleteResult>? batchDeleter =
                allSupportRecycleBin ? RecycleBinFileDeleter.RecycleFiles : null;
            var result = candidates.Length == 0
                ? new SmartCleanupDeleteResult(0, Array.Empty<string>(), Array.Empty<string>())
                : await SmartCleanupService.DeleteCandidatesSafelyAsync(
                    candidates,
                    approvedRoots,
                    batchDeleter,
                    CancellationToken.None);
            var errors = result.Errors.Concat(skippedErrors).ToList();

            // Prune + re-baseline with revision attribution (H1); a prune
            // that removed fewer rows than files deleted is surfaced, not
            // reported as plain success (M4). In-memory state is updated
            // even when the user navigated away mid-delete (M5).
            var pruned = await PruneDeletedAndRebaselineAsync(result.DeletedPaths);
            if (result.DeletedPaths.Count > 0 && pruned < result.DeletedPaths.Count)
            {
                errors.Add(pruned < 0
                    ? "Catalog prune failed after deleting files; run a library check to reconcile."
                    : $"Catalog still holds {result.DeletedPaths.Count - pruned} row(s) for deleted files; run a library check to reconcile.");
            }
            PruneDeletedFromExactDuplicates(result.DeletedPaths);
            _lastStorageSnapshot = null;
            ReloadStorageAnalysisFromCatalog();
            RefreshSmartCleanupSection();

            if (result.DeletedCount > 0)
            {
                MediaRegistered?.Invoke(this, EventArgs.Empty);
            }

            if (!request.IsCurrent)
            {
                return;
            }

            var status = AppendCleanupErrors(
                LocalizationService.Format(
                    allSupportRecycleBin ? "DuplicatesRecycledStatusFormat" : "DuplicatesDeletedStatusFormat",
                    result.DeletedCount),
                errors);

            ShowScanStatus(
                errors.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success,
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
        finally
        {
            if (claimedDelete)
            {
                _isDeletingCleanup = false;
                Refresh();
            }
        }
    }

    private async void RecycleSingleDuplicate_Click(object sender, RoutedEventArgs e)
    {
        if (DiscardStaleCleanupScan(notify: true)
            || _isDeletingCleanup || _isScanningCleanup || _isScanningDeepDuplicates || sender is not Button { Tag: DuplicateFileRow row } || string.IsNullOrWhiteSpace(row.FilePath))
        {
            return;
        }

        var request = _cleanupRequests.Begin();
        var claimedDelete = false;
        try
        {
            // Pre-check keep survival/identity so a definitely-skipped file
            // gets an explanation instead of a confirm dialog followed by a
            // silent skip (M9). Revalidated again at delete time.
            var groupsAtClick = _mergedDuplicates;
            var (_, skippedAtClick) = await Task.Run(
                () => KeepOnlyExtrasWithSurvivingKeep(
                    groupsAtClick,
                    new[] { DuplicateCleanupCandidate(row) }),
                CancellationToken.None);
            if (!request.IsCurrent)
            {
                return;
            }
            if (skippedAtClick.Length > 0)
            {
                ShowScanStatus(InfoBarSeverity.Warning,
                    AppendCleanupErrors(
                        LocalizationService.Format("DuplicatesDeletedStatusFormat", 0),
                        skippedAtClick));
                return;
            }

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

            if (!TryClaimCleanupDelete(requireFreshScan: true))
            {
                return;
            }

            claimedDelete = true;
            RefreshSmartCleanupSection();
            var approvedRoots = await Task.Run(
                () => ApprovedRootsReader.ResolveApprovedRoots(
                    AppServices.SettingsStore,
                    dataFolder: null,
                    verifyDirectoryExists: true),
                request.Token);

            // Same keep revalidation as the batch path: never delete what may
            // now be the last copy.
            var groupsSnapshot = _mergedDuplicates;
            var (candidates, skippedErrors) = await Task.Run(
                () => KeepOnlyExtrasWithSurvivingKeep(
                    groupsSnapshot,
                    new[] { DuplicateCleanupCandidate(row) }),
                CancellationToken.None);
            Func<IReadOnlyList<string>, SmartCleanupDeleteResult>? batchDeleter =
                supportsRecycleBin ? RecycleBinFileDeleter.RecycleFiles : null;
            var result = candidates.Length == 0
                ? new SmartCleanupDeleteResult(0, Array.Empty<string>(), Array.Empty<string>())
                : await SmartCleanupService.DeleteCandidatesSafelyAsync(
                    candidates,
                    approvedRoots,
                    batchDeleter,
                    CancellationToken.None);
            var errors = result.Errors.Concat(skippedErrors).ToList();

            var pruned = await PruneDeletedAndRebaselineAsync(result.DeletedPaths);
            if (result.DeletedPaths.Count > 0 && pruned < result.DeletedPaths.Count)
            {
                errors.Add(pruned < 0
                    ? "Catalog prune failed after deleting the file; run a library check to reconcile."
                    : "Catalog still holds a row for the deleted file; run a library check to reconcile.");
            }
            PruneDeletedFromExactDuplicates(result.DeletedPaths);
            _lastStorageSnapshot = null;
            ReloadStorageAnalysisFromCatalog();
            RefreshSmartCleanupSection();

            if (result.DeletedCount > 0)
            {
                MediaRegistered?.Invoke(this, EventArgs.Empty);
            }

            if (!request.IsCurrent)
            {
                return;
            }

            var status = AppendCleanupErrors(
                LocalizationService.Format(
                    supportsRecycleBin ? "DuplicatesRecycledStatusFormat" : "DuplicatesDeletedStatusFormat",
                    result.DeletedCount),
                errors);

            ShowScanStatus(
                errors.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success,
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
        finally
        {
            if (claimedDelete)
            {
                _isDeletingCleanup = false;
                Refresh();
            }
        }
    }

    private async void DeleteOrphanedSubtitlesButton_Click(object sender, RoutedEventArgs e)
    {
        // Only the cleanup (orphan) scan's staleness blocks this delete; a
        // stale deep scan is discarded but must not eat the first click (M2).
        if (DiscardStaleCleanupScan(notify: true, checkDeep: false)
            || _isDeletingCleanup || _isScanningCleanup || _isScanningDeepDuplicates || _orphanedSubtitles.Count == 0)
        {
            return;
        }

        var request = _cleanupRequests.Begin();
        var claimedDelete = false;
        try
        {
            // Orphans whose scan stat failed carry no size/mtime identity:
            // deleting them would delete whatever now sits at the path with
            // no identity check at all (H2). They are skipped and reported;
            // a rescan records their identity.
            var allCandidates = _orphanedSubtitles.Select(OrphanCleanupCandidate).ToArray();
            var candidates = allCandidates
                .Where(c => c.SizeBytes is not null || c.LastWriteTimeUtc is not null)
                .ToArray();
            var identitySkipped = allCandidates.Length - candidates.Length;
            if (candidates.Length == 0)
            {
                ShowScanStatus(InfoBarSeverity.Warning,
                    AppendCleanupErrors(
                        LocalizationService.Format("OrphanedSubtitlesDeleted", 0),
                        new[] { "Subtitle identity was not recorded at scan time; scan again before deleting." }));
                return;
            }

            var targets = candidates.Select(c => c.Path).ToArray();
            var allSupportRecycleBin = targets.All(RecycleBinFileDeleter.IsRecycleBinSupportedPath);
            var skippedNote = identitySkipped == 0
                ? string.Empty
                : "\n\n" + (LocalizationService.FlowDirection == FlowDirection.RightToLeft
                    ? $"هيتخطّى {identitySkipped} ملف لأن هويته ما اتسجلتش وقت الفحص."
                    : $"{identitySkipped} file(s) will be skipped because their identity was not recorded at scan time.");

            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                RequestedTheme = ThemeService.ElementTheme,
                FlowDirection = LocalizationService.FlowDirection,
                Title = LocalizationService.Text("DeleteOrphanedSubtitles"),
                Content = (allSupportRecycleBin
                    ? LocalizationService.Format("MoveOrphanedSubtitlesToRecycleBinConfirm", targets.Length)
                    : LocalizationService.Format("DeleteOrphanedSubtitlesConfirm", targets.Length)
                      + "\n\n"
                      + LocalizationService.Text("DeleteNetworkPermanentNote"))
                    + skippedNote,
                PrimaryButtonText = LocalizationService.Text(allSupportRecycleBin ? "MoveToRecycleBin" : "Delete"),
                CloseButtonText = LocalizationService.Text("Cancel"),
                DefaultButton = ContentDialogButton.Close,
            };

            var dialogResult = await ContentDialogCoordinator.ShowAsync(dialog);
            if (dialogResult != ContentDialogResult.Primary || !request.IsCurrent)
            {
                return;
            }

            if (!TryClaimCleanupDelete(requireFreshScan: true, checkDeep: false))
            {
                return;
            }

            claimedDelete = true;
            DeleteOrphanedSubtitlesButton.IsEnabled = false;
            RefreshSmartCleanupSection();
            var approvedRoots = await Task.Run(
                () => ApprovedRootsReader.ResolveApprovedRoots(
                    AppServices.SettingsStore,
                    dataFolder: null,
                    verifyDirectoryExists: true),
                request.Token);

            Func<IReadOnlyList<string>, SmartCleanupDeleteResult>? batchDeleter =
                allSupportRecycleBin ? RecycleBinFileDeleter.RecycleFiles : null;
            var result = await SmartCleanupService.DeleteCandidatesSafelyAsync(
                candidates,
                approvedRoots,
                batchDeleter,
                CancellationToken.None);
            var errors = result.Errors.ToList();
            if (identitySkipped > 0)
            {
                errors.Add($"{identitySkipped} orphaned subtitle(s) skipped: identity not recorded at scan time; scan again.");
            }

            // Prune in-memory state even when navigated away mid-delete (M5):
            // orphan deletion does not bump the catalog, so Activate would
            // otherwise keep listing already-deleted subtitles.
            var deletedSet = new HashSet<string>(
                result.DeletedPaths.Select(NormalizePathForCompare),
                StringComparer.OrdinalIgnoreCase);
            _orphanedSubtitles = _orphanedSubtitles
                .Where(s => !deletedSet.Contains(NormalizePathForCompare(s.FilePath)))
                .ToArray();
            _lastStorageSnapshot = null;
            if (!request.IsCurrent)
            {
                return;
            }
            RefreshSmartCleanupSection();

            var status = AppendCleanupErrors(
                LocalizationService.Format(
                    allSupportRecycleBin ? "OrphanedSubtitlesRecycled" : "OrphanedSubtitlesDeleted",
                    result.DeletedCount),
                errors);

            ShowScanStatus(
                errors.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success,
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
        finally
        {
            if (claimedDelete)
            {
                _isDeletingCleanup = false;
                Refresh();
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

public sealed record OfflineDriveRootRow(
    string RootPath,
    string ActionLabel,
    bool IsEnabled);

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
