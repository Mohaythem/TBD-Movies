using System;
using System.IO;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class MotionHelperTests
{
    private static string UiRoot =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "TBDMovies.UI"));

    [Fact]
    public void MotionHelper_RespectsAnimationsEnabled_AndUsesGpuCompositionOnly()
    {
        var source = File.ReadAllText(Path.Combine(UiRoot, "Helpers", "MotionHelper.cs"));

        Assert.Contains("UiSettings.AnimationsEnabled", source);
        Assert.Contains("ElementCompositionPreview.GetElementVisual", source);
        Assert.Contains("SetIsTranslationEnabled", source);
        Assert.Contains("AnimateHoverEnter", source);
        Assert.Contains("AnimateHoverExit", source);
        Assert.Contains("AnimatePageEntrance", source);
        Assert.Contains("AnimateDirectionalSlideIn", source);
        Assert.Contains("AnimateModalEntrance", source);
        Assert.Contains("AnimateToastEntrance", source);
        Assert.Contains("AnimatePulse", source);
        Assert.Contains("AnimateBarFill", source);
    }

    [Fact]
    public void MotionUpgrades_AreWiredAcrossCoreViews()
    {
        var mainWindow = File.ReadAllText(Path.Combine(UiRoot, "MainWindow.xaml.cs"));
        var libraryPage = File.ReadAllText(Path.Combine(UiRoot, "Views", "LibraryPage.xaml.cs"));
        var movieDetails = File.ReadAllText(Path.Combine(UiRoot, "Views", "MovieDetailsPage.xaml.cs"));
        var tvDetails = File.ReadAllText(Path.Combine(UiRoot, "Views", "TVShowDetailsPage.xaml.cs"));
        var statsPage = File.ReadAllText(Path.Combine(UiRoot, "Views", "StatsPage.xaml.cs"));

        Assert.Contains("MotionHelper.AnimatePageEntrance(page)", mainWindow);
        Assert.Contains("MotionHelper.AnimateModalEntrance(QuickSearchCard, QuickSearchBackdrop)", mainWindow);
        Assert.Contains("MotionHelper.AnimateToastEntrance(GlobalStatusInfoBar)", mainWindow);

        Assert.Contains("MotionHelper.AnimateHoverEnter", libraryPage);
        Assert.Contains("MotionHelper.AnimateHoverExit", libraryPage);

        Assert.Contains("MotionHelper.AnimatePulse(FavoriteButton)", movieDetails);
        Assert.Contains("MotionHelper.AnimatePulse(WatchlistButton)", movieDetails);
        Assert.Contains("MotionHelper.AnimatePulse(MarkWatchedSplitButton)", movieDetails);

        Assert.Contains("MotionHelper.AnimatePulse(ShowFavoriteButton)", tvDetails);
        Assert.Contains("MotionHelper.AnimatePulse(ShowWatchLaterButton)", tvDetails);
        Assert.Contains("MotionHelper.AnimateDirectionalSlideIn(EpisodesRepeater", tvDetails);

        Assert.Contains("MotionHelper.AnimateBarFill(TopGenresList)", statsPage);
        Assert.Contains("MotionHelper.AnimateStaggeredEntrance(", statsPage);

        var rainBackdrop = File.ReadAllText(Path.Combine(UiRoot, "Controls", "AmbientRainBackdrop.cs"));
        Assert.Contains("MotionHelper.IsMotionEnabled", rainBackdrop);
        Assert.Contains("SetElementChildVisual", rainBackdrop);

        var mainWindowXaml = File.ReadAllText(Path.Combine(UiRoot, "MainWindow.xaml"));
        Assert.Contains("AmbientRainBackdrop", mainWindowXaml);

        var settingsPage = File.ReadAllText(Path.Combine(UiRoot, "Views", "SettingsPage.xaml.cs"));
        Assert.Contains("AmbientRainBackdropToggle", settingsPage);
        Assert.Contains("MotionHelper.AnimateTabSlide", settingsPage);
    }
}
