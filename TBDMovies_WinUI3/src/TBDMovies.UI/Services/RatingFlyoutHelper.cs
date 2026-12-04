using System;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace TBDMovies.UI.Services;

/// <summary>Shared 1-10 rating flyout builder for Movies, TV Shows, and Episodes.</summary>
public static class RatingFlyoutHelper
{
    public static void Show(FrameworkElement anchor, int? currentRating, Action<int?> onSelected)
    {
        var flyout = new Flyout
        {
            Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft
        };

        var root = new StackPanel
        {
            Spacing = 8,
            Padding = new Thickness(4),
            FlowDirection = LocalizationService.FlowDirection
        };

        var header = new TextBlock
        {
            Text = LocalizationService.Text("YourRating"),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            FontSize = 13
        };
        root.Children.Add(header);

        for (int rowStart = 1; rowStart <= 6; rowStart += 5)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            for (int score = rowStart; score < rowStart + 5; score++)
            {
                int captured = score;
                bool isSelected = currentRating == captured;
                var btn = new Button
                {
                    Content = LocalizationService.Digits(captured.ToString(CultureInfo.InvariantCulture)),
                    MinWidth = 36,
                    Height = 32,
                    Padding = new Thickness(6, 2, 6, 2),
                    CornerRadius = new CornerRadius(6)
                };
                if (isSelected && Microsoft.UI.Xaml.Application.Current.Resources.TryGetValue("AccentButtonStyle", out var accentStyle) && accentStyle is Style s)
                {
                    btn.Style = s;
                }
                btn.Click += (_, _) =>
                {
                    flyout.Hide();
                    onSelected(captured);
                };
                row.Children.Add(btn);
            }
            root.Children.Add(row);
        }

        if (currentRating.HasValue)
        {
            var clearBtn = new Button
            {
                Content = LocalizationService.Text("ClearRating"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                CornerRadius = new CornerRadius(6)
            };
            clearBtn.Click += (_, _) =>
            {
                flyout.Hide();
                onSelected(null);
            };
            root.Children.Add(clearBtn);
        }

        flyout.Content = root;
        flyout.ShowAt(anchor);
    }
}
