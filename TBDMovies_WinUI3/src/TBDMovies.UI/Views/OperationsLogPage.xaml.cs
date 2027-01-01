using System.Text;
using TBDMovies.Application.Diagnostics;
using TBDMovies.Application.Dto;
using TBDMovies.Domain.Core.Operations;
using TBDMovies.FileSystem.Safety;
using TBDMovies.UI.Models;
using TBDMovies.UI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace TBDMovies.UI.Views;

public sealed partial class OperationsLogPage : Page, ILocalizableView, IActivatableView, IDeactivatableView
{
    private string _statusFilter = "all";

    /// <summary>1 while an undo preview/confirm is in flight; other rows' Undo is refused.</summary>
    private int _undoBusy;
    private bool _saveBusy;
    private string _returnLabelKey = "Settings";

    /// <summary>
    /// The journal rows the filter currently shows, as application items. Copy, Save and the row count
    /// all read this one list, so what is written can never differ from what is on screen.
    /// </summary>
    private IReadOnlyList<OperationHistoryItem> _visible = [];

    /// <summary>
    /// The tab strip raises Checked while the XAML is still being parsed, before the log surface
    /// exists; the constructor applies the initial filter instead.
    /// </summary>
    private readonly bool _isReady;
    private bool _isActivated;
    private Exception? _readError;
    private bool _showingReadErrorInfo;

    public OperationsLogPage()
    {
        this.InitializeComponent();
        _isReady = true;
        ApplyLocalization();
    }

    public event EventHandler? BackRequested;
    public event EventHandler? LibraryDataChanged;

    public void SetReturnDestination(string labelKey)
    {
        _returnLabelKey = string.IsNullOrWhiteSpace(labelKey) ? "Settings" : labelKey;
        BackButtonText.Text = LocalizationService.Text(_returnLabelKey);
    }

    public void Activate()
    {
        _isActivated = true;
        _showingReadErrorInfo = false;
        CopiedInfoBar.IsOpen = false;
        CopiedInfoBar.Visibility = Visibility.Collapsed;
        Refresh();
    }

    public void Deactivate()
    {
        _isActivated = false;
    }

