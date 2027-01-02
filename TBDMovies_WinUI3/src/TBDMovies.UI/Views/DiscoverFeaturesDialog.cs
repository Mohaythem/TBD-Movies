using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TBDMovies.UI.Services;

namespace TBDMovies.UI.Views;

public sealed class DiscoverFeaturesDialog : ContentDialog
{
    private sealed record FeatureCard(string Category, string Glyph, string TitleKey, string DescKey, string ActionKey, string ActionRoute, string? Shortcut);

    private static readonly FeatureCard[] Cards =
    {
        new("health", "\uE721", "FeatureCommandPaletteTitle", "FeatureCommandPaletteDesc", "FeatureActionOpenPalette", "quick-search", "Ctrl+K"),
        new("library", "\uE896", "FeatureDragDropTitle", "FeatureDragDropDesc", "FeatureActionOpenAddMedia", "add", null),
        new("library", "\uE773", "FeatureSmartMatchTitle", "FeatureSmartMatchDesc", "FeatureActionOpenLibrary", "library", null),
        new("library", "\uE8AC", "FeatureSafeRenameTitle", "FeatureSafeRenameDesc", "FeatureActionOpenLog", "operations-log", "F2"),
        new("playback", "\uE768", "FeatureAutoTrackingTitle", "FeatureAutoTrackingDesc", "FeatureActionOpenPlayerSettings", "settings", "Ctrl+P"),
        new("playback", "\uED1E", "FeatureSubtitlesTitle", "FeatureSubtitlesDesc", "FeatureActionSetupSubDl", "settings:subdl", null),
        new("playback", "\uE8B1", "FeatureRandomPickerTitle", "FeatureRandomPickerDesc", "FeatureActionPickMovie", "random-movie", null),
        new("lists", "\uE895", "FeatureTraktSyncTitle", "FeatureTraktSyncDesc", "FeatureActionConnectTrakt", "settings:trakt", null),
        new("lists", "\uE8FD", "FeatureListsMultiSelectTitle", "FeatureListsMultiSelectDesc", "FeatureActionOpenLists", "lists", "Ctrl+A"),
        new("lists", "\uE9D2", "FeatureStatsStorageTitle", "FeatureStatsStorageDesc", "FeatureActionOpenStats", "stats", null),
        new("health", "\uE74D", "FeatureDuplicatesCleanupTitle", "FeatureDuplicatesCleanupDesc", "FeatureActionOpenCheck", "check:cleanup", null),
        new("health", "\uE7BA", "FeatureMissingEpisodesTitle", "FeatureMissingEpisodesDesc", "FeatureActionOpenCheck", "check:missing", null),
        new("library", "\uE8F4", "FeatureAutoWatchTitle", "FeatureAutoWatchDesc", "FeatureActionOpenLibrarySettings", "settings:library", null),
        new("playback", "\uE896", "FeatureBatchSubtitlesTitle", "FeatureBatchSubtitlesDesc", "FeatureActionOpenLibrary", "library", null),
        new("lists", "\uE8B5", "FeatureCsvImportTitle", "FeatureCsvImportDesc", "FeatureActionOpenLists", "lists", null),
        new("health", "\uE71B", "FeatureBulkRelinkTitle", "FeatureBulkRelinkDesc", "FeatureActionOpenCheck", "check", null),
        new("library", "\uE712", "FeatureContextMenuTitle", "FeatureContextMenuDesc", "FeatureActionOpenLibrary", "library", null),
        new("library", "\uE8D4", "FeatureReclassifyMultiVersionTitle", "FeatureReclassifyMultiVersionDesc", "FeatureActionOpenLibrary", "library", null),
        new("playback", "\uE787", "FeatureCustomDateCollectionsTitle", "FeatureCustomDateCollectionsDesc", "FeatureActionOpenLibrary", "library", null),
        new("health", "\uE74E", "FeatureBackupExportTitle", "FeatureBackupExportDesc", "FeatureActionOpenDataSettings", "settings:data", null),
    };

    private readonly Action<string> _onAction;
    private readonly StackPanel _cardsPanel;
    private bool _actionInvoked;
    private string _tab = "all";
    private string _query = string.Empty;

    public DiscoverFeaturesDialog(Action<string> onAction)
    {
        _onAction = onAction ?? throw new ArgumentNullException(nameof(onAction));

        Title = LocalizationService.Text("DiscoverFeaturesTitle");
        CloseButtonText = LocalizationService.Text("Close");
        DefaultButton = ContentDialogButton.Close;
        RequestedTheme = ThemeService.ElementTheme;
        FlowDirection = LocalizationService.FlowDirection;
        Resources["ContentDialogMaxWidth"] = 720d;

        var root = new StackPanel { Spacing = 12, MinWidth = 480 };

        var subtitle = new TextBlock
        {
            Text = LocalizationService.Text("DiscoverFeaturesSubtitle"),
            TextWrapping = TextWrapping.Wrap,
        };
        if (Microsoft.UI.Xaml.Application.Current.Resources.TryGetValue("SecondaryBodyTextStyle", out var subStyle) && subStyle is Style s)
        {
            subtitle.Style = s;
        }
        root.Children.Add(subtitle);

        var searchBox = new TextBox
        {
            PlaceholderText = LocalizationService.Text("DiscoverSearchPlaceholder"),
        };
        searchBox.TextChanged += (sender, args) =>
        {
            _query = searchBox.Text?.Trim() ?? string.Empty;
            Rebuild();
        };
        root.Children.Add(searchBox);

        var selector = new SelectorBar();
        var tabs = new (string Tag, string Key)[]
        {
            ("all", "DiscoverTabAll"),
            ("library", "DiscoverTabLibrary"),
            ("playback", "DiscoverTabPlayback"),
            ("lists", "DiscoverTabLists"),
            ("health", "DiscoverTabHealth"),
        };
        foreach (var (tag, key) in tabs)
        {
            selector.Items.Add(new SelectorBarItem { Text = LocalizationService.Text(key), Tag = tag });
        }
        selector.SelectionChanged += (sender, args) =>
        {
            if (sender.SelectedItem?.Tag is string tag)
            {
                _tab = tag;
                Rebuild();
            }
        };
        root.Children.Add(selector);

        _cardsPanel = new StackPanel { Spacing = 10, MinWidth = 480 };
        root.Children.Add(new ScrollViewer
        {
            MaxHeight = 420,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(0, 0, 18, 0),
            Content = _cardsPanel,
        });

        Content = root;
        selector.SelectedItem = selector.Items[0];
        Rebuild();
    }

