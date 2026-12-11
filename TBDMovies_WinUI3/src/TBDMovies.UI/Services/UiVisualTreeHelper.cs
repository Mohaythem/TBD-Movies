using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace TBDMovies.UI.Services;

internal static class UiVisualTreeHelper
{
    internal static ScrollViewer? FindDescendantScrollViewer(DependencyObject element)
    {
        if (element is ScrollViewer sv)
        {
            return sv;
        }

        var count = VisualTreeHelper.GetChildrenCount(element);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(element, i);
            var result = FindDescendantScrollViewer(child);
            if (result is not null)
            {
                return result;
            }
        }

        return null;
    }
}
