using System;
using System.IO;
using TBDMovies.UI.Services;
using Xunit;

namespace TBDMovies.Tests.UI;

/// <summary>
/// Regression tests for the 2026-12-29 slice-C fixes (remaining UI
/// dialogs/controls/helpers + localization key usage). The UI project cannot
/// be referenced from the test project (WinUI), so dialog/control properties
/// are pinned in the UI sources, while PostHandoffRequestLifetime (linked
/// into this project) is tested behaviorally.
/// </summary>
public sealed class Audit20261229SliceCTests
{
    // Line endings normalized to \n so multiline source pins behave the
    // same on CRLF and LF checkouts (audit 2026-12-30 M4).
    private static string UiSource(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "src", "TBDMovies.UI");
            if (Directory.Exists(candidate))
            {
                return File.ReadAllText(Path.Combine(candidate, Path.Combine(parts))).Replace("\r\n", "\n");
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate src/TBDMovies.UI from the test output directory.");
    }

    // ---------- C-M1: diagnostic error codes never render raw ----------

    [Fact]
    public void Playback_error_codes_resolve_through_localization_fallback()
    {
        var localization = UiSource("Services", "LocalizationService.cs");
        Assert.Contains("public static string TextOrDefault(string? key, string fallbackKey)", localization, StringComparison.Ordinal);
        Assert.Contains("English.ContainsKey(key)", localization, StringComparison.Ordinal);

        var menu = UiSource("Services", "MediaCardContextMenu.cs");
        Assert.DoesNotContain("LocalizationService.Text(result.ErrorCode)", menu, StringComparison.Ordinal);
        // Audit 2026-12-30 (C-S1/C-S4): both playback sites (movie + next
        // episode) must show the localized message itself, not wrap it in
        // an exception that renders as the generic unexpected error.
        Assert.Equal(2, menu.Split("LocalizationService.TextOrDefault(result.ErrorCode, \"PlaybackFailed\")").Length - 1);
        // 4 message sites (2 playback, open-folder, duplicate list name)
        // plus the ShowErrorAsync(Exception) forwarder.
        Assert.Equal(5, menu.Split("await ShowErrorMessageAsync(owner,").Length - 1);
        Assert.DoesNotContain("new InvalidOperationException(LocalizationService.", menu, StringComparison.Ordinal);

        var pick = UiSource("Views", "TonightsPickDialog.cs");
        Assert.DoesNotContain("LocalizationService.Text(errorCode)", pick, StringComparison.Ordinal);
        Assert.Contains("LocalizationService.TextOrDefault(errorCode, \"PlaybackFailed\")", pick, StringComparison.Ordinal);
    }

    // ---------- C-M2: mutable card identity equality ----------

    [Fact]
    public void Library_card_item_uses_identity_equality()
    {
        var card = UiSource("Models", "LibraryCardItem.cs");
        Assert.Contains("public bool Equals(LibraryCardItem? other) => ReferenceEquals(this, other);", card, StringComparison.Ordinal);
        Assert.Contains("RuntimeHelpers.GetHashCode(this)", card, StringComparison.Ordinal);
    }

    // ---------- C-M3: PostHandoff cancel reentrancy (behavioral) ----------

    [Fact]
    public void PostHandoff_cancel_callback_reentering_begin_keeps_new_request_current()
    {
        using var lifetime = new PostHandoffRequestLifetime();
        var first = lifetime.Begin();
        PostHandoffRequestLifetime.Request? second = null;
        using var registration = first.Token.Register(() => second = lifetime.Begin());

        lifetime.Cancel();

        Assert.NotNull(second);
        Assert.True(second!.IsCurrent);
        Assert.False(second.Token.IsCancellationRequested);
    }

    [Fact]
    public void PostHandoff_begin_callback_reentering_cancel_does_not_deadlock_or_corrupt()
    {
        using var lifetime = new PostHandoffRequestLifetime();
        var first = lifetime.Begin();
        using var registration = first.Token.Register(() => lifetime.Cancel());

        // The callback's explicit Cancel() wins over the in-flight Begin():
        // the returned request is already invalidated, and the lifetime
        // stays usable afterwards.
        var second = lifetime.Begin();
        Assert.False(second.IsCurrent);

        var third = lifetime.Begin();
        Assert.True(third.IsCurrent);
        Assert.False(third.Token.IsCancellationRequested);
    }

    // ---------- C-M4: organization dialog cannot double-prepare ----------

