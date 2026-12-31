using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TBDMovies.Application.Repositories;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Library.Personal;
using TBDMovies.Infrastructure.Persistence.Repositories;
using TBDMovies.UI.Services;

namespace TBDMovies.UI.Views;

/// <summary>
/// Chronological Watch Diary dialog showing watched movies and TV episodes grouped by month,
/// filterable by Year and Kind (All / Movies / TV), with Delete entry and click-to-open details.
/// </summary>
public sealed class WatchDiaryDialog : ContentDialog
{
    private readonly WatchDiaryService _service;
    private readonly Action<int>? _onOpenMovie;
    private readonly Action<int>? _onOpenShow;
    private readonly ComboBox _yearFilterBox;
    private readonly TextBlock _countText;
    private readonly StackPanel _entriesPanel;

    private WatchEventMediaKind? _selectedKind;
    private int? _selectedYear;
    private bool _suppressYearSelection;
    private bool _suppressKindSelection;
    private bool _openedDetails;

    // Two-step delete confirm state (see OnDeleteEntryClicked).
    private long? _armedDeleteEventId;
    private Button? _armedDeleteButton;
    private DispatcherTimer? _disarmDeleteTimer;

    // Page size stays 500 so a long history never builds thousands of rows
    // at once; each fetch asks for one extra row as a "more exist" sentinel.
    private const int DiaryPageSize = 500;
    private int _loadedCount;
    private bool _hasMoreEntries;
    private bool _isLoadingPage;
    private string? _currentMonthKey;
    private Button? _showMoreButton;

