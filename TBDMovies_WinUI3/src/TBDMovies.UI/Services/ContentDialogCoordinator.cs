using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Controls;

namespace TBDMovies.UI.Services;

/// <summary>
/// Serializes the app's ContentDialog instances. WinUI permits only one ContentDialog per XamlRoot;
/// awaiting the gate keeps a late failure or a double-click from starting a competing native dialog.
/// </summary>
internal static class ContentDialogCoordinator
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static int _openCount;

    public static bool IsOpen => Volatile.Read(ref _openCount) > 0;

    public static async Task<ContentDialogResult> ShowAsync(ContentDialog dialog)
    {
        if (dialog.XamlRoot is null)
        {
            return ContentDialogResult.None;
        }

        await Gate.WaitAsync();
        Interlocked.Increment(ref _openCount);
        try
        {
            return await dialog.ShowAsync();
        }
        finally
        {
            Interlocked.Decrement(ref _openCount);
            Gate.Release();
        }
    }
}
