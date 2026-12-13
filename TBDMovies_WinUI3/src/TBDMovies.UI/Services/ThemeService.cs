using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace TBDMovies.UI.Services;

public static class ThemeService
{
    public static AppTheme CurrentTheme { get; private set; } = AppTheme.Dark;

    public static event EventHandler? ThemeChanged;

    /// <summary>
    /// Dark resolves to the native dark element theme so every WinUI control keeps
    /// its own hover/pressed/disabled brushes instead of a bespoke palette.
    /// </summary>
    public static ElementTheme ElementTheme =>
        CurrentTheme == AppTheme.Light ? ElementTheme.Light : ElementTheme.Dark;

    public static bool UsesSlateSurface => CurrentTheme == AppTheme.Dark;

    /// <summary>
    /// Resolves a theme-aware brush from the active theme dictionary (HighContrast, Light, or Default)
    /// across Application.Current.Resources.ThemeDictionaries and MergedDictionaries before falling back
    /// to Application.Current.Resources.TryGetValue and the caller's fallback brush.
    /// </summary>
    public static Brush? ResolveThemeBrush(string resourceKey, Brush? fallback = null)
    {
        if (string.IsNullOrWhiteSpace(resourceKey))
        {
            return fallback;
        }

        var resources = Microsoft.UI.Xaml.Application.Current?.Resources;
        if (resources is null)
        {
            return fallback;
        }

        var themeKey = IsHighContrast()
            ? "HighContrast"
            : ElementTheme == ElementTheme.Light
                ? "Light"
                : "Default";

        if (TryResolveFromThemeDictionaries(resources, themeKey, resourceKey, out var themedBrush) &&
            themedBrush is not null)
        {
            return themedBrush;
        }

        if (resources.TryGetValue(resourceKey, out var directValue) && directValue is Brush directBrush)
        {
            return directBrush;
        }

        return fallback;
    }

    private static bool IsHighContrast()
    {
        try
        {
            return new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryResolveFromThemeDictionaries(
        ResourceDictionary dictionary,
        string themeKey,
        string resourceKey,
        out Brush? brush)
    {
        if (dictionary.ThemeDictionaries is { Count: > 0 } themeDictionaries)
        {
            if (TryResolveBrushFromThemeKey(themeDictionaries, themeKey, resourceKey, out brush))
            {
                return true;
            }

            if (string.Equals(themeKey, "Default", StringComparison.Ordinal) &&
                TryResolveBrushFromThemeKey(themeDictionaries, "Dark", resourceKey, out brush))
            {
                return true;
            }
        }

        if (dictionary.MergedDictionaries is { Count: > 0 } merged)
        {
            for (var i = merged.Count - 1; i >= 0; i--)
            {
                if (TryResolveFromThemeDictionaries(merged[i], themeKey, resourceKey, out brush))
                {
                    return true;
                }
            }
        }

        brush = null;
        return false;
    }

    private static bool TryResolveBrushFromThemeKey(
        IDictionary<object, object> themeDictionaries,
        string themeKey,
        string resourceKey,
        out Brush? brush)
    {
        if (themeDictionaries.TryGetValue(themeKey, out var themeObj) &&
            themeObj is ResourceDictionary themeDict &&
            themeDict.TryGetValue(resourceKey, out var value) &&
            value is Brush resolvedBrush)
        {
            brush = resolvedBrush;
            return true;
        }

        brush = null;
        return false;
    }

    /// <summary>Applies the stored theme at startup without re-writing it to the store.</summary>
    public static void Restore(AppTheme theme)
    {
        CurrentTheme = theme;
    }

    public static void SetTheme(AppTheme theme)
    {
        if (CurrentTheme == theme)
        {
            return;
        }

        CurrentTheme = theme;
        AppServices.PersistTheme(theme);
        ThemeChanged?.Invoke(null, EventArgs.Empty);
    }
}