    public WatchDiaryDialog(Action<int>? onOpenMovie = null, Action<int>? onOpenShow = null)
    {
        _service = new WatchDiaryService(
            new ViewingActivityRepository(AppServices.LibraryConnectionString(), AppServices.RevisionTracker));
        _onOpenMovie = onOpenMovie;
        _onOpenShow = onOpenShow;

        Title = LocalizationService.Text("WatchDiaryTitle");
        CloseButtonText = LocalizationService.Text("Close");
        DefaultButton = ContentDialogButton.Close;
        RequestedTheme = ThemeService.ElementTheme;
        FlowDirection = LocalizationService.FlowDirection;
        Resources["ContentDialogMaxWidth"] = 720d;

        var root = new StackPanel { Spacing = 12, MinWidth = 520 };

        var subtitle = new TextBlock
        {
            Text = LocalizationService.Text("WatchDiarySubtitle"),
            TextWrapping = TextWrapping.Wrap,
        };
        if (Microsoft.UI.Xaml.Application.Current.Resources.TryGetValue("SecondaryBodyTextStyle", out var subStyle)
            && subStyle is Style s)
        {
            subtitle.Style = s;
        }
        root.Children.Add(subtitle);

        var controlsGrid = new Grid { ColumnSpacing = 12 };
        controlsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        controlsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var kindSelector = new SelectorBar { VerticalAlignment = VerticalAlignment.Center };
        kindSelector.Items.Add(new SelectorBarItem
        {
            Text = LocalizationService.Text("WatchDiaryFilterAll"),
            Tag = "all",
        });
        kindSelector.Items.Add(new SelectorBarItem
        {
            Text = LocalizationService.Text("WatchDiaryFilterMovies"),
            Tag = "movies",
        });
        kindSelector.Items.Add(new SelectorBarItem
        {
            Text = LocalizationService.Text("WatchDiaryFilterTv"),
            Tag = "tv",
        });
        kindSelector.SelectionChanged += (sender, _) =>
        {
            if (_suppressKindSelection) return;
            _selectedKind = sender.SelectedItem?.Tag switch
            {
                "movies" => WatchEventMediaKind.Movie,
                "tv" => WatchEventMediaKind.Episode,
                _ => null,
            };
            RebuildEntries();
        };
        Grid.SetColumn(kindSelector, 0);
        controlsGrid.Children.Add(kindSelector);

        _yearFilterBox = new ComboBox
        {
            MinWidth = 140,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _yearFilterBox.SelectionChanged += (_, _) =>
        {
            if (_suppressYearSelection) return;
            _selectedYear = _yearFilterBox.SelectedItem is ComboBoxItem { Tag: int yr } ? yr : null;
            RebuildEntries();
        };
        Grid.SetColumn(_yearFilterBox, 1);
        controlsGrid.Children.Add(_yearFilterBox);

        root.Children.Add(controlsGrid);

        _countText = new TextBlock
        {
            FontSize = 12,
            Foreground = ThemeService.ResolveThemeBrush("TextFillColorSecondaryBrush"),
        };
        root.Children.Add(_countText);

        _entriesPanel = new StackPanel { Spacing = 8 };
        root.Children.Add(new ScrollViewer
        {
            MaxHeight = 440,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(0, 0, 14, 0),
            Content = _entriesPanel,
        });

        Content = root;

        PopulateYearFilter();
        // Selecting the initial tab fires SelectionChanged, which rebuilds;
        // suppress it so the constructor's explicit rebuild is the only
        // (synchronous, up-to-500-row) build at open.
        _suppressKindSelection = true;
        try { kindSelector.SelectedItem = kindSelector.Items[0]; }
        finally { _suppressKindSelection = false; }
        RebuildEntries();
    }

    private static int s_showInFlight;

    public static async Task ShowAsync(
        Microsoft.UI.Xaml.XamlRoot xamlRoot,
        Action<int>? onOpenMovie = null,
        Action<int>? onOpenShow = null)
    {
        // A double-click must not queue a second diary behind the first in
        // the ContentDialogCoordinator.
        if (Interlocked.Exchange(ref s_showInFlight, 1) == 1)
        {
            return;
        }

        try
        {
            var dialog = new WatchDiaryDialog(onOpenMovie, onOpenShow) { XamlRoot = xamlRoot };
            await ContentDialogCoordinator.ShowAsync(dialog);
        }
        finally
        {
            Volatile.Write(ref s_showInFlight, 0);
        }
    }

    private void PopulateYearFilter()
    {
        _suppressYearSelection = true;
        try
        {
            var previousYear = _selectedYear;
            _yearFilterBox.Items.Clear();

            var allItem = new ComboBoxItem
            {
                Content = LocalizationService.Text("WatchDiaryAllYears"),
                Tag = null,
            };
            _yearFilterBox.Items.Add(allItem);

            ComboBoxItem? match = null;
            var years = _service.GetAvailableYears();
            foreach (var year in years)
            {
                var item = new ComboBoxItem
                {
                    Content = LocalizationService.Digits(year.ToString(CultureInfo.InvariantCulture)),
                    Tag = year,
                };
                _yearFilterBox.Items.Add(item);
                if (previousYear == year)
                {
                    match = item;
                }
            }

            if (match is not null)
            {
                _yearFilterBox.SelectedItem = match;
            }
            else
            {
                _selectedYear = null;
                _yearFilterBox.SelectedItem = allItem;
            }
        }
        finally
        {
            _suppressYearSelection = false;
        }
    }

    private void RebuildEntries()
    {
        // Rebuilt rows get fresh delete buttons; a stale armed id must not make
        // the first click on a rebuilt row delete immediately.
        DisarmDelete();
        _entriesPanel.Children.Clear();
        _loadedCount = 0;
        _hasMoreEntries = false;
        _currentMonthKey = null;
        _showMoreButton = null;
        LoadNextPage();
    }

    private void LoadNextPage()
    {
        if (_isLoadingPage)
        {
            return;
        }

        _isLoadingPage = true;
        try
        {
            IReadOnlyList<WatchDiaryEntry> fetched;
            try
            {
                // One extra row beyond the page is the sentinel that more
                // entries exist past what is shown.
                fetched = _service.GetDiary(
                    year: _selectedYear, month: null, kind: _selectedKind,
                    limit: DiaryPageSize + 1, offset: _loadedCount);
            }
            catch
            {
                fetched = Array.Empty<WatchDiaryEntry>();
                if (_loadedCount > 0)
                {
                    // Keep what is already shown and offer the retry; the
                    // count stays honest about there being more.
                    _hasMoreEntries = true;
                    UpdateCountText();
                    AddShowMoreButton();
                    return;
                }
            }

            _hasMoreEntries = fetched.Count > DiaryPageSize;
            var page = _hasMoreEntries ? fetched.Take(DiaryPageSize).ToArray() : fetched;

            if (_showMoreButton is not null)
            {
                _entriesPanel.Children.Remove(_showMoreButton);
                _showMoreButton = null;
            }

            if (page.Count == 0 && _loadedCount == 0)
            {
                UpdateCountText();
                var empty = new TextBlock
                {
                    Text = LocalizationService.Text("WatchDiaryEmpty"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    TextAlignment = TextAlignment.Center,
                    Margin = new Thickness(0, 32, 0, 32),
                    Foreground = ThemeService.ResolveThemeBrush("TextFillColorSecondaryBrush"),
                };
                _entriesPanel.Children.Add(empty);
                return;
            }

            foreach (var entry in page)
            {
                var localDate = entry.WatchedAt.ToLocalTime();
                var monthKey = localDate.ToString("yyyy-MM", CultureInfo.InvariantCulture);
                if (!string.Equals(_currentMonthKey, monthKey, StringComparison.Ordinal))
                {
                    _currentMonthKey = monthKey;
                    var header = new TextBlock
                    {
                        Text = LocalizationService.Digits(localDate.ToString("MMMM yyyy", LocalizationService.Culture)),
                        FontSize = 13,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = ThemeService.ResolveThemeBrush("TextFillColorSecondaryBrush"),
                        Margin = new Thickness(2, _entriesPanel.Children.Count == 0 ? 0 : 10, 0, 2),
                    };
                    _entriesPanel.Children.Add(header);
                }

                _entriesPanel.Children.Add(BuildEntryRow(entry, localDate));
            }

            _loadedCount += page.Count;
            UpdateCountText();

            if (_hasMoreEntries)
            {
                AddShowMoreButton();
            }
        }
        finally
        {
            _isLoadingPage = false;
        }
    }

    private void UpdateCountText()
    {
        // Honest count: while more pages remain this is "500+ entries", not
        // a capped count presented as the total.
        _countText.Text = LocalizationService.Format(
            "WatchDiaryEntryCountFormat",
            _hasMoreEntries
                ? LocalizationService.Digits(string.Create(CultureInfo.InvariantCulture, $"{_loadedCount}+"))
                : LocalizationService.Number(_loadedCount));
    }

    private void AddShowMoreButton()
    {
        if (_showMoreButton is not null)
        {
            _entriesPanel.Children.Remove(_showMoreButton);
        }

        _showMoreButton = new Button
        {
            Content = LocalizationService.Text("DetailsShowMore"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 6, 0, 2),
        };
        _showMoreButton.Click += (_, _) => LoadNextPage();
        _entriesPanel.Children.Add(_showMoreButton);
    }

    private Border BuildEntryRow(WatchDiaryEntry entry, DateTimeOffset localDate)
    {
        var rowGrid = new Grid { ColumnSpacing = 12 };
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(68) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var dateText = new TextBlock
        {
            Text = LocalizationService.Digits(localDate.ToString("MMM d", LocalizationService.Culture)),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeService.ResolveThemeBrush("TextFillColorSecondaryBrush"),
        };
        Grid.SetColumn(dateText, 0);
        rowGrid.Children.Add(dateText);

        var infoStack = new StackPanel
        {
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var displayTitle = FormatEntryTitle(entry);
        var canOpen = entry.MediaId is > 0
            && ((entry.Kind == WatchEventMediaKind.Movie && _onOpenMovie is not null)
                || (entry.Kind == WatchEventMediaKind.Episode && _onOpenShow is not null));

        if (canOpen)
        {
            var titleButton = new HyperlinkButton
            {
                Content = new TextBlock
                {
                    Text = displayTitle,
                    FontSize = 14,
                    FontWeight = FontWeights.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                },
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            AutomationProperties.SetName(titleButton, displayTitle);
            ToolTipService.SetToolTip(titleButton, LocalizationService.Text("WatchDiaryOpenDetails"));
            titleButton.Click += (_, _) => OpenEntryDetails(entry);
            infoStack.Children.Add(titleButton);
        }
        else
        {
            infoStack.Children.Add(new TextBlock
            {
                Text = displayTitle,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }

        var badgesRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
        };

        var kindLabel = entry.Kind == WatchEventMediaKind.Movie
            ? LocalizationService.Text("Movie")
            : LocalizationService.Text("WatchDiaryTvBadge");
        badgesRow.Children.Add(BuildBadge(kindLabel, isAccent: false));

        if (entry.IsRewatch)
        {
            badgesRow.Children.Add(BuildBadge(LocalizationService.Text("Rewatch"), isAccent: true));
        }

        infoStack.Children.Add(badgesRow);
        Grid.SetColumn(infoStack, 1);
        rowGrid.Children.Add(infoStack);

        var actionsRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
        };

        if (canOpen)
        {
            var openBtn = new Button
            {
                Content = new FontIcon { Glyph = "\uE8A7", FontSize = 13 },
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (Microsoft.UI.Xaml.Application.Current.Resources.TryGetValue("SubtleIconActionButtonStyle", out var iconStyle)
                && iconStyle is Style s)
            {
                openBtn.Style = s;
            }
            var openLabel = LocalizationService.Text("WatchDiaryOpenDetails");
            ToolTipService.SetToolTip(openBtn, openLabel);
            AutomationProperties.SetName(openBtn, openLabel);
            openBtn.Click += (_, _) => OpenEntryDetails(entry);
            actionsRow.Children.Add(openBtn);
        }

        var deleteBtn = new Button
        {
            Content = new FontIcon { Glyph = "\uE74D", FontSize = 13 },
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (Microsoft.UI.Xaml.Application.Current.Resources.TryGetValue("SubtleIconActionButtonStyle", out var delStyle)
            && delStyle is Style ds)
        {
            deleteBtn.Style = ds;
        }
        var deleteLabel = LocalizationService.Text("WatchDiaryDeleteEntry");
        ToolTipService.SetToolTip(deleteBtn, deleteLabel);
        AutomationProperties.SetName(deleteBtn, deleteLabel);
        deleteBtn.Click += (_, _) => OnDeleteEntryClicked(entry, deleteBtn);
        actionsRow.Children.Add(deleteBtn);

        Grid.SetColumn(actionsRow, 2);
        rowGrid.Children.Add(actionsRow);

        return new Border
        {
            Background = ThemeService.ResolveThemeBrush("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = ThemeService.ResolveThemeBrush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            Child = rowGrid,
        };
    }

    private static Border BuildBadge(string text, bool isAccent)
    {
        return new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 1, 6, 1),
            Background = ThemeService.ResolveThemeBrush(
                isAccent ? "BadgeAccentBackgroundBrush" : "ControlFillColorSecondaryBrush"),
            BorderBrush = ThemeService.ResolveThemeBrush(
                isAccent ? "BadgeAccentBorderBrush" : "ControlStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = text,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = ThemeService.ResolveThemeBrush(
                    isAccent ? "AccentTextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush"),
            },
        };
    }

    private static string FormatEntryTitle(WatchDiaryEntry entry)
    {
        if (entry.Kind == WatchEventMediaKind.Movie)
        {
            return entry.Year is > 0
                ? $"{entry.Title} ({LocalizationService.Digits(entry.Year.Value.ToString(CultureInfo.InvariantCulture))})"
                : entry.Title;
        }

        var showName = !string.IsNullOrWhiteSpace(entry.ShowTitle) ? entry.ShowTitle : entry.Title;
        if (entry.SeasonNumber.HasValue && entry.EpisodeNumber.HasValue)
        {
            var epCode = string.Format(
                CultureInfo.InvariantCulture,
                "S{0:D2}E{1:D2}",
                entry.SeasonNumber.Value,
                entry.EpisodeNumber.Value);
            var epSuffix = !string.IsNullOrWhiteSpace(entry.Title)
                && !string.Equals(entry.Title, showName, StringComparison.OrdinalIgnoreCase)
                ? $" — {entry.Title}"
                : string.Empty;
            return $"{showName} · {LocalizationService.Digits(epCode)}{epSuffix}";
        }

        return showName;
    }

    private void OpenEntryDetails(WatchDiaryEntry entry)
    {
        if (entry.MediaId is not > 0 || _openedDetails)
        {
            return;
        }

        _openedDetails = true;
        Hide();
        if (entry.Kind == WatchEventMediaKind.Movie)
        {
            _onOpenMovie?.Invoke(entry.MediaId.Value);
        }
        else
        {
            _onOpenShow?.Invoke(entry.MediaId.Value);
        }
    }

    /// <summary>
    /// Deleting a diary entry is destructive and, when it was the last local
    /// event, wipes the item's whole Trakt play history — so it confirms first,
    /// like every other mark-unwatched surface. The confirm is inline two-step
    /// (trash icon → localized "Delete" button → click again) because this
    /// dialog itself holds the ContentDialogCoordinator gate: a nested confirm
    /// dialog would queue behind the diary and never show (WinUI allows one
    /// ContentDialog per XamlRoot). The armed state disarms after a few seconds,
    /// when another row is armed, and on every rebuild.
    /// </summary>
    private void OnDeleteEntryClicked(WatchDiaryEntry entry, Button button)
    {
        if (_armedDeleteEventId == entry.EventId)
        {
            DisarmDelete();
            DeleteEntry(entry);
            return;
        }

        DisarmDelete();
        _armedDeleteEventId = entry.EventId;
        _armedDeleteButton = button;
        button.Content = new TextBlock
        {
            Text = LocalizationService.Text("Delete"),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = ThemeService.ResolveThemeBrush("SystemFillColorCriticalBrush"),
        };
        var confirmLabel = $"{LocalizationService.Text("WatchDiaryDeleteEntry")}: {FormatEntryTitle(entry)}";
        ToolTipService.SetToolTip(button, confirmLabel);
        AutomationProperties.SetName(button, confirmLabel);

        _disarmDeleteTimer ??= CreateDisarmDeleteTimer();
        _disarmDeleteTimer.Stop();
        _disarmDeleteTimer.Start();
    }

    private DispatcherTimer CreateDisarmDeleteTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        timer.Tick += (_, _) => DisarmDelete();
        return timer;
    }

    private void DisarmDelete()
    {
        _disarmDeleteTimer?.Stop();
        if (_armedDeleteButton is { } button)
        {
            button.Content = new FontIcon { Glyph = "\uE74D", FontSize = 13 };
            var deleteLabel = LocalizationService.Text("WatchDiaryDeleteEntry");
            ToolTipService.SetToolTip(button, deleteLabel);
            AutomationProperties.SetName(button, deleteLabel);
        }

        _armedDeleteEventId = null;
        _armedDeleteButton = null;
    }

    private void DeleteEntry(WatchDiaryEntry entry)
    {
        try
        {
            var deleteResult = _service.DeleteWatchEvent(entry.EventId);
            PushTraktUnwatchIfLastEvent(entry, deleteResult);
            PopulateYearFilter();
            RebuildEntries();
        }
        catch
        {
            // Keep dialog responsive if the row was already removed.
            try
            {
                RebuildEntries();
            }
            catch
            {
                // Nothing more can be refreshed; the next open rebuilds.
            }
        }
    }

    /// <summary>
    /// Mirrors MovieDetailsPage's history delete: only push the whole-state
    /// unwatch to Trakt when this was the last local watch event. The
    /// isWatched:false push sends a timestamp-less history/remove that
    /// deletes ALL plays for the item on Trakt, so with other local entries
    /// remaining it would wipe remote history the user still has locally —
    /// push nothing in that case. Without this, deleting the last event here
    /// was undone by the next Trakt history pull (the entry resurrected).
    /// The push enqueues an offline pending op on failure.
    /// </summary>
    private static void PushTraktUnwatchIfLastEvent(WatchDiaryEntry entry, WatchEventDeleteResult deleteResult)
    {
        // Branch on the delete transaction's orphan-aware resolved identity,
        // not the entry's open-time identity: an entry unresolved when the
        // dialog opened may resolve at delete (skipping the push would let
        // the next Trakt pull resurrect it), and a title deleted+re-added
        // while the dialog was open could make the stale id point at the
        // wrong title. Only the season/episode numbers come from the entry.
        if (deleteResult.IsStillWatched || deleteResult.MediaId is not > 0 || AppServices.Trakt is not { } trakt)
        {
            return;
        }

        var mediaId = deleteResult.MediaId.Value;
        var watchedAt = deleteResult.WatchedAt;
        var kind = deleteResult.Kind;
        var seasonNumber = entry.SeasonNumber;
        var episodeNumber = entry.EpisodeNumber;

        // D-A8: resolve the TMDB id INSIDE the background task. Resolving it
        // synchronously here meant a throw (DB hiccup) escaped into
        // DeleteEntry's catch after the local delete had already committed —
        // the unwatch was never pushed or queued and the next Trakt pull
        // resurrected the entry. Inside the task a resolution failure is
        // retried once and logged instead of silently dropping the push.
        _ = Task.Run(async () =>
        {
            try
            {
                if (kind == WatchEventMediaKind.Movie)
                {
                    var tmdbId = ResolveTmdbIdWithRetry(() => AppServices.GetMovieTmdbId(mediaId));
                    if (tmdbId is > 0)
                    {
                        await trakt.PushMovieWatchedAsync(tmdbId.Value, watchedAt, isWatched: false).ConfigureAwait(false);
                    }
                }
                else if (seasonNumber is int season && episodeNumber is int episode)
                {
                    var showTmdbId = ResolveTmdbIdWithRetry(() => AppServices.GetShowTmdbId(mediaId));
                    if (showTmdbId is > 0)
                    {
                        await trakt.PushEpisodeWatchedAsync(showTmdbId.Value, season, episode, watchedAt, isWatched: false).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex)
            {
                TBDMovies.Application.Diagnostics.AppDiagnosticsLog.Record(
                    "WatchDiaryDialog.TraktUnwatch",
                    $"Trakt unwatch push after diary delete failed: {ex.Message}");
            }
        });
    }

    private static int? ResolveTmdbIdWithRetry(Func<int?> resolve)
    {
        try
        {
            return resolve();
        }
        catch (Exception first)
        {
            TBDMovies.Application.Diagnostics.AppDiagnosticsLog.Record(
                "WatchDiaryDialog.TraktUnwatch",
                $"TMDB id resolution failed, retrying once: {first.Message}");
            return resolve();
        }
    }
}