    public void ApplyLocalization()
    {
        FlowDirection = LocalizationService.FlowDirection;
        PageTitleText.Text = LocalizationService.Text("OperationsLog");
        BackButtonText.Text = LocalizationService.Text(_returnLabelKey);
        CopyLogButtonText.Text = LocalizationService.Text("CopyLog");
        SaveLogButtonText.Text = LocalizationService.Text("SaveLog");
        FilterAllItem.Content = LocalizationService.Text("All");
        FilterSuccessItem.Content = LocalizationService.Text("Success");
        FilterAttentionItem.Content = LocalizationService.Text("NeedsAttention");
        if (!CopiedInfoBar.IsOpen)
        {
            CopiedInfoBar.Severity = InfoBarSeverity.Informational;
            CopiedInfoBar.Message = LocalizationService.Text("LogCopied");
        }
        EmptyState.Title = LocalizationService.Text("NoEntries");
        EmptyState.Message = LocalizationService.Text("NoEntriesHelp");
        EmptyState.ActionText = string.Empty;
        EmptyState.IsActionVisible = false;
        var backToTopLabel = LocalizationService.Text("BackToTop");
        ToolTipService.SetToolTip(ScrollToTopButton, backToTopLabel);
        AutomationProperties.SetName(ScrollToTopButton, backToTopLabel);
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

    private void Refresh()
    {
        if (!_isActivated)
        {
            EntriesCountText.Text = LocalizationService.Format("EntriesFormat", 0);
            LogSurface.Visibility = Visibility.Collapsed;
            EmptyState.Visibility = Visibility.Collapsed;
            CopyLogButton.IsEnabled = false;
            SaveLogButton.IsEnabled = false;
            return;
        }

        var entries = BuildEntries();
        OperationsRepeater.ItemsSource = entries;

        if (_readError is { } error)
        {
            var errorMessage = MetadataErrorText.For(error);
            EntriesCountText.Text = string.Empty;
            EmptyState.Title = LocalizationService.Text("Failed");
            EmptyState.Message = errorMessage;
            EmptyState.ActionText = LocalizationService.Text("Retry");
            EmptyState.IsActionVisible = true;
            ShowInfo(errorMessage, InfoBarSeverity.Error);
            _showingReadErrorInfo = true;
        }
        else
        {
            EntriesCountText.Text = LocalizationService.Format(
                entries.Count == 1 ? "EntryFormat" : "EntriesFormat",
                entries.Count);
            EmptyState.Title = LocalizationService.Text("NoEntries");
            EmptyState.Message = LocalizationService.Text("NoEntriesHelp");
            EmptyState.ActionText = string.Empty;
            EmptyState.IsActionVisible = false;
            if (_showingReadErrorInfo)
            {
                CopiedInfoBar.IsOpen = false;
                CopiedInfoBar.Visibility = Visibility.Collapsed;
                _showingReadErrorInfo = false;
            }
        }

        var isEmpty = entries.Count == 0;
        LogSurface.Visibility = isEmpty ? Visibility.Collapsed : Visibility.Visible;
        EmptyState.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
        CopyLogButton.IsEnabled = !isEmpty;
        SaveLogButton.IsEnabled = !isEmpty;
    }

    /// <summary>The entries on screen as tab-separated text - the shape both Copy and Save write.</summary>
    private string BuildLogText()
    {
        var builder = new StringBuilder();
        foreach (var entry in _visible.Select(item => ToRecord(item, null, null)))
        {
            builder
                .Append(entry.Timestamp).Append('\t')
                .Append(entry.Operation).Append('\t')
                .Append(entry.Target).Append('\t')
                .Append(entry.Status).Append('\t')
                .AppendLine(entry.Detail);
        }

        return builder.ToString();
    }

    /// <summary>
    /// The journal, newest first, reduced to the active filter. Every row is a real recorded file
    /// operation: TBDMovies only writes one when it moves or renames a file, so a library that has only
    /// ever registered files in place has an empty log - and the page says so rather than inventing
    /// entries. The filtered application items are kept in <see cref="_visible" /> so Copy and Save
    /// write exactly these rows.
    /// </summary>
    private IReadOnlyList<OperationLogRecord> BuildEntries()
    {
        if (!_isActivated)
        {
            _readError = null;
            _visible = [];
            return [];
        }

        IReadOnlyList<OperationHistoryItem> items;
        _readError = null;

        try
        {
            items = AppServices.History.ListOperationHistory(new OperationHistoryQuery(Limit: 200));
        }
        catch (Exception error)
        {
            _readError = error;
            System.Diagnostics.Debug.WriteLine($"[OperationsLogPage] Failed to load operation history: {error.Message}");
            items = Array.Empty<OperationHistoryItem>();
        }

        // Audit 2026-12-26 review: only a COMMITTED reversal blocks undo —
        // a failed attempt must leave the Undo button available for retry
        // (service + store already allow it).
        var reversedOperationIds = new HashSet<string>(
            items.Where(item => item.State == OperationState.Committed
                                && !string.IsNullOrWhiteSpace(item.ReversesOperationId))
                 .Select(item => item.ReversesOperationId!),
            StringComparer.Ordinal);
        var latestCommittedByMediaFile = new Dictionary<int, string>();
        foreach (var item in items)
        {
            if (item.State == OperationState.Committed
                && item.MediaFileId is int mediaFileId
                && !latestCommittedByMediaFile.ContainsKey(mediaFileId))
            {
                latestCommittedByMediaFile[mediaFileId] = item.Id;
            }
        }

        _visible = items.Where(item => _statusFilter switch
        {
            "success" => IsSuccess(item),
            "attention" => !IsSuccess(item),
            _ => true,
        }).ToArray();

        return _visible
            .Select(item => ToRecord(item, reversedOperationIds, latestCommittedByMediaFile))
            .ToArray();
    }

    /// <summary>Only a fully committed operation is final success.</summary>
    private static bool IsSuccess(OperationHistoryItem item) =>
        item.State == OperationState.Committed;

    private static OperationLogRecord ToRecord(
        OperationHistoryItem item,
        HashSet<string>? reversedOperationIds,
        Dictionary<int, string>? latestCommittedByMediaFile)
    {
        var local = item.Timestamp.ToLocalTime();
        var status = item.State switch
        {
            OperationState.Committed => "success",
            OperationState.Failed or OperationState.RecoveryRequired => "failed",
            _ => "warning",
        };

        var detail = item.DestinationPath is { Length: > 0 } destination
            ? (item.SourcePath ?? string.Empty) + " -> " + destination
            : item.SourcePath ?? string.Empty;

        // Undo-of-undo is allowed: a committed reversal is itself undoable
        // while it is the latest committed operation for the file (the
        // sidecar ledger records its moves for exactly this).
        bool canUndo = item.State == OperationState.Committed
            && item.MediaFileId is int mediaFileId
            && (reversedOperationIds is null || !reversedOperationIds.Contains(item.Id))
            && (latestCommittedByMediaFile is null
                || (latestCommittedByMediaFile.TryGetValue(mediaFileId, out var latestOpId)
                    && string.Equals(latestOpId, item.Id, StringComparison.Ordinal)));

        return new OperationLogRecord(
            item.Id,
            LocalizationService.Digits(local.ToString("yyyy-MM-dd HH:mm:ss", LocalizationService.Culture)),
            LocalizationService.Digits(local.ToString("HH:mm", LocalizationService.Culture)),
            LocalizationService.Text(item.Type == OperationType.Move ? "OperationMove" : "OperationRename"),
            string.IsNullOrWhiteSpace(item.MovieTitle) ? Path.GetFileName(item.SourcePath ?? string.Empty) : item.MovieTitle,
            status,
            detail,
            canUndo);
    }

    private async void UndoButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string operationId || string.IsNullOrWhiteSpace(operationId))
        {
            return;
        }

