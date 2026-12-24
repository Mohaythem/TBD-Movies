using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using TBDMovies.Application.Services;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class V110UiUnificationTests
{
    private static string UiRoot =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "TBDMovies.UI"));

    [Theory]
    [InlineData("SettingsPage.xaml")]
    [InlineData("StatsPage.xaml")]
    [InlineData("CheckLibraryPage.xaml")]
    [InlineData("OperationsLogPage.xaml")]
    [InlineData("HomePage.xaml")]
    [InlineData("MovieDetailsPage.xaml")]
    [InlineData("TVShowDetailsPage.xaml")]
    public void BorderlessPages_ContainValidXml_AndZeroLegacyCardOrDividerStyles(string fileName)
    {
        var path = Path.Combine(UiRoot, "Views", fileName);
        var xaml = File.ReadAllText(path);

        // Must be well-formed XML
        var doc = XDocument.Parse(xaml);
        Assert.NotNull(doc.Root);

        // Zero legacy boxed/divider styles
        Assert.DoesNotContain("CardBorderStyle", xaml);
        Assert.DoesNotContain("DangerCardBorderStyle", xaml);
        Assert.DoesNotContain("ListSurfaceBorderStyle", xaml);
        Assert.DoesNotContain("HairlineDividerStyle", xaml);
        Assert.DoesNotContain("RowDividerStyle", xaml);
    }

    [Fact]
    public void ConnectedPosterFlight_IsNotInvokedInViews_KeepingUnifiedCalmTransitions()
    {
        var viewsDir = Path.Combine(UiRoot, "Views");
        foreach (var file in Directory.EnumerateFiles(viewsDir, "*.cs"))
        {
            var source = File.ReadAllText(file);
            Assert.DoesNotContain("PrepareConnectedPoster(", source);
            Assert.DoesNotContain("TryStartConnectedPoster(", source);
        }
    }

    [Fact]
    public void AmbientRainBackdrop_UsesFactoryCreateSpriteShape_AndSupportsRtlSideAwareness()
    {
        var backdrop = File.ReadAllText(Path.Combine(UiRoot, "Controls", "AmbientRainBackdrop.cs"));
        var mainWindow = File.ReadAllText(Path.Combine(UiRoot, "MainWindow.xaml.cs"));

        // WinUI 3 CompositionSpriteShape has no public 1-arg constructor (regression guard for CS1729)
        Assert.DoesNotContain("new CompositionSpriteShape(", backdrop);
        Assert.Contains("compositor.CreateSpriteShape(", backdrop);

        // Physical coordinate space + explicit RTL side mirroring
        Assert.Contains("FlowDirection = FlowDirection.LeftToRight;", backdrop);
        Assert.Contains("public bool IsRightToLeft", backdrop);
        Assert.Contains("AmbientRainLayer.IsRightToLeft =", mainWindow);
    }

    [Theory]
    [InlineData("LibraryPage")]
    [InlineData("MyListsPage")]
    [InlineData("StatsPage")]
    [InlineData("CheckLibraryPage")]
    [InlineData("OperationsLogPage")]
    public void LongScrollablePages_WireFloatingBackToTopButton_AndLocalizedBackToTopKey(string pageName)
    {
        var xaml = File.ReadAllText(Path.Combine(UiRoot, "Views", $"{pageName}.xaml"));
        var codeBehind = File.ReadAllText(Path.Combine(UiRoot, "Views", $"{pageName}.xaml.cs"));

        Assert.Contains("x:Name=\"ScrollToTopButton\"", xaml);
        Assert.Contains("Click=\"ScrollToTopButton_Click\"", xaml);
        Assert.Contains("ScrollToTopButton_Click", codeBehind);
        Assert.Contains("LocalizationService.Text(\"BackToTop\")", codeBehind);
    }

    [Fact]
    public void LocalizationService_HasEnglishAndArabicParity_ForBackToTop()
    {
        var loc = File.ReadAllText(Path.Combine(UiRoot, "Services", "LocalizationService.cs"));
        Assert.Contains("[\"BackToTop\"] = \"Back to top\"", loc);
        Assert.Contains("[\"BackToTop\"] = \"العودة للأعلى\"", loc);
    }

    [Fact]
    public void LibraryPage_KeepsHeaderVisibleAtZeroOffset_AndMyListsUsesResponsivePosterLayout()
    {
        var libraryCs = File.ReadAllText(Path.Combine(UiRoot, "Views", "LibraryPage.xaml.cs"));
        var myListsCs = File.ReadAllText(Path.Combine(UiRoot, "Views", "MyListsPage.xaml.cs"));
        var settingsXaml = File.ReadAllText(Path.Combine(UiRoot, "Views", "SettingsPage.xaml"));

        // Opening a recent item must scroll to 0.0 so MoviesGrid.Header stays visible
        Assert.DoesNotContain("MoviesGrid.ScrollIntoView(MoviesGrid.Items[0]", libraryCs);
        Assert.Contains("verticalOffset: 0.0", libraryCs);

        // MyListsPage must use the same responsive LibraryPosterLayout calculation as LibraryPage
        Assert.Contains("LibraryPosterLayout.Calculate(available)", myListsCs);

        // SettingsPage version & path labels stay start-aligned in Arabic RTL
        Assert.Contains("x:Name=\"AppVersionText\" HorizontalAlignment=\"Left\"", settingsXaml);
        Assert.Contains("x:Name=\"DataFolderPathText\"", settingsXaml);
        Assert.Contains("x:Name=\"InboundFolderPathText\"", settingsXaml);
    }

    [Fact]
    public void RandomPickSession_LargePool_DeterministicSeed_ProducesAllUniqueItemsPerCycle()
    {
        var items = Enumerable.Range(1, 50).ToArray();
        var rng = new Random(42);
        var session = new RandomPickSession<int>(items, rng.Next);

        // Before first Next(), ShownCount must be 0 (not TotalCount)
        Assert.Equal(0, session.ShownCount);

        var firstCycle = Enumerable.Range(0, 50).Select(_ => session.Next()).ToArray();
        Assert.Equal(50, firstCycle.Distinct().Count());
        Assert.Equal(items, firstCycle.OrderBy(x => x).ToArray());
        Assert.Equal(50, session.ShownCount);

        // Second cycle must not repeat the last element of the first cycle immediately
        var firstOfSecondCycle = session.Next();
        Assert.NotEqual(firstCycle[^1], firstOfSecondCycle);

        // After Reset(), ShownCount returns to 0
        session.Reset();
        Assert.Equal(0, session.ShownCount);
    }

    [Fact]
    public void SidecarSubtitlePlanner_FailsClosed_WhenNonNullApprovedRootsNormalizesToEmpty()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "tbd_v110_failclosed_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var srcVideo = Path.Combine(tempDir, "Movie.mkv");
            var srcSub = Path.Combine(tempDir, "Movie.en.srt");
            var dstVideo = Path.Combine(tempDir, "Movie (2024).mkv");
            File.WriteAllText(srcVideo, "v");
            File.WriteAllText(srcSub, "s");

            var planned = SidecarSubtitlePlanner.PlanSidecarMoves(srcVideo, dstVideo, new[] { "   ", "" });
            Assert.Empty(planned);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SidecarSubtitlePlanner_HandlesMultiDotVideoNamesAndCaseInsensitiveLanguages()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "tbd_v110_sidecar_" + Guid.NewGuid().ToString("N"));
        var destDir = Path.Combine(tempDir, "dest");
        Directory.CreateDirectory(tempDir);
        Directory.CreateDirectory(destDir);
        try
        {
            var srcVideo = Path.Combine(tempDir, "Dune.Part.Two.2024.1080p.mkv");
            var srcSubAr = Path.Combine(tempDir, "Dune.Part.Two.2024.1080p.AR.FORCED.srt");
            var srcSubEn = Path.Combine(tempDir, "dune.part.two.2024.1080p.en.ass");
            var unrelated = Path.Combine(tempDir, "Dune.Part.Two.2024.1080p_Extra.en.srt");
            var otherMovie = Path.Combine(tempDir, "Dune.2021.en.srt");
            File.WriteAllText(srcVideo, "v");
            File.WriteAllText(srcSubAr, "ar");
            File.WriteAllText(srcSubEn, "en");
            File.WriteAllText(unrelated, "other");
            File.WriteAllText(otherMovie, "other2");

            var dstVideo = Path.Combine(destDir, "Dune Part Two (2024).mkv");
            var planned = SidecarSubtitlePlanner.PlanSidecarMoves(srcVideo, dstVideo);

            Assert.Equal(2, planned.Count);
            Assert.Contains(planned, p =>
                string.Equals(p.SourcePath, srcSubAr, StringComparison.OrdinalIgnoreCase) &&
                p.DestinationPath.EndsWith("Dune Part Two (2024).AR.FORCED.srt", StringComparison.Ordinal));
            Assert.Contains(planned, p =>
                string.Equals(p.SourcePath, srcSubEn, StringComparison.OrdinalIgnoreCase) &&
                p.DestinationPath.EndsWith("Dune Part Two (2024).en.ass", StringComparison.Ordinal));
            Assert.DoesNotContain(planned, p =>
                string.Equals(p.SourcePath, unrelated, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
