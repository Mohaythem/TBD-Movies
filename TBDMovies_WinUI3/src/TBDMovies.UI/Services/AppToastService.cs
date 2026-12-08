using System;
using Microsoft.UI.Xaml.Controls;

namespace TBDMovies.UI.Services;

/// <summary>
/// Routes non-blocking status notifications to the active window's global toast surface.
/// </summary>
internal static class AppToastService
{
    private static Action<string, InfoBarSeverity>? _handler;

    public static void Register(Action<string, InfoBarSeverity> handler)
    {
        _handler = handler;
    }

    public static void Unregister(Action<string, InfoBarSeverity> handler)
    {
        if (ReferenceEquals(_handler, handler))
        {
            _handler = null;
        }
    }

    public static void Show(string message, InfoBarSeverity severity = InfoBarSeverity.Success)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        _handler?.Invoke(message, severity);
    }
}
