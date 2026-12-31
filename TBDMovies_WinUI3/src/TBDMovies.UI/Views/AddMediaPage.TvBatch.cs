using TBDMovies.Application.Dto;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Media.Discovery;
using TBDMovies.UI.Models;
using TBDMovies.UI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TBDMovies.UI.Views;

public sealed partial class AddMediaPage
{
    private readonly Dictionary<string, TvReviewGroupHeader> _tvHeaders = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _importCancellation;
    private bool _isConfirming;
    private bool _confirmationCancelled;
    private long _presentationVersion;

    private void LocalOnlyBox_Changed(object sender, RoutedEventArgs e)
    {
        if (Root is null || _isScanning || _isAdding || _isReviewingMetadata || _isCorrectingTv || _rows.Count == 0) return;
        BeginMetadataReview();
    }

    private static Dictionary<string, (TvBatchFileCandidate? Candidate, string? Provenance)> AnalyzeDetected(
        IReadOnlyList<DiscoveredMedia> items, string? root)
    {
        var result = new Dictionary<string, (TvBatchFileCandidate?, string?)>(StringComparer.OrdinalIgnoreCase);
        if (items.Count == 0) return result;
        var service = new TvBatchAnalysisService();
        // Picked files can be on different drives. Analyze each picked parent independently.
        var batches = root is not null ? new[] { (Root: root, Items: items) }
            : items.GroupBy(i => Path.GetDirectoryName(i.Path)!, StringComparer.OrdinalIgnoreCase)
                .Select(g => (Root: TvBatchAnalysisService.TryExtractSeasonFolder(Path.GetFileName(g.Key), out _)
                    ? Path.GetDirectoryName(g.Key) ?? g.Key : g.Key, Items: (IReadOnlyList<DiscoveredMedia>)g.ToArray()));
        foreach (var batch in batches)
        {
            var analysis = service.Analyze(batch.Root, batch.Items);
            // Duplicate-path rows are reachable (discovery does not dedup); first entry per path
            // wins instead of ToDictionary throwing after the queue was already cleared.
            var provenance = analysis.Series.SelectMany(s => s.Files.Select(f => (f.OriginalItem.Path, s.PathProvenance)))
                .GroupBy(x => x.Path, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().PathProvenance, StringComparer.OrdinalIgnoreCase);
            foreach (var file in analysis.AllFiles)
                result[file.OriginalItem.Path] = (file, provenance.GetValueOrDefault(file.OriginalItem.Path) ?? batch.Root);
        }
        return result;
    }

    private TvReviewGroupHeader Header(string key, string title, int? season,
        IReadOnlyList<DetectedMediaDisplayRecord> visibleMembers, IReadOnlyList<DetectedMediaDisplayRecord> allMembers)
    {
        if (!_tvHeaders.TryGetValue(key, out var header))
        {
            header = new TvReviewGroupHeader(key, title, season, visibleMembers);
            _tvHeaders.Add(key, header);
        }
        header.State.Members = visibleMembers;
        header.AllMembers = allMembers;
        header.Busy = _isAdding || _isReviewingMetadata;
        header.Refresh();
        return header;
    }

