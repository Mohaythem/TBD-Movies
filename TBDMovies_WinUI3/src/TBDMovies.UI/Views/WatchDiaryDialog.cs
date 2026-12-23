using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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
        kindSelector.SelectedItem = kindSelector.Items[0];
        RebuildEntries();
    }

    public static Task ShowAsync(
        Microsoft.UI.Xaml.XamlRoot xamlRoot,
        Action<int>? onOpenMovie = null,
        Action<int>? onOpenShow = null)
    {
        var dialog = new WatchDiaryDialog(onOpenMovie, onOpenShow) { XamlRoot = xamlRoot };
        return ContentDialogCoordinator.ShowAsync(dialog);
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
        _entriesPanel.Children.Clear();

        IReadOnlyList<WatchDiaryEntry> entries;
        try
        {
            entries = _service.GetDiary(year: _selectedYear, month: null, kind: _selectedKind, limit: 500, offset: 0);
        }
        catch
        {
            entries = Array.Empty<WatchDiaryEntry>();
        }

        _countText.Text = LocalizationService.Format(
            "WatchDiaryEntryCountFormat",
            LocalizationService.Number(entries.Count));

        if (entries.Count == 0)
        {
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

        string? currentMonthKey = null;
        foreach (var entry in entries)
        {
            var localDate = entry.WatchedAt.ToLocalTime();
            var monthKey = localDate.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            if (!string.Equals(currentMonthKey, monthKey, StringComparison.Ordinal))
            {
                currentMonthKey = monthKey;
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
        deleteBtn.Click += (_, _) => DeleteEntry(entry.EventId);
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
        if (entry.MediaId is not > 0)
        {
            return;
        }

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

    private void DeleteEntry(long eventId)
    {
        try
        {
            _service.DeleteWatchEvent(eventId);
            PopulateYearFilter();
            RebuildEntries();
        }
        catch
        {
            // Keep dialog responsive if the row was already removed.
            RebuildEntries();
        }
    }
}
