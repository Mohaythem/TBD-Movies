using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Controls;

namespace TBDMovies.UI.Services;

/// <summary>
/// Serializes the app's ContentDialog instances. WinUI permits only one ContentDialog per XamlRoot;
/// awaiting the gate keeps a late failure or a double-click from starting a competing native dialog.
/// <para>
/// Queued dialogs count toward <see cref="IsOpen"/>: a guard that only saw the showing dialog would
/// let quick search / drop / palette open over a dialog that is about to appear. Callers whose
/// captured state goes stale while queued (destructive confirms) can pass
/// <c>maxQueueWait</c> and/or a cancellation token; a dialog that cannot be shown in time is
/// dropped and reported as <see cref="ContentDialogResult.None"/> — the safe "not confirmed"
/// answer — instead of popping up later in whatever context the user has moved to.
/// </para>
/// </summary>
internal static class ContentDialogCoordinator
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static int _openCount;
    private static int _queuedCount;

    public static bool IsOpen =>
        Volatile.Read(ref _openCount) > 0 || Volatile.Read(ref _queuedCount) > 0;

    public static Task<ContentDialogResult> ShowAsync(ContentDialog dialog) =>
        ShowAsync(dialog, maxQueueWait: null, cancellationToken: default);

    public static async Task<ContentDialogResult> ShowAsync(
        ContentDialog dialog,
        TimeSpan? maxQueueWait,
        CancellationToken cancellationToken = default)
    {
        if (dialog.XamlRoot is null || cancellationToken.IsCancellationRequested)
        {
            return ContentDialogResult.None;
        }

        Interlocked.Increment(ref _queuedCount);
        bool acquired;
        try
        {
            acquired = maxQueueWait is { } wait
                ? await Gate.WaitAsync(wait, cancellationToken)
                : await WaitIndefinitelyAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return ContentDialogResult.None;
        }
        finally
        {
            Interlocked.Decrement(ref _queuedCount);
        }

        if (!acquired)
        {
            // Waited too long behind another dialog: the state this dialog was built from is
            // stale, so drop it rather than showing it out of context.
            return ContentDialogResult.None;
        }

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

    private static async Task<bool> WaitIndefinitelyAsync(CancellationToken cancellationToken)
    {
        await Gate.WaitAsync(cancellationToken);
        return true;
    }
}