        // One undo at a time: disabling only the clicked button left every other row's Undo
        // clickable, and two previews/confirms could interleave with the second one stale.
        if (System.Threading.Interlocked.Exchange(ref _undoBusy, 1) == 1)
        {
            return;
        }

        button.IsEnabled = false;
        UndoPreview? preview = null;
        var undoSucceeded = false;
        try
        {
            preview = await Task.Run(() => AppServices.History.PrepareUndo(operationId));
            if (!_isActivated || Visibility != Visibility.Visible)
            {
                // Navigated away while preparing: do not pop the confirm over another page.
                AppServices.History.DiscardUndoPreview(preview.PreviewId);
                preview = null;
                return;
            }
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                FlowDirection = LocalizationService.FlowDirection,
                RequestedTheme = ThemeService.ElementTheme,
                Title = LocalizationService.Text("UndoOperationTitle"),
                Content = LocalizationService.Format(
                    "UndoOperationConfirmMessage",
                    preview.ReversePlan.Source,
                    preview.ReversePlan.Destination),
                PrimaryButtonText = LocalizationService.Text("Confirm"),
                CloseButtonText = LocalizationService.Text("Cancel"),
                DefaultButton = ContentDialogButton.Primary
            };

            var dialogResult = await ContentDialogCoordinator.ShowAsync(dialog);
            if (dialogResult == ContentDialogResult.Primary)
            {
                await Task.Run(() => AppServices.History.ConfirmUndo(preview.PreviewId));
                preview = null;
                undoSucceeded = true;
                LibraryDataChanged?.Invoke(this, EventArgs.Empty);
                ShowInfo(LocalizationService.Text("UndoSuccess"), InfoBarSeverity.Success);
                Refresh();
            }
            else
            {
                AppServices.History.DiscardUndoPreview(preview.PreviewId);
                preview = null;
            }
        }
        catch (Exception error)
        {
            SecurityDiagnostics.Record("Undo", error, AppServices.DataFolder);
            if (preview is not null)
            {
                try { AppServices.History.DiscardUndoPreview(preview.PreviewId); } catch { }
            }
            ShowInfo(LocalizationService.Format("UndoFailedFormat", FormatUndoError(error)), InfoBarSeverity.Error);
        }
        finally
        {
            System.Threading.Volatile.Write(ref _undoBusy, 0);
            if (!undoSucceeded)
            {
                button.IsEnabled = true;
            }
        }
    }

    private static string FormatUndoError(Exception error) => error switch
    {
        SourceMissingException => LocalizationService.Text("UndoErrorSourceMissing"),
        DestinationExistsException or CaseInsensitiveCollisionException => LocalizationService.Text("UndoErrorDestinationExists"),
        SourceChangedException => LocalizationService.Text("UndoErrorFileChanged"),
        UnsafePathException => LocalizationService.Text("UndoErrorRootUnavailable"),
        InvalidOperationException invalid when invalid.Message.Contains("already been reversed", StringComparison.OrdinalIgnoreCase)
            => LocalizationService.Text("UndoErrorAlreadyReversed"),
        InvalidOperationException invalid when invalid.Message.Contains("no longer matches", StringComparison.OrdinalIgnoreCase)
            => LocalizationService.Text("UndoErrorPathChanged"),
        _ => MetadataErrorText.For(error),
    };

    private void StatusTab_Checked(object sender, RoutedEventArgs e)
    {
        if (!_isReady)
        {
            return;
        }

        if (sender is RadioButton { Tag: string filter } && filter != _statusFilter)
        {
            _statusFilter = filter;
            Refresh();
        }
    }

    /// <summary>Copying is fully implemented: the entries on screen are written to the clipboard as TSV.</summary>
    private void CopyLogButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            package.SetText(BuildLogText());
            Clipboard.SetContent(package);
            _showingReadErrorInfo = false;
            ShowInfo(LocalizationService.Text("LogCopied"), InfoBarSeverity.Informational);
        }
        catch (Exception error)
        {
            // Clipboard-busy COMException used to escape this sync handler and crash.
            SecurityDiagnostics.Record("CopyLog", error, AppServices.DataFolder);
            ShowInfo(LocalizationService.Text("LogCopyFailed"), InfoBarSeverity.Error);
        }
    }

    /// <summary>
    /// Saving writes exactly the rows on screen, next to the user's documents, which needs no picker and
    /// no V2 backend. A failure is reported in the same InfoBar as the success: a save that silently did
    /// nothing is indistinguishable from one that worked.
    /// </summary>
    private async void SaveLogButton_Click(object sender, RoutedEventArgs e)
    {
        if (_saveBusy)
        {
            return;
        }

        var folder = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var path = Path.Combine(folder, "tbd-movies-operations-log.txt");
        _showingReadErrorInfo = false;
        _saveBusy = true;
        SaveLogButton.IsEnabled = false;
        try
        {
            // The fixed file name used to be overwritten silently on every save.
            if (File.Exists(path))
            {
                var confirm = new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    FlowDirection = LocalizationService.FlowDirection,
                    RequestedTheme = ThemeService.ElementTheme,
                    Title = LocalizationService.Text("LogOverwriteTitle"),
                    Content = LocalizationService.Format("LogOverwriteMessageFormat", path),
                    PrimaryButtonText = LocalizationService.Text("LogOverwriteAction"),
                    CloseButtonText = LocalizationService.Text("Cancel"),
                    DefaultButton = ContentDialogButton.Close,
                };
                if (await ContentDialogCoordinator.ShowAsync(confirm) != ContentDialogResult.Primary)
                {
                    return;
                }
            }

            var snapshot = _visible.ToArray();
            await Task.Run(() => AppServices.History.SaveOperationHistory(snapshot, path));
            ShowInfo(LocalizationService.Text("LogSaved"), InfoBarSeverity.Success);
        }
        catch (Exception error)
        {
            SecurityDiagnostics.Record("SaveLog", error, AppServices.DataFolder);
            ShowInfo(LocalizationService.Format("LogSaveFailed", MetadataErrorText.For(error)), InfoBarSeverity.Error);
        }
        finally
        {
            _saveBusy = false;
            SaveLogButton.IsEnabled = _visible.Count > 0;
        }
    }

    private void ShowInfo(string message, InfoBarSeverity severity)
    {
        CopiedInfoBar.Severity = severity;
        CopiedInfoBar.Message = message;
        CopiedInfoBar.Visibility = Visibility.Visible;
        CopiedInfoBar.IsOpen = true;
    }

    private void CopiedInfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        CopiedInfoBar.Visibility = Visibility.Collapsed;
        _showingReadErrorInfo = false;
    }

    private void EmptyState_ActionClick(object sender, RoutedEventArgs e) => Refresh();

    private void BackButton_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke(this, EventArgs.Empty);
}
