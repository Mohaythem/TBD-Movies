using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace TBDMovies.Tests.UI;

/// <summary>
/// Headless guards for DESIGN.md invariants across WinUI 3 XAML and code-behind:
/// theme-resource colors (HighContrast parity), strict 2/4/8/16/24/32 spacing scale,
/// and accessible names + tooltips on icon-only buttons.
/// </summary>
public sealed class DesignSystemComplianceTests
{
    private static readonly HashSet<string> AllowedSpacingScale =
        new(StringComparer.Ordinal) { "0", "2", "4", "8", "16", "24", "32" };

    private static string FindUiRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "TBDMovies.UI");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate src/TBDMovies.UI from test base directory.");
    }

    private static IEnumerable<string> EnumeratePageAndControlXaml(string uiRoot)
    {
        var mainWindow = Path.Combine(uiRoot, "MainWindow.xaml");
        if (File.Exists(mainWindow))
        {
            yield return mainWindow;
        }

        foreach (var folder in new[] { "Views", "Controls" })
        {
            var dir = Path.Combine(uiRoot, folder);
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.EnumerateFiles(dir, "*.xaml", SearchOption.TopDirectoryOnly))
            {
                yield return file;
            }
        }
    }

    [Fact]
    public void Views_and_controls_use_theme_resources_never_hardcoded_hex_colors()
    {
        var uiRoot = FindUiRoot();
        var hexRegex = new Regex(@"#[0-9A-Fa-f]{6,8}\b", RegexOptions.Compiled);
        var violations = new List<string>();

        foreach (var file in EnumeratePageAndControlXaml(uiRoot))
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].Contains("<!--", StringComparison.Ordinal)) continue;
                var match = hexRegex.Match(lines[i]);
                if (match.Success)
                {
                    violations.Add($"{Path.GetRelativePath(uiRoot, file)}:{i + 1} ({match.Value})");
                }
            }
        }

        Assert.Empty(violations);
    }

    [Fact]
    public void Views_and_controls_follow_strict_power_of_two_spacing_scale()
    {
        var uiRoot = FindUiRoot();
        var spacingRegex = new Regex(@"\b(?:ColumnSpacing|RowSpacing|Spacing)=""(\d+)""", RegexOptions.Compiled);
        var violations = new List<string>();

        foreach (var file in EnumeratePageAndControlXaml(uiRoot))
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                foreach (Match match in spacingRegex.Matches(lines[i]))
                {
                    if (!AllowedSpacingScale.Contains(match.Groups[1].Value))
                    {
                        violations.Add($"{Path.GetRelativePath(uiRoot, file)}:{i + 1} ({match.Value})");
                    }
                }
            }
        }

        Assert.Empty(violations);
    }

    [Fact]
    public void Icon_only_buttons_declare_tooltip_and_accessible_name()
    {
        var uiRoot = FindUiRoot();
        var buttonRegex = new Regex(@"<Button\b([^>]*)>(.*?)</Button>", RegexOptions.Singleline | RegexOptions.Compiled);
        var nameRegex = new Regex(@"x:Name=""([^""]+)""", RegexOptions.Compiled);
        var violations = new List<string>();

        foreach (var file in EnumeratePageAndControlXaml(uiRoot))
        {
            var xaml = File.ReadAllText(file);
            var codeBehindPath = file + ".cs";
            var codeBehind = File.Exists(codeBehindPath) ? File.ReadAllText(codeBehindPath) : string.Empty;

            foreach (Match match in buttonRegex.Matches(xaml))
            {
                var attrs = match.Groups[1].Value;
                var body = match.Groups[2].Value;
                if ((!body.Contains("<FontIcon", StringComparison.Ordinal) && !body.Contains("<SymbolIcon", StringComparison.Ordinal))
                    || body.Contains("<TextBlock", StringComparison.Ordinal)
                    || attrs.Contains("Content=\"", StringComparison.Ordinal))
                {
                    continue;
                }

                var nameMatch = nameRegex.Match(attrs);
                var name = nameMatch.Success ? nameMatch.Groups[1].Value : null;

                var hasTooltip = attrs.Contains("ToolTipService.ToolTip", StringComparison.Ordinal)
                    || body.Contains("<ToolTipService.ToolTip>", StringComparison.Ordinal)
                    || (name is not null && codeBehind.Contains($"ToolTipService.SetToolTip({name}", StringComparison.Ordinal));

                var hasAccessibleName = attrs.Contains("AutomationProperties.Name", StringComparison.Ordinal)
                    || (name is not null && (
                        codeBehind.Contains($"AutomationProperties.SetName({name}", StringComparison.Ordinal)
                        || codeBehind.Contains($"{name}.SetValue(AutomationProperties.NameProperty", StringComparison.Ordinal)));

                if (!hasTooltip || !hasAccessibleName)
                {
                    violations.Add($"{Path.GetRelativePath(uiRoot, file)} :: {name ?? "(unnamed)"} (tooltip={hasTooltip}, name={hasAccessibleName})");
                }
            }
        }

        Assert.Empty(violations);
    }
}
