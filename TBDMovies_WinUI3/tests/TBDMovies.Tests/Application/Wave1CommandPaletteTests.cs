using TBDMovies.Application.Services;
using Xunit;

namespace TBDMovies.Tests.Application;

public sealed class Wave1CommandPaletteTests
{
    [Fact]
    public void SelectTopContinueWatching_returns_top_3_in_progress_items_ordered_most_recent_first()
    {
        var now = new DateTimeOffset(2026, 6, 1, 20, 0, 0, TimeSpan.Zero);
        var items = new[]
        {
            // Valid in-progress movie (oldest of top 4)
            new CommandPaletteContinueItem(1, null, null, "Oldest In-Progress", 2020, null, null, null, @"C:\Movies\oldest.mkv", 600, 7200, now.AddHours(-6)),
            // Too short (< 10s) -> excluded
            new CommandPaletteContinueItem(2, null, null, "Just Started", 2021, null, null, null, @"C:\Movies\short.mkv", 5, 6000, now.AddMinutes(-2)),
            // Already >= 80% complete -> excluded
            new CommandPaletteContinueItem(3, null, null, "Almost Finished", 2022, null, null, null, @"C:\Movies\done.mkv", 4800, 6000, now.AddMinutes(-1)),
            // Null progress -> excluded
            new CommandPaletteContinueItem(4, null, null, "No Progress", 2023, null, null, null, @"C:\Movies\none.mkv", null, 6000, now),
            // Valid in-progress episode (#1 most recent)
            new CommandPaletteContinueItem(null, 10, 101, "Severance", 2022, 1, 4, "The You You Are", @"C:\TV\Severance\S01E04.mkv", 1245, 3000, now.AddMinutes(-5)),
            // Valid in-progress movie (#2)
            new CommandPaletteContinueItem(5, null, null, "Dune", 2021, null, null, null, @"C:\Movies\Dune.mkv", 3100, 9300, now.AddMinutes(-30)),
            // Valid in-progress episode (#3)
            new CommandPaletteContinueItem(null, 11, 202, "Andor", 2022, 1, 6, "The Eye", @"C:\TV\Andor\S01E06.mkv", 900, 3200, now.AddHours(-2)),
        };

        var top = CommandPaletteCommands.SelectTopContinueWatching(items, maxItems: 3);

        Assert.Equal(3, top.Count);
        Assert.Equal("Severance", top[0].Title);
        Assert.Equal("Dune", top[1].Title);
        Assert.Equal("Andor", top[2].Title);
        Assert.All(top, item => Assert.True(item.IsPlayable));
    }

    [Fact]
    public void FormatContinueSubtitle_includes_episode_code_and_resume_timestamp_using_invariant_formatting()
    {
        var now = DateTimeOffset.UtcNow;
        var episode = new CommandPaletteContinueItem(
            null, 10, 101, "Severance", 2022, 1, 4, "The You You Are",
            @"C:\TV\S01E04.mkv", 860, 3000, now);
        var movie = new CommandPaletteContinueItem(
            5, null, null, "Dune", 2021, null, null, null,
            @"C:\Movies\Dune.mkv", 3100, 9300, now);

        Assert.Equal(
            "Continue Watching · S01E04 · Resume (14:20)",
            CommandPaletteCommands.FormatContinueSubtitle(episode, "Continue Watching", "Resume (14:20)"));
        Assert.Equal(
            "Continue Watching · Resume (51:40)",
            CommandPaletteCommands.FormatContinueSubtitle(movie, "Continue Watching", "Resume (51:40)"));
    }

    [Fact]
    public void CanDirectPlay_allows_local_movies_episodes_and_shows_and_rejects_cloud_and_lists()
    {
        var entries = new[]
        {
            new GlobalSearchEntry(GlobalSearchEntryKind.Movie, 1, "Local Movie", null, null, 2021, "Movie", FilePaths: new[] { @"D:\Movies\Local.mkv" }),
            new GlobalSearchEntry(GlobalSearchEntryKind.Movie, 2, "Cloud Movie", null, null, 2021, "Movie", FilePaths: null),
            new GlobalSearchEntry(GlobalSearchEntryKind.Episode, 3, "Local Episode", null, null, 2022, "Episode", FilePaths: new[] { "   ", @"D:\TV\S01E01.mkv" }, ShowId: 10, SeasonNumber: 1, EpisodeNumber: 1),
            new GlobalSearchEntry(GlobalSearchEntryKind.Episode, 4, "Cloud Episode", null, null, 2022, "Episode", FilePaths: new[] { "  " }, ShowId: 10, SeasonNumber: 1, EpisodeNumber: 2),
            new GlobalSearchEntry(GlobalSearchEntryKind.Show, 5, "Local Show", null, null, 2020, "TV Show", FilePaths: new[] { @"D:\TV\Show\S01E01.mkv" }),
            new GlobalSearchEntry(GlobalSearchEntryKind.CustomList, 6, "Weekend List", null, null, null, "My Lists", FilePaths: new[] { @"D:\should-not-play.mkv" }),
        };

        Assert.True(CommandPaletteCommands.CanDirectPlay(entries[0]));
        Assert.False(CommandPaletteCommands.CanDirectPlay(entries[1]));
        Assert.True(CommandPaletteCommands.CanDirectPlay(entries[2]));
        Assert.Equal(@"D:\TV\S01E01.mkv", CommandPaletteCommands.GetPrimaryLocalFilePath(entries[2]));
        Assert.False(CommandPaletteCommands.CanDirectPlay(entries[3]));
        Assert.True(CommandPaletteCommands.CanDirectPlay(entries[4]));
        Assert.False(CommandPaletteCommands.CanDirectPlay(entries[5]));
    }

