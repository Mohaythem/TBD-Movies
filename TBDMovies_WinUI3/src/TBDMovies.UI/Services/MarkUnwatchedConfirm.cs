using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace TBDMovies.UI.Services;

/// <summary>
/// The one confirmation for the destructive mark-unwatched direction. Marking watched is
/// additive and stays confirm-free; marking unwatched deletes every watch date (rewatches
/// included) and pushes the deletion to Trakt, with no undo, so every surface that can do it
/// (Library batch, card context menu, TV show/season) asks here first. Wording follows the
/// app's language convention: localized through <see cref="LocalizationService"/> (English or
/// Arabic per the user's UI language), never a hard-coded bilingual string. The safe button
/// (Cancel) is the default, and the dialog is dropped if it sits in the coordinator queue too
/// long, because the selection it describes may no longer exist by then.
/// </summary>
internal static class MarkUnwatchedConfirm
{
    private static readonly TimeSpan MaxQueueWait = TimeSpan.FromSeconds(60);

    public static Task<bool> ForBatchAsync(XamlRoot? xamlRoot, int itemCount) =>
        ShowAsync(xamlRoot, LocalizationService.Format("MarkUnwatchedConfirmBatchFormat", itemCount));

    public static Task<bool> ForMovieAsync(XamlRoot? xamlRoot, string title, int watchEventCount) =>
        ShowAsync(xamlRoot, LocalizationService.Format("MarkUnwatchedConfirmMovieFormat", title, watchEventCount));

    public static Task<bool> ForShowAsync(XamlRoot? xamlRoot, string title) =>
        ShowAsync(xamlRoot, LocalizationService.Format("MarkUnwatchedConfirmShowFormat", title));

    public static Task<bool> ForSeasonAsync(XamlRoot? xamlRoot, string showTitle, string seasonTitle) =>
        ShowAsync(xamlRoot, LocalizationService.Format("MarkUnwatchedConfirmSeasonFormat", showTitle, seasonTitle));

    private static async Task<bool> ShowAsync(XamlRoot? xamlRoot, string message)
    {
        if (xamlRoot is null)
        {
            return false;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            RequestedTheme = ThemeService.ElementTheme,
            FlowDirection = LocalizationService.FlowDirection,
            Title = LocalizationService.Text("MarkUnwatchedConfirmTitle"),
            Content = message,
            PrimaryButtonText = LocalizationService.Text("MarkUnwatched"),
            CloseButtonText = LocalizationService.Text("Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };

        return await ContentDialogCoordinator.ShowAsync(dialog, MaxQueueWait)
            == ContentDialogResult.Primary;
    }
}