    private void BuildGroupedQueue()
    {
        var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in _rows.Where(r => _visibleMembers.Contains(r)))
        {
            if (!row.IsTv) { _visibleRows.Add(row); continue; }
            if (!emitted.Add(row.TvGroupKey)) continue;
            var allMembers = _rows.Where(r => r.IsTv && string.Equals(r.TvGroupKey, row.TvGroupKey, StringComparison.OrdinalIgnoreCase)).ToArray();
            var series = Header("show|" + row.TvGroupKey, row.Title, null,
                allMembers.Where(r => _visibleMembers.Contains(r)).ToArray(), allMembers);
            _visibleRows.Add(series);
            if (!series.State.IsExpanded) continue;
            foreach (var seasonGroup in allMembers.Where(r => _visibleMembers.Contains(r))
                .GroupBy(r => r.TvAnalysis?.SeasonNumber ?? -1).OrderBy(g => g.Key))
            {
                var season = Header("season|" + row.TvGroupKey + "|" + seasonGroup.Key, row.Title, seasonGroup.Key,
                    seasonGroup.ToArray(),
                    allMembers.Where(r => (r.TvAnalysis?.SeasonNumber ?? -1) == seasonGroup.Key).ToArray());
                _visibleRows.Add(season);
                if (season.State.IsExpanded)
                    foreach (var file in seasonGroup.OrderBy(r => r.TvAnalysis?.EpisodeNumber).ThenBy(r => r.FileName, StringComparer.OrdinalIgnoreCase))
                        _visibleRows.Add(file);
            }
        }
    }

    private void RefreshGroupHeaders()
    {
        foreach (var header in _tvHeaders.Values)
        {
            header.Busy = _isAdding || _isReviewingMetadata;
            header.Refresh();
        }
    }

    private void GroupExpand_Click(object sender, RoutedEventArgs e)
    {
        if (_isAdding || (sender as FrameworkElement)?.Tag is not TvReviewGroupHeader header) return;
        header.State.IsExpanded = !header.State.IsExpanded;
        RebuildVisibleQueue();
        Refresh();
    }

    private void GroupSelection_Click(object sender, RoutedEventArgs e)
    {
        if (_isAdding || _isReviewingMetadata || sender is not CheckBox box || box.Tag is not TvReviewGroupHeader header) return;
        _batchPresentation = true;
        try
        {
            // State.Members is filter-visible only, so this never touches hidden rows.
            header.State.Select(header.Selected != true, r => r.CanAdd, (r, selected) => r.IsSelected = selected);
        }
        finally { _batchPresentation = false; }
        Refresh();
    }

    private async void CorrectTv_Click(object sender, RoutedEventArgs e)
    {
        if (_isAdding || _isReviewingMetadata || _isCorrectingTv) return;
        var item = (sender as FrameworkElement)?.Tag;
        // Correction applies to the whole group, including filter-hidden members; only the
        // group checkbox is scoped to visible rows.
        var members = item is TvReviewGroupHeader header ? header.AllMembers
            : item is DetectedMediaDisplayRecord row ? [row] : Array.Empty<DetectedMediaDisplayRecord>();
        await CorrectTvRowsAsync(members, item is DetectedMediaDisplayRecord);
    }

    private async Task CorrectTvRowsAsync(IReadOnlyList<DetectedMediaDisplayRecord> members, bool singleFile)
    {
        // In-flight flag set synchronously at entry (slice C AddMedia M3):
        // without it a double-click queued two dialogs (the second built
        // from pre-save values overwrote the first correction), and Add /
        // scan could start during the load/dialog and the save then
        // corrected rows mid-import or detached rows.
        if (members.Count == 0 || _isAdding || _isReviewingMetadata || _isCorrectingTv) return;
        _isCorrectingTv = true;
        try
        {
            if (singleFile && members[0].Item.Classification == DiscoveryClassification.TvEpisodeUnsupported)
            {
                await ShowMessageAsync(LocalizationService.Text("NeedsReview"), LocalizationService.Text("TvWarningUnsupportedMultiEpisode"));
                return;
            }
            var first = members[0];
            var title = new TextBox { Header = LocalizationService.Text("TvBatchTitle"), Text = first.Title };
            var season = new NumberBox { Header = LocalizationService.Text("TvBatchSeasonNumber"), Minimum = 0, Maximum = 999,
                Value = first.TvAnalysis?.SeasonNumber ?? double.NaN, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
            var episode = new NumberBox { Header = LocalizationService.Text("TvBatchEpisodeNumber"), Minimum = 0, Maximum = 999,
                Value = first.TvAnalysis?.EpisodeNumber ?? double.NaN, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
            var target = new ComboBox { Header = LocalizationService.Text("TvBatchExisting"), HorizontalAlignment = HorizontalAlignment.Stretch,
                DisplayMemberPath = "Title" };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(title, "TvCorrectionTitle");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(season, "TvCorrectionSeason");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(episode, "TvCorrectionEpisode");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(target, "TvCorrectionTarget");
            var shows = await Task.Run(() => AppServices.Tv.ListShows());
            if (_isAdding || members.Any(member => !_rows.Contains(member))) return;
            target.Items.Add(new TvTargetChoice(null, LocalizationService.Text("TvBatchLocalIdentity")));
            foreach (var show in shows) target.Items.Add(new TvTargetChoice(show.Id,
                show.Year is int year ? show.Title + " (" + LocalizationService.Number(year) + ")" : show.Title));
            target.SelectedItem = target.Items.Cast<TvTargetChoice>().FirstOrDefault(s => s.Id == first.ExistingShowId) ?? target.Items[0];
            var content = new StackPanel { Spacing = 12, MinWidth = 260 };
            content.Children.Add(title);
            var oneSeason = members.All(r => r.TvAnalysis?.SeasonNumber == first.TvAnalysis?.SeasonNumber);
            if (singleFile || oneSeason) content.Children.Add(season);
            if (singleFile) content.Children.Add(episode);
            content.Children.Add(target);
            var validation = new TextBlock { TextWrapping = TextWrapping.Wrap };
            content.Children.Add(validation);
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot, RequestedTheme = ThemeService.ElementTheme, FlowDirection = LocalizationService.FlowDirection,
                Title = LocalizationService.Text(singleFile ? "TvBatchCorrectFile" : "TvBatchCorrectionTitle") ?? LocalizationService.Text("TvBatchCorrect"), Content = content,
                PrimaryButtonText = LocalizationService.Text("Save"), CloseButtonText = LocalizationService.Text("Cancel"),
                DefaultButton = ContentDialogButton.Primary
            };
            dialog.PrimaryButtonClick += (_, args) =>
            {
                if (string.IsNullOrWhiteSpace(title.Text) || ((singleFile || oneSeason) && !ValidNumber(season.Value))
                    || singleFile && !ValidNumber(episode.Value))
                {
                    args.Cancel = true;
                    validation.Text = LocalizationService.Text("TvBatchCorrectionRequired");
                }
            };
            if (await ContentDialogCoordinator.ShowAsync(dialog) != ContentDialogResult.Primary) return;
            if (_isAdding || members.Any(member => !_rows.Contains(member))) return;
            CancelMetadataReview();
            _batchPresentation = true;
            try
            {
                foreach (var row in members.Where(r => r.Status != ImportItemStatus.AlreadyInLibrary))
                {
                    // Preserve an explicit deselection: correcting the group must not silently
                    // re-check episodes the user unchecked. Only a row the correction newly
                    // makes addable is auto-selected.
                    var wasCanAdd = row.CanAdd;
                    var wasSelected = row.IsSelected;
                    var candidate = row.TvAnalysis ?? new TvBatchFileCandidate(row.Item, row.Item, row.Title, null, null,
                        TvEvidenceSource.Filename, TvEvidenceSource.None, TvEvidenceSource.None, [], false, true, false, row.FileName);
                    var corrected = candidate.WithCorrection(title.Text.Trim(),
                        singleFile || oneSeason ? (int)season.Value : candidate.SeasonNumber,
                        singleFile ? (int)episode.Value : candidate.EpisodeNumber);
                    row.CorrectTv(corrected, (target.SelectedItem as TvTargetChoice)?.Id);
                    row.IsSelected = wasCanAdd ? wasSelected
                        : row.CanAdd && row.TvAnalysis?.RequiresReview != true;
                }
            }
            finally { _batchPresentation = false; }
            RebuildVisibleQueue();
            BeginMetadataReview();
            Refresh();
        }
        catch (Exception error)
        {
            _batchPresentation = false;
            // async void caller: the error dialog itself must never throw out of here.
            try { await ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error)); }
            catch { /* page/dialog already gone */ }
        }
        finally
        {
            _isCorrectingTv = false;
            Refresh();
        }
    }

    private static bool ValidNumber(double value) => double.IsFinite(value) && value is >= 0 and <= 999 && value == Math.Truncate(value);
    private sealed record TvTargetChoice(int? Id, string Title);
}