    [Fact]
    public void Movie_organization_dialog_guards_double_prepare()
    {
        var dialog = UiSource("Views", "MovieOrganizationDialog.cs");
        Assert.Contains("if (_preparing) { args.Cancel = true; return; }", dialog, StringComparison.Ordinal);
        Assert.Contains("if (args.Cancel)", dialog, StringComparison.Ordinal);

        // The editor instance is reused on Back, so ShowEditorAsync itself
        // must reset the controls a successful prepare disabled — scoped to
        // that method body, not just present somewhere in the file.
        var showStart = dialog.IndexOf("ShowEditorAsync", StringComparison.Ordinal);
        var showEnd = dialog.IndexOf("ChooseFolder", showStart, StringComparison.Ordinal);
        Assert.True(showStart >= 0 && showEnd > showStart);
        var showBody = dialog[showStart..showEnd];
        Assert.Contains("_preparing = false;", showBody, StringComparison.Ordinal);
        Assert.Contains("_files.IsEnabled = _choose.IsEnabled = true;", showBody, StringComparison.Ordinal);
        Assert.Contains("_name.IsEnabled = File is not null;", showBody, StringComparison.Ordinal);
        Assert.Contains("UpdateReview();", showBody, StringComparison.Ordinal);
    }

    // ---------- C-M5: context-menu toggles re-read state at click ----------

    [Fact]
    public void Context_menu_toggles_reread_personal_state_at_click()
    {
        var menu = UiSource("Services", "MediaCardContextMenu.cs");
        Assert.Contains("AppServices.Personal.GetPersonalSnapshot(movieId).Preference == PersonalPreference.Liked", menu, StringComparison.Ordinal);
        Assert.Contains("AppServices.Personal.GetPersonalSnapshot(movieId).Watchlisted", menu, StringComparison.Ordinal);
        Assert.Contains("AppServices.Personal.GetPersonalSnapshot(movieId).Preference == PersonalPreference.Blacklisted", menu, StringComparison.Ordinal);
        Assert.Contains("AppServices.ShowPersonal.GetState(showId).IsFavorite", menu, StringComparison.Ordinal);
        Assert.Contains("AppServices.ShowPersonal.GetState(showId).WatchLater", menu, StringComparison.Ordinal);

        // Target-state semantics: the target derives from the menu-build
        // snapshot the label showed, never from negating fresh state.
        Assert.Contains("var willBeLiked = !isLiked;", menu, StringComparison.Ordinal);
        Assert.Contains("var willBeWatchlisted = !isWatchlisted;", menu, StringComparison.Ordinal);
        Assert.Contains("var willBeExcluded = !isExcluded;", menu, StringComparison.Ordinal);
        Assert.Contains("var willBeFavorite = !isFavorite;", menu, StringComparison.Ordinal);
        Assert.Contains("var willBeWatchLater = !isWatchLater;", menu, StringComparison.Ordinal);
        Assert.Contains("var added = !wasMember;", menu, StringComparison.Ordinal);
        Assert.DoesNotContain("!AppServices.ShowPersonal.GetState(showId)", menu, StringComparison.Ordinal);
    }

    // ---------- Lows: once-guards and stale-state guards ----------

    [Fact]
    public void Dialog_and_flyout_actions_are_once_guarded()
    {
        var discover = UiSource("Views", "DiscoverFeaturesDialog.cs");
        Assert.Contains("if (_actionInvoked) return;", discover, StringComparison.Ordinal);

        var rating = UiSource("Services", "RatingFlyoutHelper.cs");
        Assert.Contains("if (delivered) return;", rating, StringComparison.Ordinal);

        var diary = UiSource("Views", "WatchDiaryDialog.cs");
        Assert.Contains("_suppressKindSelection = true;", diary, StringComparison.Ordinal);
        Assert.Contains("if (entry.MediaId is not > 0 || _openedDetails)", diary, StringComparison.Ordinal);
    }

    [Fact]
    public void Add_media_to_list_render_source_pins_finally_unsuppress()
    {
        var dialog = UiSource("Views", "AddMediaToListDialog.cs");
        Assert.Contains("finally", dialog, StringComparison.Ordinal);
        Assert.Contains("_suppress = false;", dialog, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("The Dark Knight", null, 2008, "٢٠٠٨", true)]
    [InlineData("فيلم ٢٠٠٨", null, 0, "2008", true)]
    [InlineData("Unknown Year Movie", null, 0, "0", false)]
    [InlineData("The Dark Knight", null, 2008, "2008", true)]
    public void Media_title_search_folds_arabic_digits_and_ignores_missing_year(
        string title, string? canonical, int year, string query, bool expected) =>
        Assert.Equal(expected, MediaTitleSearch.Matches(title, canonical, year, query));

    [Fact]
    public void Trakt_capsule_ignores_stale_progress_after_sync_ends()
    {
        var capsule = UiSource("Controls", "TraktSyncCapsule.xaml.cs");
        Assert.Contains("!_subscribedTrakt.GetSyncState().IsSyncing", capsule, StringComparison.Ordinal);
    }
}