    [Theory]
    [InlineData("> Watchlist", "filter-watchlist")]
    [InlineData(">watchlist", "filter-watchlist")]
    [InlineData("> قائمة المشاهدة", "filter-watchlist")]
    [InlineData("> قائمه المشاهده", "filter-watchlist")]
    [InlineData("> Unwatched", "filter-unwatched")]
    [InlineData("> غير مشاهد", "filter-unwatched")]
    [InlineData("> Favorites", "filter-favorites")]
    [InlineData("> المفضلة", "filter-favorites")]
    [InlineData("> المفضله", "filter-favorites")]
    [InlineData("> Local", "filter-local")]
    [InlineData("> محلي", "filter-local")]
    [InlineData("> Movies", "filter-movies")]
    [InlineData("> أفلام", "filter-movies")]
    [InlineData("> افلام", "filter-movies")]
    [InlineData("> TV Shows", "filter-shows")]
    [InlineData("> مسلسلات", "filter-shows")]
    public void MatchFilterJumpCommands_matches_bilingual_english_and_arabic_queries(string query, string expectedCommandId)
    {
        var matches = CommandPaletteCommands.MatchFilterJumpCommands(query);

        Assert.NotEmpty(matches);
        Assert.Equal(expectedCommandId, matches[0].CommandId);
    }

    [Fact]
    public void MatchFilterJumpCommands_requires_command_prefix_and_returns_all_on_bare_prefix()
    {
        Assert.Empty(CommandPaletteCommands.MatchFilterJumpCommands("Watchlist"));
        Assert.Empty(CommandPaletteCommands.MatchFilterJumpCommands("أفلام"));
        Assert.Empty(CommandPaletteCommands.MatchFilterJumpCommands("Unwatched"));
        Assert.Empty(CommandPaletteCommands.MatchFilterJumpCommands("> zzz-no-such-filter"));

        var all = CommandPaletteCommands.MatchFilterJumpCommands(">");
        Assert.Equal(6, all.Count);
        Assert.Contains(all, c => c.CommandId == "filter-watchlist");
        Assert.Contains(all, c => c.CommandId == "filter-unwatched");
        Assert.Contains(all, c => c.CommandId == "filter-favorites");
        Assert.Contains(all, c => c.CommandId == "filter-local");
        Assert.Contains(all, c => c.CommandId == "filter-movies");
        Assert.Contains(all, c => c.CommandId == "filter-shows");
    }

    [Fact]
    public void FilterJumpCommands_carry_expected_LibraryNavigationFilter_and_SystemListKey_targets()
    {
        var unwatched = CommandPaletteCommands.FindFilterJumpCommand("filter-unwatched");
        Assert.NotNull(unwatched?.LibraryFilter);
        Assert.Equal(LibraryTriFilter.Exclude, unwatched!.LibraryFilter!.WatchedFilter);

        var local = CommandPaletteCommands.FindFilterJumpCommand("filter-local");
        Assert.NotNull(local?.LibraryFilter);
        Assert.Equal(LibraryTriFilter.Include, local!.LibraryFilter!.LocalFilter);

        var movies = CommandPaletteCommands.FindFilterJumpCommand("filter-movies");
        Assert.NotNull(movies?.LibraryFilter);
        Assert.Equal("movies", movies!.LibraryFilter!.MediaTypeFilter);

        var shows = CommandPaletteCommands.FindFilterJumpCommand("filter-shows");
        Assert.NotNull(shows?.LibraryFilter);
        Assert.Equal("shows", shows!.LibraryFilter!.MediaTypeFilter);

        var watchlist = CommandPaletteCommands.FindFilterJumpCommand("filter-watchlist");
        Assert.Equal("watch-later", watchlist?.SystemListKey);

        var favorites = CommandPaletteCommands.FindFilterJumpCommand("filter-favorites");
        Assert.Equal("favorites", favorites?.SystemListKey);
    }
}
