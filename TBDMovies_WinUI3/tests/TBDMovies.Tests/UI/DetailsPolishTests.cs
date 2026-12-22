using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace TBDMovies.Tests.UI;

/// <summary>
/// Headless invariants for TV Show Details polish:
/// 1. Single-season TV shows collapse SeasonTabsScrollViewer and show the localized "Episodes" heading
///    while keeping the season metadata subtitle and season action buttons visible.
/// 2. Episode display titles deduplicate generic titles ("Episode 1", "الحلقة 1", "Ep 1", "Ep. 1", "E1", "E01", "S01E01")
///    while preserving real episode titles ("Episode 1 · Pilot").
/// </summary>
public sealed class DetailsPolishTests
{
    private static readonly XNamespace XamlNs = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace XNs = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void SingleSeason_collapses_season_tabs_and_switches_heading_to_Episodes()
    {
        var source = LoadUiSourceFile("Views", "TVShowDetailsPage.xaml.cs");

        var helper = ExtractMethodBody(source, "private void UpdateSeasonsHeadingAndTabsVisibility()");
        Assert.Contains(
            "SeasonTabsScrollViewer.Visibility = _seasonTabs.Count > 1 ? Visibility.Visible : Visibility.Collapsed;",
            helper,
            StringComparison.Ordinal);
        Assert.Contains(
            "SeasonsTitleText.Text = LocalizationService.Text(_seasonTabs.Count == 1 ? \"EpisodesHeading\" : \"Seasons\");",
            helper,
            StringComparison.Ordinal);

        var applyLocalization = ExtractMethodBody(source, "public void ApplyLocalization()");
        Assert.Contains("UpdateSeasonsHeadingAndTabsVisibility();", applyLocalization, StringComparison.Ordinal);
        Assert.DoesNotContain("SeasonsTitleText.Text = LocalizationService.Text(\"Seasons\");", applyLocalization, StringComparison.Ordinal);

        var updateSeasons = ExtractMethodBody(source, "private void UpdateSeasonsUI(IReadOnlyList<SeasonDisplayRecord> seasons)");
        Assert.Contains("UpdateSeasonsHeadingAndTabsVisibility();", updateSeasons, StringComparison.Ordinal);
        Assert.DoesNotContain("SeasonTabsScrollViewer.Visibility = Visibility.Visible;", updateSeasons, StringComparison.Ordinal);

        var selectSeason = ExtractMethodBody(source, "private void SelectSeason(int seasonNumber, bool animate = true)");
        Assert.Contains("UpdateSeasonsHeadingAndTabsVisibility();", selectSeason, StringComparison.Ordinal);
        Assert.Contains("if (_seasonTabs.Count > 1 && targetIndex >= 0)", selectSeason, StringComparison.Ordinal);
    }

    [Fact]
    public void SingleSeason_heading_row_keeps_subtitle_and_season_actions_outside_collapsible_tabs()
    {
        var xamlDoc = LoadUiXaml("Views", "TVShowDetailsPage.xaml");

        var headerGrid = xamlDoc.Descendants(XamlNs + "Grid")
            .FirstOrDefault(g => (string?)g.Attribute(XNs + "Name") == "SeasonHeaderGrid");
        Assert.NotNull(headerGrid);

        var tabsScrollViewer = xamlDoc.Descendants(XamlNs + "ScrollViewer")
            .FirstOrDefault(sv => (string?)sv.Attribute(XNs + "Name") == "SeasonTabsScrollViewer");
        Assert.NotNull(tabsScrollViewer);

        Assert.NotNull(headerGrid.Descendants(XamlNs + "TextBlock")
            .FirstOrDefault(t => (string?)t.Attribute(XNs + "Name") == "SeasonsTitleText"));
        Assert.NotNull(headerGrid.Descendants(XamlNs + "TextBlock")
            .FirstOrDefault(t => (string?)t.Attribute(XNs + "Name") == "CurrentSeasonMetaText"));
        Assert.NotNull(headerGrid.Descendants(XamlNs + "Button")
            .FirstOrDefault(b => (string?)b.Attribute(XNs + "Name") == "MarkSeasonWatchedButton"));
        Assert.NotNull(headerGrid.Descendants(XamlNs + "Button")
            .FirstOrDefault(b => (string?)b.Attribute(XNs + "Name") == "DownloadSeasonSubtitlesButton"));

        // Collapsing SeasonTabsScrollViewer must not hide heading, subtitle, or season actions.
        Assert.Null(tabsScrollViewer.Descendants(XamlNs + "TextBlock")
            .FirstOrDefault(t => (string?)t.Attribute(XNs + "Name") == "CurrentSeasonMetaText"));
        Assert.Null(tabsScrollViewer.Descendants(XamlNs + "Button")
            .FirstOrDefault(b => (string?)b.Attribute(XNs + "Name") == "MarkSeasonWatchedButton"));
        Assert.Null(tabsScrollViewer.Descendants(XamlNs + "Button")
            .FirstOrDefault(b => (string?)b.Attribute(XNs + "Name") == "DownloadSeasonSubtitlesButton"));
    }