    public static Task ShowAsync(XamlRoot xamlRoot, Action<string> onAction)
    {
        var dialog = new DiscoverFeaturesDialog(onAction) { XamlRoot = xamlRoot };
        return ContentDialogCoordinator.ShowAsync(dialog);
    }

    private void Rebuild()
    {
        _cardsPanel.Children.Clear();
        var matches = Cards.Where(c => (_tab == "all" || c.Category == _tab) && MatchesQuery(c)).ToArray();
        foreach (var card in matches)
        {
            _cardsPanel.Children.Add(BuildCard(card));
        }

        if (matches.Length == 0)
        {
            var empty = new TextBlock
            {
                Text = LocalizationService.Text("NoResults"),
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, 24, 0, 24),
            };
            if (Microsoft.UI.Xaml.Application.Current.Resources.TryGetValue("SecondaryBodyTextStyle", out var emptyStyle) && emptyStyle is Style es)
            {
                empty.Style = es;
            }
            _cardsPanel.Children.Add(empty);
        }
    }

    private bool MatchesQuery(FeatureCard card)
    {
        if (_query.Length == 0)
        {
            return true;
        }

        return LocalizationService.Text(card.TitleKey).Contains(_query, StringComparison.CurrentCultureIgnoreCase)
            || LocalizationService.Text(card.DescKey).Contains(_query, StringComparison.CurrentCultureIgnoreCase)
            || (card.Shortcut?.Contains(_query, StringComparison.CurrentCultureIgnoreCase) ?? false);
    }

    private UIElement BuildCard(FeatureCard card)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var medallion = new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(18),
            VerticalAlignment = VerticalAlignment.Center,
            Background = ThemeService.ResolveThemeBrush("BadgeAccentBackgroundBrush"),
            BorderBrush = ThemeService.ResolveThemeBrush("BadgeAccentBorderBrush"),
            BorderThickness = new Thickness(1),
            Child = new FontIcon
            {
                Glyph = card.Glyph,
                FontSize = 16,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = ThemeService.ResolveThemeBrush("AccentTextFillColorPrimaryBrush"),
            },
        };
        grid.Children.Add(medallion);

        var titleRow = new Grid { ColumnSpacing = 8 };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleBlock = new TextBlock
        {
            Text = LocalizationService.Text(card.TitleKey),
            FontWeight = FontWeights.SemiBold,
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };
        Grid.SetColumn(titleBlock, 0);
        titleRow.Children.Add(titleBlock);

        if (card.Shortcut is not null)
        {
            var shortcutBadge = new Border
            {
                FlowDirection = FlowDirection.LeftToRight,
                Padding = new Thickness(8, 2, 8, 2),
                CornerRadius = new CornerRadius(4),
                VerticalAlignment = VerticalAlignment.Center,
                Background = ThemeService.ResolveThemeBrush("ControlFillColorSecondaryBrush"),
                BorderBrush = ThemeService.ResolveThemeBrush("ControlStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = card.Shortcut,
                    FontSize = 12,
                    Foreground = ThemeService.ResolveThemeBrush("TextFillColorSecondaryBrush"),
                },
            };
            Grid.SetColumn(shortcutBadge, 1);
            titleRow.Children.Add(shortcutBadge);
        }

        var desc = new TextBlock
        {
            Text = LocalizationService.Text(card.DescKey),
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeService.ResolveThemeBrush("TextFillColorSecondaryBrush"),
        };
        if (Microsoft.UI.Xaml.Application.Current.Resources.TryGetValue("SecondaryCaptionTextStyle", out var capStyle) && capStyle is Style cs)
        {
            desc.Style = cs;
        }

        var middle = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        middle.Children.Add(titleRow);
        middle.Children.Add(desc);
        Grid.SetColumn(middle, 1);
        grid.Children.Add(middle);

        var route = card.ActionRoute;
        var button = new Button
        {
            Content = LocalizationService.Text(card.ActionKey),
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (Microsoft.UI.Xaml.Application.Current.Resources.TryGetValue("SubtleControlButtonStyle", out var btnStyle) && btnStyle is Style bs)
        {
            button.Style = bs;
        }
        button.Click += (sender, args) =>
        {
            // Hide() is not instantaneous: a rapid double-click must not
            // navigate / trigger the action twice.
            if (_actionInvoked) return;
            _actionInvoked = true;
            Hide();
            _onAction(route);
        };
        Grid.SetColumn(button, 2);
        grid.Children.Add(button);

        return new Border
        {
            Background = ThemeService.ResolveThemeBrush("LayerFillColorAltBrush"),
            BorderBrush = ThemeService.ResolveThemeBrush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 12, 14, 12),
            Child = grid,
        };
    }
}
