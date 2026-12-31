using System;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace TBDMovies.UI.Services;

/// <summary>Shared 0.5-5.0 half-star rating flyout builder (stored as 1-10 integers for full Trakt parity).</summary>
public static class RatingFlyoutHelper
{
    public static string FormatFiveScaleValue(int rating10) =>
        (rating10 / 2.0).ToString("0.#", CultureInfo.InvariantCulture);

    public static string FormatFiveScaleCompact(int rating10) =>
        LocalizationService.Digits($"{FormatFiveScaleValue(rating10)}/5");

    public static void Show(FrameworkElement anchor, int? currentRating, Action<int?> onSelected)
    {
        var flyout = new Flyout
        {
            Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft
        };

        var root = new StackPanel
        {
            Spacing = 12,
            Padding = new Thickness(4),
            MinWidth = 240,
            FlowDirection = LocalizationService.FlowDirection
        };

        int initialScore = currentRating is int r and >= 1 and <= 10 ? r : 7; // Default 3.5 / 5
        var headerGrid = new Grid { ColumnSpacing = 12 };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var header = new TextBlock
        {
            Text = LocalizationService.Text("YourRating"),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(header, 0);

        var readoutPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
            FlowDirection = FlowDirection.LeftToRight
        };
        var starIcon = new FontIcon
        {
            Glyph = "\uE735",
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeService.ResolveThemeBrush("FigmaStatusStorageGoldBrush")
                ?? ThemeService.ResolveThemeBrush("AccentTextFillColorPrimaryBrush")
        };
        var valueText = new TextBlock
        {
            Text = FormatFiveScaleCompact(initialScore),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            FontSize = 15,
            VerticalAlignment = VerticalAlignment.Center
        };
        readoutPanel.Children.Add(starIcon);
        readoutPanel.Children.Add(valueText);
        Grid.SetColumn(readoutPanel, 1);

        headerGrid.Children.Add(header);
        headerGrid.Children.Add(readoutPanel);
        root.Children.Add(headerGrid);

        var sliderStack = new StackPanel { Spacing = 2, FlowDirection = FlowDirection.LeftToRight };
        var slider = new Slider
        {
            Minimum = 0.5,
            Maximum = 5.0,
            StepFrequency = 0.5,
            SmallChange = 0.5,
            LargeChange = 1.0,
            Value = initialScore / 2.0,
            IsThumbToolTipEnabled = false,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        slider.ValueChanged += (sender, args) =>
        {
            int liveScore = (int)Math.Clamp(Math.Round(args.NewValue * 2.0), 1, 10);
            valueText.Text = FormatFiveScaleCompact(liveScore);
        };
        sliderStack.Children.Add(slider);

        var scaleGrid = new Grid();
        scaleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        scaleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var minLabel = new TextBlock
        {
            Text = LocalizationService.Digits("0.5"),
            FontSize = 11,
            Foreground = ThemeService.ResolveThemeBrush("TextFillColorSecondaryBrush")
        };
        var maxLabel = new TextBlock
        {
            Text = LocalizationService.Digits("5"),
            FontSize = 11,
            Foreground = ThemeService.ResolveThemeBrush("TextFillColorSecondaryBrush")
        };
        Grid.SetColumn(minLabel, 0);
        Grid.SetColumn(maxLabel, 1);
        scaleGrid.Children.Add(minLabel);
        scaleGrid.Children.Add(maxLabel);
        sliderStack.Children.Add(scaleGrid);
        root.Children.Add(sliderStack);

        var actionsGrid = new Grid { ColumnSpacing = 8 };
        actionsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (currentRating.HasValue)
        {
            actionsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        }

        var saveBtn = new Button
        {
            Content = LocalizationService.Text("Save"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(6)
        };
        if (Microsoft.UI.Xaml.Application.Current.Resources.TryGetValue("AccentButtonStyle", out var accentStyle) && accentStyle is Style s)
        {
            saveBtn.Style = s;
        }
        var delivered = false;
        saveBtn.Click += (sender, args) =>
        {
            if (delivered) return;
            delivered = true;
            int chosen = (int)Math.Clamp(Math.Round(slider.Value * 2.0), 1, 10);
            flyout.Hide();
            onSelected(chosen);
        };
        Grid.SetColumn(saveBtn, 0);
        actionsGrid.Children.Add(saveBtn);

        if (currentRating.HasValue)
        {
            var clearBtn = new Button
            {
                Content = LocalizationService.Text("ClearRating"),
                CornerRadius = new CornerRadius(6)
            };
            clearBtn.Click += (sender, args) =>
            {
                if (delivered) return;
                delivered = true;
                flyout.Hide();
                onSelected(null);
            };
            Grid.SetColumn(clearBtn, 1);
            actionsGrid.Children.Add(clearBtn);
        }

        root.Children.Add(actionsGrid);

        flyout.Content = root;
        flyout.ShowAt(anchor);
    }
}