    [Fact]
    public void Localization_defines_EpisodesHeading_and_Seasons_in_English_and_Arabic()
    {
        var english = ParseLocalizationDictionary("English");
        var arabic = ParseLocalizationDictionary("Arabic");

        Assert.Equal("Episodes", english["EpisodesHeading"]);
        Assert.Equal("الحلقات", arabic["EpisodesHeading"]);
        Assert.Equal("Seasons", english["Seasons"]);
        Assert.Equal("المواسم", arabic["Seasons"]);
    }

    [Fact]
    public void EpisodeDisplayRecord_FormattedTitle_delegates_to_ShowFormatting_deduplication()
    {
        var source = LoadUiSourceFile("Models", "ShowModels.cs");

        var formattedTitleIdx = source.IndexOf("public string FormattedTitle", StringComparison.Ordinal);
        Assert.True(formattedTitleIdx >= 0, "FormattedTitle property not found in ShowModels.cs.");
        var formattedTitleBody = ExtractBraceBlock(source, formattedTitleIdx);

        Assert.Contains(
            "ShowFormatting.FormatEpisodeDisplayTitle(epLabel, SeasonNumber, EpisodeNumber, Title)",
            formattedTitleBody,
            StringComparison.Ordinal);

        var formatMethod = ExtractMethodBody(
            source,
            "public static string FormatEpisodeDisplayTitle(string epLabel, int seasonNumber, int episodeNumber, string? title)");
        Assert.Contains("IsGenericEpisodeTitle(title, epLabel, seasonNumber, episodeNumber)", formatMethod, StringComparison.Ordinal);
        Assert.Contains("return epLabel;", formatMethod, StringComparison.Ordinal);
        Assert.Contains("return $\"{epLabel} · {title!.Trim()}\";", formatMethod, StringComparison.Ordinal);

        var genericCheck = ExtractMethodBody(
            source,
            "public static bool IsGenericEpisodeTitle(string? title, string epLabel, int seasonNumber, int episodeNumber)");
        Assert.Contains("string.IsNullOrWhiteSpace(title)", genericCheck, StringComparison.Ordinal);
        Assert.Contains("string.Equals(trimmed, epLabel, StringComparison.OrdinalIgnoreCase)", genericCheck, StringComparison.Ordinal);
        Assert.Contains("EpisodeCode(seasonNumber, episodeNumber)", genericCheck, StringComparison.Ordinal);
        Assert.Contains("episodeNumber.ToString(CultureInfo.InvariantCulture)", genericCheck, StringComparison.Ordinal);
        Assert.Contains("episodeNumber.ToString(\"00\", CultureInfo.InvariantCulture)", genericCheck, StringComparison.Ordinal);

        var genericPatterns = ExtractExpressionMethod(
            source,
            "private static bool MatchesGenericEpisodeNumber(string trimmedTitle, string numberText) =>");
        Assert.Contains("$\"Episode {numberText}\"", genericPatterns, StringComparison.Ordinal);
        Assert.Contains("$\"الحلقة {numberText}\"", genericPatterns, StringComparison.Ordinal);
        Assert.Contains("$\"Ep {numberText}\"", genericPatterns, StringComparison.Ordinal);
        Assert.Contains("$\"Ep. {numberText}\"", genericPatterns, StringComparison.Ordinal);
        Assert.Contains("$\"E{numberText}\"", genericPatterns, StringComparison.Ordinal);
        Assert.Contains("StringComparison.OrdinalIgnoreCase", genericPatterns, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Episode 1", 1, 1, null, "Episode 1")]
    [InlineData("Episode 1", 1, 1, "", "Episode 1")]
    [InlineData("Episode 1", 1, 1, "   ", "Episode 1")]
    [InlineData("Episode 1", 1, 1, "Episode 1", "Episode 1")]
    [InlineData("Episode 1", 1, 1, "episode 1", "Episode 1")]
    [InlineData("Episode 1", 1, 1, "Episode 01", "Episode 1")]
    [InlineData("Episode 1", 1, 1, "Ep 1", "Episode 1")]
    [InlineData("Episode 1", 1, 1, "Ep. 1", "Episode 1")]
    [InlineData("Episode 1", 1, 1, "E1", "Episode 1")]
    [InlineData("Episode 1", 1, 1, "E01", "Episode 1")]
    [InlineData("Episode 1", 1, 1, "S01E01", "Episode 1")]
    [InlineData("Episode 1", 1, 1, "الحلقة 1", "Episode 1")]
    [InlineData("الحلقة 1", 1, 1, "الحلقة 1", "الحلقة 1")]
    [InlineData("الحلقة 1", 1, 1, "Episode 1", "الحلقة 1")]
    [InlineData("Episode 1", 1, 1, "Pilot", "Episode 1 · Pilot")]
    [InlineData("الحلقة 1", 1, 1, "Pilot", "الحلقة 1 · Pilot")]
    [InlineData("Episode 1", 1, 1, "  Pilot  ", "Episode 1 · Pilot")]
    [InlineData("Episode 1", 1, 1, "Episode 1: The Beginning", "Episode 1 · Episode 1: The Beginning")]
    [InlineData("Episode 1", 1, 1, "Episode 2", "Episode 1 · Episode 2")]
    public void Episode_title_deduplication_contract_covers_generic_and_real_titles(
        string epLabel,
        int seasonNumber,
        int episodeNumber,
        string? rawTitle,
        string expected)
    {
        var actual = FormatEpisodeDisplayTitleContract(epLabel, seasonNumber, episodeNumber, rawTitle);
        Assert.Equal(expected, actual);
    }

    private static string FormatEpisodeDisplayTitleContract(string epLabel, int seasonNumber, int episodeNumber, string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return epLabel;
        }

        var trimmed = title.Trim();
        var episodeCode = "S" + seasonNumber.ToString("00", System.Globalization.CultureInfo.InvariantCulture) +
            "E" + episodeNumber.ToString("00", System.Globalization.CultureInfo.InvariantCulture);
        if (string.Equals(trimmed, epLabel, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, episodeCode, StringComparison.OrdinalIgnoreCase))
        {
            return epLabel;
        }

        var n = episodeNumber.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var nPadded = episodeNumber.ToString("00", System.Globalization.CultureInfo.InvariantCulture);
        bool Matches(string numberText) =>
            string.Equals(trimmed, $"Episode {numberText}", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, $"الحلقة {numberText}", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, $"Ep {numberText}", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, $"Ep. {numberText}", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, $"E{numberText}", StringComparison.OrdinalIgnoreCase);

        if (Matches(n) || (!string.Equals(n, nPadded, StringComparison.Ordinal) && Matches(nPadded)))
        {
            return epLabel;
        }

        return $"{epLabel} · {trimmed}";
    }

    private static string ExtractMethodBody(string source, string methodSignature)
    {
        var start = source.IndexOf(methodSignature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Method signature '{methodSignature}' not found.");
        return ExtractBraceBlock(source, start);
    }

    private static string ExtractBraceBlock(string source, int startIndex)
    {
        var openBrace = source.IndexOf('{', startIndex);
        Assert.True(openBrace >= 0, "Opening brace not found.");
        var depth = 1;
        for (var i = openBrace + 1; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0) return source.Substring(openBrace, i - openBrace + 1);
            }
        }
        throw new InvalidOperationException("Unclosed brace block.");
    }

