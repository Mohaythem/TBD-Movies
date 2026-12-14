using System;
using Microsoft.UI.Xaml.Controls;

namespace TBDMovies.UI.Services;

/// <summary>
/// Routes non-blocking status notifications to the active window's global toast surface.
/// </summary>
internal static class AppToastService
{
    private static Action<string, InfoBarSeverity, string?, Action?>? _handler;
    private static Action<string>? _navigator;

    public static void Register(Action<string, InfoBarSeverity, string?, Action?> handler)
    {
        _handler = handler;
    }

    public static void Unregister(Action<string, InfoBarSeverity, string?, Action?> handler)
    {
        if (ReferenceEquals(_handler, handler))
        {
            _handler = null;
        }
    }

    public static void RegisterNavigator(Action<string> navigator)
    {
        _navigator = navigator;
    }

    public static void UnregisterNavigator(Action<string> navigator)
    {
        if (ReferenceEquals(_navigator, navigator))
        {
            _navigator = null;
        }
    }

    public static void Navigate(string destination)
    {
        if (string.IsNullOrWhiteSpace(destination))
        {
            return;
        }

        _navigator?.Invoke(destination);
    }

    public static void Show(string message, InfoBarSeverity severity = InfoBarSeverity.Success)
    {
        Show(message, severity, actionLabel: null, onAction: null);
    }

    public static void Show(string message, InfoBarSeverity severity, string? actionLabel, Action? onAction)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        _handler?.Invoke(message, severity, actionLabel, onAction);
    }
}