    private static string ExtractExpressionMethod(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Expression method '{signature}' not found.");
        var end = source.IndexOf(';', start);
        Assert.True(end > start, $"Semicolon terminator for '{signature}' not found.");
        return source.Substring(start, end - start + 1);
    }

    private static Dictionary<string, string> ParseLocalizationDictionary(string name)
    {
        var source = LoadUiSourceFile("Services", "LocalizationService.cs");
        var startMarker = $"IReadOnlyDictionary<string, string> {name} = new Dictionary<string, string>";
        var start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Dictionary '{name}' declaration not found in LocalizationService.cs.");

        var bodyStart = source.IndexOf('{', start);
        var bodyEnd = source.IndexOf("\n    };", bodyStart, StringComparison.Ordinal);
        Assert.True(bodyEnd > bodyStart, $"Dictionary '{name}' body not terminated as expected.");
        var body = source.Substring(bodyStart, bodyEnd - bodyStart);

        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match match in Regex.Matches(
            body,
            """\[\s*"(?<key>[^"]+)"\s*\]\s*=\s*"(?<value>(?:[^"\\]|\\.)*)"\s*,"""))
        {
            entries[match.Groups["key"].Value] = match.Groups["value"].Value;
        }

        Assert.NotEmpty(entries);
        return entries;
    }

    private static string LoadUiSourceFile(params string[] relativeParts)
    {
        var path = Path.Combine(new[] { FindUiRoot() }.Concat(relativeParts).ToArray());
        Assert.True(File.Exists(path), $"Expected UI source file not found: {path}");
        return File.ReadAllText(path);
    }

    private static XDocument LoadUiXaml(params string[] relativeParts)
    {
        var path = Path.Combine(new[] { FindUiRoot() }.Concat(relativeParts).ToArray());
        Assert.True(File.Exists(path), $"Expected UI XAML file not found: {path}");
        return XDocument.Load(path);
    }

    private static string FindUiRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, "src", "TBDMovies.UI");
            if (Directory.Exists(candidate)) return candidate;
            var nested = Path.Combine(current.FullName, "TBDMovies_WinUI3", "src", "TBDMovies.UI");
            if (Directory.Exists(nested)) return nested;
            current = current.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate src/TBDMovies.UI from test base directory.");
    }
}
