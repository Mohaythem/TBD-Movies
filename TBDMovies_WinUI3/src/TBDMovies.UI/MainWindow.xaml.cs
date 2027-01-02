using System.Diagnostics;
using System.Threading.Tasks;
using TBDMovies.Application.Diagnostics;
using TBDMovies.UI.Models;
using TBDMovies.UI.Services;
using TBDMovies.UI.Views;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using WinRT.Interop;

namespace TBDMovies.UI;

public sealed partial class MainWindow : Window
{
    private HomePage _homePage = new();
    private LibraryPage? _libraryPage;
    private MyListsPage? _myListsPage;
    private AddMediaPage? _addMediaPage;
    private CheckLibraryPage? _checkLibraryPage;
    private SettingsPage? _settingsPage;
    private OperationsLogPage? _operationsLogPage;
    private MovieDetailsPage? _movieDetailsPage;
    private TVShowDetailsPage? _showDetailsPage;
    private string _detailsReturnDestination = "library";
    private string _operationsReturnDestination = "settings";
    private AppWindow? _appWindow;
    private MinimumWindowSize? _minimumWindowSize;
    private WindowBoundsState? _lastRestoredBounds;
    private Page? _currentPage;
    private string _currentSection = "home";
    internal string ActiveSectionName => _currentSection;
    private NavigationPaneState _navigationPane = new(true);
    private long _paneOpenCallbackToken;
    private bool _isApplyingResponsiveChange;
    private readonly ResourceDictionary _slatePaletteResources = CreateSlatePaletteResources();
    private readonly Windows.UI.ViewManagement.AccessibilitySettings _accessibilitySettings = new();
    private readonly Windows.UI.ViewManagement.UISettings _uiSettings = new();
    private Storyboard? _activeTransitionStoryboard;
    private Page? _transitioningPage;
    private Storyboard? _splashStoryboard;
    private volatile bool _isClosed;
    private bool _suppressShutdownOnClose;
    private DispatcherTimer? _globalToastTimer;
    private Action? _globalToastAction;
    // Audit 2026-12-28 M10: AppToastService.Unregister compares delegates by
    // ReferenceEquals, so the exact instances registered must be kept and
    // unregistered; fresh method-group delegates never match and the closed
    // window stayed rooted by the static handler.
    private Action<string, InfoBarSeverity, string?, Action?>? _toastHandler;
    private Action<string>? _navigatorHandler;
    private bool _isPlaybackTrackingWired;

    internal void PrepareForShellRestart()
    {
        _suppressShutdownOnClose = true;
        SaveWindowBounds();
    }

    /// <summary>Audit 2026-12-28 M9: persist bounds before the replacement
    /// window is constructed (it restores them), without yet suppressing
    /// shutdown on this window.</summary>
    internal void SaveWindowBoundsForShellRestart() => SaveWindowBounds();

    /// <summary>
    /// Audit 2026-12-28 M9: shell-restart rollback. If constructing/activating
    /// the replacement window failed, this window stays the shell: shutdown
    /// on close is re-enabled and the process globals a half-built window may
    /// have claimed (dispatcher queue, toast/navigator handlers) point back
    /// here.
    /// </summary>
    internal void RestoreAsActiveShell()
    {
        _suppressShutdownOnClose = false;
        AppServices.UiDispatcherQueue = DispatcherQueue;
        if (_toastHandler is not null)
        {
            AppToastService.Register(_toastHandler);
        }
        if (_navigatorHandler is not null)
        {
            AppToastService.RegisterNavigator(_navigatorHandler);
        }
    }

    public MainWindow()
    {
        // The stored theme and language are applied before the pages are localized or themed, so the
        // shell opens the way the user left it instead of flashing the defaults first.
        // Uses isolated fast-path database query without waiting for full services initialization.
        var (theme, language) = AppServices.RestorePreferencesFast();
        ThemeService.Restore(theme);
        LocalizationService.Restore(language);

        InitializeComponent();
        var quickSearchCardShadow = new ThemeShadow();
        quickSearchCardShadow.Receivers.Add(QuickSearchBackdrop);
        quickSearchCardShadow.Receivers.Add(ShellNavigation);
        QuickSearchCard.Shadow = quickSearchCardShadow;
        QuickSearchCard.Translation = new System.Numerics.Vector3(0, 0, 24);

        var globalStatusInfoBarShadow = new ThemeShadow();
        globalStatusInfoBarShadow.Receivers.Add(ShellNavigation);
        GlobalStatusInfoBar.Shadow = globalStatusInfoBarShadow;
        GlobalStatusInfoBar.Translation = new System.Numerics.Vector3(0, 0, 24);

        _toastHandler = ShowGlobalToast;
        _navigatorHandler = NavigateFromService;
        AppToastService.Register(_toastHandler);
        AppToastService.RegisterNavigator(_navigatorHandler);
        TBDMovies.UI.Helpers.MotionHelper.AmbientRainBackdropChanged += OnAmbientRainBackdropChanged;
        ApplyAmbientRainBackdropPreference();
        var settingsShortcut = new KeyboardAccelerator
        {
            Key = (Windows.System.VirtualKey)0xBC, // VK_OEM_COMMA
            Modifiers = Windows.System.VirtualKeyModifiers.Control,
        };
        settingsShortcut.Invoked += (_, args) =>
        {
            if (ContentDialogCoordinator.IsOpen) return;
            if (StartupSplashOverlay.Visibility == Visibility.Visible || !AppServices.IsAvailable)
            {
                args.Handled = true;
                return;
            }
            CloseQuickSearch(restoreFocus: false);
            Navigate("settings");
            args.Handled = true;
        };
        RootGrid.KeyboardAccelerators.Add(settingsShortcut);

        var searchShortcut = new KeyboardAccelerator
        {
            Key = Windows.System.VirtualKey.F,
            Modifiers = Windows.System.VirtualKeyModifiers.Control,
        };
        searchShortcut.Invoked += (_, args) =>
        {
            if (ContentDialogCoordinator.IsOpen) return;
            if (StartupSplashOverlay.Visibility == Visibility.Visible || !AppServices.IsAvailable)
            {
                args.Handled = true;
                return;
            }
            if (QuickSearchOverlay.Visibility == Visibility.Visible)
            {
                QuickSearchBox.Focus(FocusState.Programmatic);
                args.Handled = true;
                return;
            }
            if (_currentPage is LibraryPage libPage)
            {
                libPage.FocusSearchBox();
                args.Handled = true;
            }
            else if (_currentPage is MyListsPage listsPage)
            {
                listsPage.FocusSearchBox();
                args.Handled = true;
            }
            else
            {
                OpenQuickSearch();
                args.Handled = true;
            }
        };
        RootGrid.KeyboardAccelerators.Add(searchShortcut);

        var quickSearchShortcut = new KeyboardAccelerator
        {
            Key = Windows.System.VirtualKey.K,
            Modifiers = Windows.System.VirtualKeyModifiers.Control,
        };
        quickSearchShortcut.Invoked += (_, args) =>
        {
            if (ContentDialogCoordinator.IsOpen) return;
            if (StartupSplashOverlay.Visibility == Visibility.Visible || !AppServices.IsAvailable)
            {
                args.Handled = true;
                return;
            }
            if (QuickSearchOverlay.Visibility == Visibility.Visible)
            {
                CloseQuickSearch();
            }
            else
            {
                OpenQuickSearch();
            }
            args.Handled = true;
        };
        RootGrid.KeyboardAccelerators.Add(quickSearchShortcut);

        var tabDestinations = new (Windows.System.VirtualKey Key, string Destination)[]
        {
            (Windows.System.VirtualKey.Number1, "home"),
            (Windows.System.VirtualKey.Number2, "library"),
            (Windows.System.VirtualKey.Number3, "lists"),
            (Windows.System.VirtualKey.Number4, "stats"),
            (Windows.System.VirtualKey.Number5, "add"),
            (Windows.System.VirtualKey.Number6, "check"),
            (Windows.System.VirtualKey.Number7, "settings"),
        };
        foreach (var (key, destination) in tabDestinations)
        {
            var navShortcut = new KeyboardAccelerator
            {
                Key = key,
                Modifiers = Windows.System.VirtualKeyModifiers.Control,
            };
            var target = destination;
            navShortcut.Invoked += (_, args) =>
            {
                if (ContentDialogCoordinator.IsOpen) return;
                if (StartupSplashOverlay.Visibility == Visibility.Visible || !AppServices.IsAvailable)
                {
                    args.Handled = true;
                    return;
                }
                CloseQuickSearch(restoreFocus: false);
                Navigate(target);
                args.Handled = true;
            };
            RootGrid.KeyboardAccelerators.Add(navShortcut);
        }

        var playShortcut = new KeyboardAccelerator
        {
            Key = Windows.System.VirtualKey.P,
            Modifiers = Windows.System.VirtualKeyModifiers.Control,
        };
        playShortcut.Invoked += (_, args) =>
        {
            if (ContentDialogCoordinator.IsOpen) return;
            if (StartupSplashOverlay.Visibility == Visibility.Visible || !AppServices.IsAvailable || QuickSearchOverlay.Visibility == Visibility.Visible)
            {
                args.Handled = true;
                return;
            }
            if (_currentPage is MovieDetailsPage movieDetails)
            {
                movieDetails.TriggerPlayFromShortcut();
                args.Handled = true;
            }
            else if (_currentPage is TVShowDetailsPage tvDetails)
            {
                tvDetails.TriggerPlayFromShortcut();
                args.Handled = true;
            }
        };
        RootGrid.KeyboardAccelerators.Add(playShortcut);

        var renameShortcut = new KeyboardAccelerator
        {
            Key = Windows.System.VirtualKey.F2,
        };
        renameShortcut.Invoked += (_, args) =>
        {
            if (ContentDialogCoordinator.IsOpen || StartupSplashOverlay.Visibility == Visibility.Visible || !AppServices.IsAvailable || QuickSearchOverlay.Visibility == Visibility.Visible)
                return;
            var focused = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(RootGrid.XamlRoot);
            if (focused is TextBox or RichEditBox or PasswordBox or AutoSuggestBox or ComboBox)
                return;
            if (_currentPage is MovieDetailsPage movieDetails)
            {
                movieDetails.TriggerRenameFromShortcut();
                args.Handled = true;
            }
            else if (_currentPage is TVShowDetailsPage tvDetails)
            {
                tvDetails.TriggerRenameFromShortcut();
                args.Handled = true;
            }
        };
        RootGrid.KeyboardAccelerators.Add(renameShortcut);

        var shortcutsOverlayShortcut = new KeyboardAccelerator
        {
            Key = (Windows.System.VirtualKey)0xBF, // VK_OEM_2 ('/' / '?')
            Modifiers = Windows.System.VirtualKeyModifiers.Control,
        };
        shortcutsOverlayShortcut.Invoked += (sender, args) =>
        {
            if (ContentDialogCoordinator.IsOpen) return;
            if (StartupSplashOverlay.Visibility == Visibility.Visible || !AppServices.IsAvailable)
            {
                args.Handled = true;
                return;
            }
            CloseQuickSearch(restoreFocus: false);
            _ = ShowKeyboardShortcutsDialogAsync();
            args.Handled = true;
        };
        RootGrid.KeyboardAccelerators.Add(shortcutsOverlayShortcut);

        RootGrid.PreviewKeyDown += (sender, e) =>
        {
            if (IsControlKey(e.Key))
            {
                if (!ContentDialogCoordinator.IsOpen && StartupSplashOverlay.Visibility != Visibility.Visible && AppServices.IsAvailable)
                {
                    SetNavShortcutBadgesVisible(true);
                }
                return;
            }
            if (e.Key == (Windows.System.VirtualKey)0xBF)
            {
                var shiftState = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift);
                var ctrlState = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control);
                var isShiftDown = (shiftState & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;
                var isCtrlDown = (ctrlState & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;
                if (isShiftDown && !isCtrlDown
                    && !ContentDialogCoordinator.IsOpen
                    && StartupSplashOverlay.Visibility != Visibility.Visible
                    && AppServices.IsAvailable
                    && QuickSearchOverlay.Visibility != Visibility.Visible)
                {
                    var focusedForHelp = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(RootGrid.XamlRoot);
                    if (focusedForHelp is not (TextBox or RichEditBox or PasswordBox or AutoSuggestBox or ComboBox))
                    {
                        _ = ShowKeyboardShortcutsDialogAsync();
                        e.Handled = true;
                        return;
                    }
                }
            }
            if (e.Key != Windows.System.VirtualKey.Back) return;
            if (ContentDialogCoordinator.IsOpen || StartupSplashOverlay.Visibility == Visibility.Visible || !AppServices.IsAvailable) return;
            var focused = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(RootGrid.XamlRoot);
            if (focused is TextBox or RichEditBox or PasswordBox or AutoSuggestBox or ComboBox) return;
            if (GoBack()) e.Handled = true;
        };
        RootGrid.PreviewKeyUp += (_, e) =>
        {
            if (IsControlKey(e.Key))
            {
                SetNavShortcutBadgesVisible(false);
            }
        };
        Activated += OnWindowActivated;
        _navigationPane = new NavigationPaneState(AppSettingsStore.ReadWideNavigationPaneOpen());
        AppServices.UiDispatcherQueue = this.DispatcherQueue;
        _uiSettings.ColorValuesChanged += OnSystemColorsChanged;
        ConfigureNativeWindow();
        HostPages();
        WireNavigation();
        ShellNavigation.SizeChanged += ShellNavigation_SizeChanged;
        _paneOpenCallbackToken = ShellNavigation.RegisterPropertyChangedCallback(
            NavigationView.IsPaneOpenProperty, ShellNavigation_IsPaneOpenChanged);
        LocalizationService.LanguageChanged += OnLanguageChanged;
        ThemeService.ThemeChanged += OnThemeChanged;
        ApplyTheme();
        ApplyLocalization();

        // The pages are field initializers, so they were constructed - and localized - before the
        // stored language was restored above. Re-localizing them here is what makes a shell that
        // starts in Arabic actually open in Arabic instead of English text inside a mirrored shell.
        LocalizeViews();

        // Lock navigation controls while background initialization is in flight
        ShellNavigation.IsEnabled = false;

        // The composition root owns the journal store's long-lived SQLite connection. Closing the
        // shell is this app's shutdown - it is the only window - so that is where the stack is closed
        // and the write-ahead log gets check-pointed.
        Closed += OnWindowClosed;
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _isClosed = true;
        // Hand the startup update-check claim back synchronously if this window's check never
        // produced a definitive result, so the replacement shell window (language switch) can
        // schedule its own instead of being blocked by a cancelled check. Bumping the
        // generation stops the old background task from clearing the new window's claim.
        if (!_myStartupCheckDefinitive &&
            _myStartupCheckGeneration != 0 &&
            System.Threading.Volatile.Read(ref _startupUpdateCheckGeneration) == _myStartupCheckGeneration)
        {
            System.Threading.Interlocked.Increment(ref _startupUpdateCheckGeneration);
            System.Threading.Interlocked.Exchange(ref _startupUpdateCheckClaimed, 0);
        }
        var updateCts = _updateCheckCts;
        _updateCheckCts = null;
        if (updateCts is not null)
        {
            try { updateCts.Cancel(); } catch { }
            updateCts.Dispose();
        }
        Closed -= OnWindowClosed;
        Activated -= OnWindowActivated;
        if (_toastHandler is not null)
        {
            AppToastService.Unregister(_toastHandler);
        }
        if (_navigatorHandler is not null)
        {
            AppToastService.UnregisterNavigator(_navigatorHandler);
        }
        // Audit 2026-12-28 L9/L10: stop the toast timer and reset the static
        // palette flag so a shell-restarted window does not inherit them.
        _globalToastTimer?.Stop();
        _globalToastTimer = null;
        _globalToastAction = null;
        IsQuickSearchVisible = false;
        TBDMovies.UI.Helpers.MotionHelper.AmbientRainBackdropChanged -= OnAmbientRainBackdropChanged;
        UnwirePlaybackTracking();
        if (!_suppressShutdownOnClose)
        {
            SaveWindowBounds();
        }
        if (_appWindow is not null)
        {
            _appWindow.Changed -= OnAppWindowChanged;
        }
        _minimumWindowSize?.Dispose();
        ShellNavigation.SizeChanged -= ShellNavigation_SizeChanged;
        ShellNavigation.UnregisterPropertyChangedCallback(NavigationView.IsPaneOpenProperty, _paneOpenCallbackToken);
        LocalizationService.LanguageChanged -= OnLanguageChanged;
        ThemeService.ThemeChanged -= OnThemeChanged;
        _uiSettings.ColorValuesChanged -= OnSystemColorsChanged;
        _activeTransitionStoryboard?.Stop();
        _activeTransitionStoryboard = null;
        _transitioningPage = null;
        _splashStoryboard?.Stop();
        _splashStoryboard = null;
        if (!_suppressShutdownOnClose)
        {
            AppServices.Shutdown();
        }
    }

    /// <summary>
    /// Awaits background service and database initialization, hydrates the home page,
    /// dismisses the startup splash overlay with a smooth micro-fade, unlocks navigation,
    /// and records precision telemetry.
    /// </summary>
    public async Task CompleteStartupAsync(Task initServicesTask)
    {
        var splashStopwatch = Stopwatch.StartNew();
        var servicesSw = Stopwatch.StartNew();

        try
        {
            // 1. Force the UI thread to yield to the WinUI 3 message pump so that the compositor
            //    measures, arranges, and renders the initial splash frame (icon, title, progress bar)
            //    before any synchronous data hydration takes place.
            await Task.Delay(30);
            if (_isClosed) return;

            // 2. Await background database migrations and services wiring
            await initServicesTask;
            if (_isClosed) return;
            servicesSw.Stop();

            // The ctor applied the Ambient Rain preference before services were
            // ready (defaulting to enabled); re-apply now that the stored
            // preference can actually be read, so "off" survives a restart.
            // A settings-read failure must never abort startup navigation
            // below (blank shell) — fall back to the default (enabled).
            try
            {
                ApplyAmbientRainBackdropPreference();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Startup] Ambient Rain preference re-apply failed, defaulting to enabled: {ex.Message}");
                if (AmbientRainLayer is not null)
                {
                    // Set the RTL side too: the preference method sets it after the settings
                    // read that just threw, so without this the backdrop activates mirrored
                    // for the wrong language direction.
                    AmbientRainLayer.IsRightToLeft = LocalizationService.FlowDirection == FlowDirection.RightToLeft;
                    AmbientRainLayer.IsActive = true;
                }
            }

            // 3. Hydrate Home Page while StartupSplashOverlay remains visible on top (Z-order)
            var homeSw = Stopwatch.StartNew();
            Navigate("home");
            homeSw.Stop();
            if (_isClosed) return;

            WirePlaybackTracking();

            // 4. Perceptual threshold: Ensure splash is visible for at least 700ms total from window
            //    activation to allow comfortable perception of branding and indeterminate progress.
            if (_uiSettings.AnimationsEnabled)
            {
                const int MinSplashDwellMs = 700;
                var elapsed = splashStopwatch.ElapsedMilliseconds;
                if (elapsed < MinSplashDwellMs)
                {
                    await Task.Delay((int)(MinSplashDwellMs - elapsed));
                    if (_isClosed) return;
                }
            }

            // 5. Smooth micro fade-out transition matching Fluent design system
            await DismissSplashAsync();

            // 6. Record segmented precision telemetry
            StartupTelemetry.Complete(servicesSw.ElapsedMilliseconds, homeSw.ElapsedMilliseconds);

            // 7. Quietly check GitHub Releases for updates once per session (5s delayed, 24h throttled)
            ScheduleStartupUpdateCheck();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Startup] Error during startup sequence: {ex}");
            SecurityDiagnostics.Record("MainWindow.CompleteStartup", ex, AppServices.DataFolder);
            if (!_isClosed)
            {
                // Never leave the user on a splash (or a blank shell) with no explanation.
                // If services never came up the app cannot load the library, so the dialog
                // is fatal; a later-stage failure with services available only warns.
                var fatal = !AppServices.IsAvailable;
                await ShowStartupErrorAsync(fatal);
                if (fatal && !_isClosed)
                {
                    Close();
                }
            }
        }
        finally
        {
            // Absolute defensive invariant: never leave navigation locked or splash blocking if window is active
            if (!_isClosed)
            {
                StartupSplashOverlay.Visibility = Visibility.Collapsed;
                StartupSplashOverlay.Opacity = 0.0;
                ShellNavigation.IsEnabled = true;
                if (_currentPage is not null)
                {
                    _currentPage.Opacity = 1.0;
                }
            }
        }
    }

    private async Task ShowStartupErrorAsync(bool fatal)
    {
        try
        {
            var xamlRoot = Content?.XamlRoot ?? RootGrid.XamlRoot;
            if (xamlRoot is null)
            {
                return;
            }

            var dialog = new ContentDialog
            {
                XamlRoot = xamlRoot,
                RequestedTheme = ThemeService.ElementTheme,
                FlowDirection = LocalizationService.FlowDirection,
                Title = LocalizationService.Text("StartupFailedTitle"),
                Content = LocalizationService.Text(fatal ? "StartupFailedBody" : "StartupWarningBody"),
                PrimaryButtonText = LocalizationService.Text(fatal ? "StartupFailedExit" : "Close"),
                DefaultButton = ContentDialogButton.Primary,
            };
            await ContentDialogCoordinator.ShowAsync(dialog);
        }
        catch (Exception dialogError)
        {
            // The error surface itself must never take the shell down with it.
            System.Diagnostics.Debug.WriteLine($"[Startup] Startup error dialog failed: {dialogError.Message}");
        }
    }

    private async Task DismissSplashAsync()
    {
        if (_isClosed) return;

        if (!_uiSettings.AnimationsEnabled)
        {
            StartupSplashOverlay.Visibility = Visibility.Collapsed;
            StartupSplashOverlay.Opacity = 0.0;
            ShellNavigation.IsEnabled = true;
            return;
        }

        var tcs = new TaskCompletionSource();
        var storyboard = new Storyboard();
        var fadeAnim = new DoubleAnimation
        {
            From = 1.0,
            To = 0.0,
            Duration = new Duration(TimeSpan.FromMilliseconds(200)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        Storyboard.SetTarget(fadeAnim, StartupSplashOverlay);
        Storyboard.SetTargetProperty(fadeAnim, "Opacity");
        storyboard.Children.Add(fadeAnim);

        storyboard.Completed += (_, _) =>
        {
            if (!_isClosed)
            {
                StartupSplashOverlay.Visibility = Visibility.Collapsed;
                StartupSplashOverlay.Opacity = 0.0;
                ShellNavigation.IsEnabled = true;
            }
            _splashStoryboard = null;
            tcs.TrySetResult();
        };

        _splashStoryboard = storyboard;
        try
        {
            storyboard.Begin();
            await Task.WhenAny(tcs.Task, Task.Delay(350));
        }
        catch
        {
            if (!_isClosed)
            {
                StartupSplashOverlay.Visibility = Visibility.Collapsed;
                StartupSplashOverlay.Opacity = 0.0;
                ShellNavigation.IsEnabled = true;
            }
            _splashStoryboard = null;
        }
    }

    /// <summary>
    /// Only the home page is parented at startup. Other pages are demand-instantiated, parented, and
    /// localized when first navigated to, and stay parented thereafter. Navigation only flips Visibility,
    /// so every page keeps its scroll offset, selected tab and typed search text across navigation.
    /// </summary>
    private void HostPages()
    {
        _homePage.Visibility = Visibility.Collapsed;
        ContentHost.Children.Add(_homePage);
    }

    private TPage HostLazyPage<TPage>(TPage page) where TPage : Page, ILocalizableView
    {
        page.Visibility = Visibility.Collapsed;
        ContentHost.Children.Add(page);
        page.ApplyLocalization();
        return page;
    }

    private LibraryPage GetLibraryPage()
    {
        if (_libraryPage is null)
        {
            _libraryPage = new LibraryPage();
            _libraryPage.MovieSelected += OpenMovie;
            _libraryPage.ShowSelected += OpenShow;
            HostLazyPage(_libraryPage);
        }
        return _libraryPage;
    }

    private MyListsPage GetMyListsPage()
    {
        if (_myListsPage is null)
        {
            _myListsPage = new MyListsPage();
            _myListsPage.MovieSelected += OpenMovie;
            _myListsPage.ShowSelected += OpenShow;
            HostLazyPage(_myListsPage);
        }
        return _myListsPage;
    }

    private StatsPage? _statsPage;

    private StatsPage GetStatsPage()
    {
        if (_statsPage is null)
        {
            _statsPage = new StatsPage();
            _statsPage.CheckLibraryRequested += (_, _) => Navigate("check");
            _statsPage.MovieReviewRequested += OpenMovieForReview;
            _statsPage.ShowReviewRequested += OpenShowForReview;
            _statsPage.LibraryFilterRequested += OpenLibraryWithFilter;
            HostLazyPage(_statsPage);
        }
        return _statsPage;
    }

    private AddMediaPage GetAddMediaPage()
    {
        if (_addMediaPage is null)
        {
            _addMediaPage = new AddMediaPage();
            _addMediaPage.MediaRegistered += (_, _) =>
            {
                InvalidateQuickSearchCache();
                _libraryPage?.ReconcileCatalogChanges();
                _homePage.Activate();
            };
            HostLazyPage(_addMediaPage);
        }
        return _addMediaPage;
    }

    private CheckLibraryPage GetCheckLibraryPage()
    {
        if (_checkLibraryPage is null)
        {
            _checkLibraryPage = new CheckLibraryPage();
            _checkLibraryPage.MovieReviewRequested += OpenMovieForReview;
            _checkLibraryPage.ShowReviewRequested += OpenShowForReview;
            _checkLibraryPage.MediaRegistered += (_, _) =>
            {
                InvalidateQuickSearchCache();
                _libraryPage?.ReconcileCatalogChanges();
                _homePage.Activate();
            };
            HostLazyPage(_checkLibraryPage);
        }
        return _checkLibraryPage;
    }

    private SettingsPage GetSettingsPage()
    {
        if (_settingsPage is null)
        {
            _settingsPage = new SettingsPage();
            _settingsPage.OperationsLogRequested += (_, _) => Navigate("operations");
            _settingsPage.ScanFolderRequested += (_, path) => _ = ScanMediaFolderAsync(path);
            _settingsPage.UpdateInstallRequested += (_, release) => _ = StartUpdateInstallDialogAsync(release);
            _settingsPage.AutoCheckUpdatesEnabled += (_, _) => ScheduleStartupUpdateCheck();
            _settingsPage.LibraryDataChanged += (_, _) =>
            {
                InvalidateQuickSearchCache();
                _libraryPage?.InvalidateCatalog();
                if (ReferenceEquals(_currentPage, _libraryPage))
                {
                    _libraryPage?.Activate();
                }
                _homePage.Activate();
                if (ReferenceEquals(_currentPage, _myListsPage))
                {
                    _myListsPage?.Activate();
                }
            };
            HostLazyPage(_settingsPage);
        }
        return _settingsPage;
    }

    private async Task ScanMediaFolderAsync(string path)
    {
        try
        {
            var addMediaPage = GetAddMediaPage();
            addMediaPage.SuppressNextAutoScan();
            Navigate("add");
            await addMediaPage.ScanFolderPathAsync(path);
        }
        catch (Exception ex)
        {
            SecurityDiagnostics.Record("MainWindow.ScanMediaFolderAsync", ex, AppServices.DataFolder);
        }
    }

    private OperationsLogPage GetOperationsLogPage()
    {
        if (_operationsLogPage is null)
        {
            _operationsLogPage = new OperationsLogPage();
            _operationsLogPage.BackRequested += (_, _) => Navigate(_operationsReturnDestination);
            _operationsLogPage.LibraryDataChanged += (_, _) =>
            {
                InvalidateQuickSearchCache();
                _libraryPage?.InvalidateCatalog();
                if (ReferenceEquals(_currentPage, _libraryPage))
                {
                    _libraryPage?.Activate();
                }
                _homePage.Activate();
                if (ReferenceEquals(_currentPage, _myListsPage))
                {
                    _myListsPage?.Activate();
                }
            };
            HostLazyPage(_operationsLogPage);
        }
        return _operationsLogPage;
    }

    private MovieDetailsPage GetMovieDetailsPage()
    {
        if (_movieDetailsPage is null)
        {
            _movieDetailsPage = new MovieDetailsPage();
            _movieDetailsPage.BackRequested += (_, _) => Navigate(_detailsReturnDestination);
            _movieDetailsPage.MediaPathChanged += (_, _) =>
            {
                if (_libraryPage is not null && _movieDetailsPage.CurrentMovieId is int id && id > 0)
                {
                    _libraryPage.PatchMovieFileChanged(id);
                }
                else
                {
                    _libraryPage?.InvalidateCatalog();
                }
            };
            _movieDetailsPage.ShowRequested += OpenShowById;
            _movieDetailsPage.MovieSelected += OpenMovie;
            _movieDetailsPage.GenreRequested += OpenLibraryWithGenre;
            _movieDetailsPage.YearRequested += OpenLibraryWithYear;
            HostLazyPage(_movieDetailsPage);
        }
        return _movieDetailsPage;
    }

    private TVShowDetailsPage GetShowDetailsPage()
    {
        if (_showDetailsPage is null)
        {
            _showDetailsPage = new TVShowDetailsPage();
            _showDetailsPage.BackRequested += (_, _) => Navigate(_detailsReturnDestination);
            _showDetailsPage.GenreRequested += OpenLibraryWithGenre;
            _showDetailsPage.YearRequested += OpenLibraryWithYear;
            HostLazyPage(_showDetailsPage);
        }
        return _showDetailsPage;
    }

    private void OpenLibraryWithGenre(object? sender, string genre)
    {
        if (string.IsNullOrWhiteSpace(genre)) return;
        GetLibraryPage().ApplyGenreFilter(genre);
        Navigate("library");
    }

    private void OpenLibraryWithYear(object? sender, int year)
    {
        if (year <= 0) return;
        GetLibraryPage().ApplyYearFilter(year);
        Navigate("library");
    }

    private void OpenLibraryWithFilter(object? sender, TBDMovies.Application.Services.LibraryNavigationFilter filter)
    {
        if (filter is null) return;
        GetLibraryPage().ApplyNavigationFilter(filter);
        Navigate("library");
    }

    private void ConfigureNativeWindow()
    {
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarDragRegion);

        if (MicaController.IsSupported())
        {
            this.SystemBackdrop = new MicaBackdrop
            {
                Kind = MicaKind.BaseAlt
            };
        }

        var windowHandle = WindowNative.GetWindowHandle(this);
        WindowHandle = windowHandle;
        var windowId = Win32Interop.GetWindowIdFromWindow(windowHandle);
        _appWindow = AppWindow.GetFromWindowId(windowId);
        _minimumWindowSize = new MinimumWindowSize(windowHandle);
        var minimum = _minimumWindowSize.MinimumOuterSize;
        RestoreWindowBounds(minimum.Width, minimum.Height);
        _appWindow.Changed += OnAppWindowChanged;
    }

    private void RestoreWindowBounds(int minWidth, int minHeight)
    {
        if (_appWindow is null) return;
        var saved = StartupPreferences.ReadWindowBoundsFast(AppServices.DataFolder);
        if (saved is not null)
        {
            var targetRect = new Windows.Graphics.RectInt32(saved.X, saved.Y, saved.Width, saved.Height);
            var displayArea = DisplayArea.GetFromRect(targetRect, DisplayAreaFallback.Nearest);
            var work = displayArea.WorkArea;
            var clamped = WindowBoundsPreference.ClampToWorkArea(
                saved, minWidth, minHeight, work.X, work.Y, work.Width, work.Height);

            _appWindow.MoveAndResize(new Windows.Graphics.RectInt32(
                clamped.X, clamped.Y, clamped.Width, clamped.Height));
            _lastRestoredBounds = clamped;

            if (saved.IsMaximized && _appWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.Maximize();
            }
        }
        else
        {
            var defaultW = Math.Max(1360, minWidth);
            var defaultH = Math.Max(860, minHeight);
            _appWindow.Resize(new Windows.Graphics.SizeInt32(defaultW, defaultH));
            _lastRestoredBounds = new WindowBoundsState(_appWindow.Position.X, _appWindow.Position.Y, defaultW, defaultH, false);
        }
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_isClosed || (!args.DidPositionChange && !args.DidSizeChange)) return;
        if (sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored } &&
            sender.Size.Width >= 400 && sender.Size.Height >= 300)
        {
            _lastRestoredBounds = new WindowBoundsState(
                sender.Position.X, sender.Position.Y, sender.Size.Width, sender.Size.Height, false);
        }
    }

    private void SaveWindowBounds()
    {
        if (_appWindow is null || !AppServices.IsAvailable) return;
        try
        {
            var isMaximized = (_appWindow.Presenter as OverlappedPresenter)?.State == OverlappedPresenterState.Maximized;
            WindowBoundsState? toSave = !isMaximized && _appWindow.Size.Width >= 400 && _appWindow.Size.Height >= 300
                ? new WindowBoundsState(_appWindow.Position.X, _appWindow.Position.Y, _appWindow.Size.Width, _appWindow.Size.Height, false)
                : _lastRestoredBounds is not null
                    ? _lastRestoredBounds with { IsMaximized = isMaximized }
                    : null;
            if (toSave is not null)
            {
                AppSettingsStore.WriteWindowBounds(toSave);
            }
        }
        catch { }
    }

    /// <summary>
    /// The shell window's handle. A WinRT file or folder picker has no owner window in an unpackaged
    /// app, so it has to be initialized with one before it can be shown.
    /// </summary>
    internal static nint WindowHandle { get; private set; }

    private void WireNavigation()
    {
        _homePage.MovieSelected += OpenMovie;
        _homePage.ShowSelected += OpenShow;
        _homePage.LibraryRequested += (_, _) => Navigate("library");
        _homePage.ActivityListRequested += (_, key) =>
        {
            Navigate("lists");
            GetMyListsPage().SelectSystemList(key);
        };
    }

    /// <summary>
    /// Details are always re-read from the catalog by id: the card that was clicked carries only what
    /// a card shows, and the stored preference or watch history may have changed since it was built.
    /// </summary>
    private void OpenMovie(object? sender, MovieRecord movie)
    {
        if (!ReferenceEquals(sender, _movieDetailsPage))
        {
            _detailsReturnDestination = ReturnDestinationFor(sender);
        }
        var detailsPage = GetMovieDetailsPage();
        detailsPage.SetReturnDestination(_detailsReturnDestination);
        if (movie.Id > 0)
        {
            detailsPage.LoadMovie(movie.Id);
        }
        else
        {
            detailsPage.LoadCloudMovie(movie);
        }
        Navigate("details");
        if (movie.Id > 0 && ReferenceEquals(sender, _libraryPage) && detailsPage.IsLoadedSuccessfully)
            RecordLibraryActivity(() => _libraryPage?.RecordMovieOpened(movie.Id));
    }

    private void OpenShow(object? sender, TVShowRecord show)
    {
        _detailsReturnDestination = ReturnDestinationFor(sender);
        var detailsPage = GetShowDetailsPage();
        detailsPage.SetReturnDestination(_detailsReturnDestination);
        if (show.Id > 0)
        {
            detailsPage.LoadShow(show.Id);
        }
        else
        {
            detailsPage.LoadCloudShow(show);
        }
        Navigate("show");
        if (show.Id > 0 && ReferenceEquals(sender, _libraryPage) && detailsPage.IsLoadedSuccessfully)
            RecordLibraryActivity(() => _libraryPage?.RecordShowOpened(show.Id));
    }

    private void RecordLibraryActivity(Action record)
    {
        try { record(); }
        catch (Exception)
        {
            _libraryPage?.InvalidateCatalog();
            _ = ShowActivityWarningAsync();
        }
    }

    private async System.Threading.Tasks.Task ShowActivityWarningAsync()
    {
        try
        {
            await ContentDialogCoordinator.ShowAsync(new ContentDialog
            {
                XamlRoot = _currentPage?.XamlRoot,
                RequestedTheme = ThemeService.ElementTheme,
                FlowDirection = LocalizationService.FlowDirection,
                Title = LocalizationService.Text("SortRecent"),
                Content = LocalizationService.Text("RecentSaveFailed"),
                CloseButtonText = LocalizationService.Text("Close"),
            });
        }
        catch (Exception) { /* The window can close before the queued warning is shown. */ }
    }

    /// <summary>
    /// Opens a show by id after a manual "Move to series" repair. Back returns to wherever the movie was
    /// opened from, since that is the return destination already in effect.
    /// </summary>
    private void OpenShowById(object? sender, int showId)
    {
        if (sender is string origin)
        {
            _detailsReturnDestination = origin;
        }
        var detailsPage = GetShowDetailsPage();
        detailsPage.SetReturnDestination(_detailsReturnDestination);
        detailsPage.LoadShow(showId);
        Navigate("show");
    }

    /// <summary>
    /// Opens a movie's details from a Check Library metadata-issue row so the user can review and rematch
    /// its metadata. Back returns to Check Library, since that is where the review was started.
    /// </summary>
    private void OpenMovieForReview(object? sender, int movieId)
    {
        var returnDestination = ReturnDestinationFor(sender);
        _detailsReturnDestination = returnDestination;
        var detailsPage = GetMovieDetailsPage();
        detailsPage.SetReturnDestination(returnDestination);
        detailsPage.LoadMovie(movieId);
        Navigate("details");
    }

    private void OpenShowForReview(object? sender, int showId)
    {
        var returnDestination = ReturnDestinationFor(sender);
        _detailsReturnDestination = returnDestination;
        var detailsPage = GetShowDetailsPage();
        detailsPage.SetReturnDestination(returnDestination);
        detailsPage.LoadShow(showId);
        Navigate("show");
    }

    private string ReturnDestinationFor(object? sender) => sender switch
    {
        _ when ReferenceEquals(sender, _homePage) => "home",
        _ when ReferenceEquals(sender, _myListsPage) => "lists",
        _ when ReferenceEquals(sender, _statsPage) => "stats",
        _ when ReferenceEquals(sender, _checkLibraryPage) => "check",
        _ => "library",
    };

    /// <summary>
    /// Sidebar navigation is driven by ItemInvoked, not SelectionChanged: SelectionChanged does not fire
    /// when the user clicks the item that is already selected, which is exactly the case when a detail
    /// page keeps its origin section (Home / Library / My Lists) highlighted. ItemInvoked fires on every
    /// click, so pressing Home from a movie or show always navigates to Home.
    /// </summary>
    private void ShellNavigation_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer?.Tag is string destination)
        {
            if (destination == "discover-features")
            {
                _ = ShowDiscoverFeaturesDialogAsync();
                return;
            }
            if (destination == "quick-search")
            {
                if (StartupSplashOverlay.Visibility != Visibility.Visible && AppServices.IsAvailable)
                {
                    OpenQuickSearch();
                }
                return;
            }
            Navigate(destination);
        }
    }

    /// <summary>
    /// Esc is the keyboard Back. It runs the same navigation as the visible Back action for the current
    /// inner page, and returns false on a root page so the key is left unhandled (the window never
    /// closes on Esc). Transient controls (dialogs, flyouts, menus, pickers) handle Esc themselves and
    /// this accelerator is not invoked while one of them owns the key.
    /// </summary>
    private void EscAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (ContentDialogCoordinator.IsOpen)
        {
            return;
        }

        if (StartupSplashOverlay.Visibility == Visibility.Visible || !AppServices.IsAvailable)
        {
            args.Handled = true;
            return;
        }

        if (QuickSearchOverlay.Visibility == Visibility.Visible)
        {
            CloseQuickSearch();
            args.Handled = true;
            return;
        }

        if (_currentPage is LibraryPage { SelectedCount: > 0 } libraryPage)
        {
            libraryPage.ClearSelection();
            args.Handled = true;
            return;
        }

        // Dismiss temporary navigation before applying the existing page Back rule.
        if (_navigationPane.ShouldDismissOverlay(ShellNavigation.IsPaneOpen))
        {
            ShellNavigation.IsPaneOpen = false;
            args.Handled = true;
            return;
        }

        args.Handled = GoBack();
    }

    private void ShellNavigation_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        // XAML sizes are client DIPs. Only zone transitions change the native pane state.
        if (!_navigationPane.TryResize(args.NewSize.Width, out var isPaneOpen))
        {
            return;
        }

        _isApplyingResponsiveChange = true;
        try
        {
            ShellNavigation.PaneDisplayMode = _navigationPane.Zone switch
            {
                NavigationZone.Wide => NavigationViewPaneDisplayMode.Left,
                NavigationZone.Medium => NavigationViewPaneDisplayMode.LeftCompact,
                _ => NavigationViewPaneDisplayMode.LeftMinimal,
            };
            ShellNavigation.IsPaneOpen = isPaneOpen;
        }
        finally
        {
            _isApplyingResponsiveChange = false;
        }
    }

    private void ShellNavigation_IsPaneOpenChanged(DependencyObject sender, DependencyProperty property)
    {
        if (ShellNavigation.PaneDisplayMode == NavigationViewPaneDisplayMode.Left
            && _navigationPane.RememberWidePreference(ShellNavigation.ActualWidth,
                ShellNavigation.IsPaneOpen, _isApplyingResponsiveChange))
        {
            AppSettingsStore.WriteWideNavigationPaneOpen(_navigationPane.WidePaneOpen);
        }
    }

    /// <summary>
    /// The single Back rule shared by the visible Back button and Esc: a detail page returns to the
    /// section it was opened from, the operations log returns to Settings, and a root page has no back
    /// destination (returns false).
    /// </summary>
    private bool GoBack()
    {
        if (QuickSearchOverlay.Visibility == Visibility.Visible)
        {
            CloseQuickSearch();
            return true;
        }
        switch (_currentPage)
        {
            case MovieDetailsPage:
            case TVShowDetailsPage:
                Navigate(_detailsReturnDestination);
                return true;
            case OperationsLogPage:
                Navigate(_operationsReturnDestination);
                return true;
            default:
                return false;
        }
    }

    private void OnAmbientRainBackdropChanged(object? sender, bool enabled)
    {
        if (AmbientRainLayer is not null)
        {
            AmbientRainLayer.IsActive = enabled;
        }
    }

    private void ApplyAmbientRainBackdropPreference()
    {
        if (AmbientRainLayer is null) return;
        // RTL side first: if the settings read below throws, the caller's catch activates
        // the backdrop with the correct side already in place.
        AmbientRainLayer.IsRightToLeft = LocalizationService.FlowDirection == FlowDirection.RightToLeft;
        var enabled = true;
        if (AppServices.IsAvailable)
        {
            var raw = AppServices.SettingsStore.Get(TBDMovies.Application.Configuration.SettingsKeys.AmbientRainBackdrop);
            enabled = !string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase);
        }
        AmbientRainLayer.IsActive = enabled;
    }

    private void Navigate(string destination)
    {
        string? settingsIntegrationTarget = null;
        string? settingsTabTarget = null;
        string? checkTabTarget = null;
        if (destination == "settings:trakt")
        {
            settingsIntegrationTarget = "trakt";
            destination = "settings";
        }
        else if (destination == "settings:subdl")
        {
            settingsIntegrationTarget = "subdl";
            destination = "settings";
        }
        else if (destination is "settings:library" or "settings:integrations" or "settings:data" or "settings:shortcuts")
        {
            settingsTabTarget = destination.Substring("settings:".Length);
            destination = "settings";
        }
        else if (destination is "check:missing" or "check:cleanup")
        {
            checkTabTarget = destination.Substring("check:".Length);
            destination = "check";
        }
        if (destination == "trakt") destination = "lists";
        if (destination == "operations-log") destination = "operations";
        if (destination == "operations" && _currentSection != "operations")
        {
            _operationsReturnDestination = _currentSection == "check" ? "check" : "settings";
        }
        _currentSection = destination;

        Page page = destination switch
        {
            "library" => GetLibraryPage(),
            "lists" => GetMyListsPage(),
            "stats" => GetStatsPage(),
            "add" => GetAddMediaPage(),
            "check" => GetCheckLibraryPage(),
            "settings" => GetSettingsPage(),
            "operations" => GetOperationsLogPage(),
            "details" => GetMovieDetailsPage(),
            "show" => GetShowDetailsPage(),
            _ => _homePage,
        };

        Page? previousPage = _currentPage;
        bool pageChanged = !ReferenceEquals(page, _currentPage);

        if (pageChanged)
        {
            if (_currentPage is not null)
            {
                if (_currentPage is IDeactivatableView deactivatable)
                {
                    deactivatable.Deactivate();
                }

                _currentPage.Visibility = Visibility.Collapsed;
            }

            page.Visibility = Visibility.Visible;
            _currentPage = page;
            TBDMovies.UI.Helpers.MotionHelper.AnimatePageEntrance(page);
        }

        var selected = destination switch
        {
            "library" or "details" or "show" => LibraryNavItem,
            "lists" => MyListsNavItem,
            "stats" => StatsNavItem,
            "add" => AddMediaNavItem,
            "check" => CheckLibraryNavItem,
            "settings" => SettingsNavItem,
            "operations" => _operationsReturnDestination == "check" ? CheckLibraryNavItem : SettingsNavItem,
            _ => HomeNavItem,
        };

        if (destination is "details" or "show")
        {
            selected = _detailsReturnDestination switch
            {
                "home" => HomeNavItem,
                "lists" => MyListsNavItem,
                "stats" => StatsNavItem,
                "check" => CheckLibraryNavItem,
                _ => LibraryNavItem,
            };
        }

        // Keep the sidebar highlight in sync with the shown page. Setting SelectedItem
        // programmatically does not raise ItemInvoked, so this never re-enters navigation.
        ShellNavigation.SelectedItem = selected;

        if (page is OperationsLogPage opsPage)
        {
            opsPage.SetReturnDestination(_operationsReturnDestination == "check" ? "CheckLibrary" : "Settings");
        }

        if (page is IActivatableView activatable)
        {
            activatable.Activate();
        }

        if (settingsIntegrationTarget is not null && page is SettingsPage settingsPage)
        {
            settingsPage.OpenIntegrationSection(settingsIntegrationTarget);
        }

        if (settingsTabTarget is not null && page is SettingsPage settingsTabPage)
        {
            settingsTabPage.OpenSectionTab(settingsTabTarget);
        }

        if (checkTabTarget is not null && page is CheckLibraryPage checkTabPage)
        {
            checkTabPage.OpenSectionTab(checkTabTarget);
        }

        if (pageChanged)
        {
            PlayPageTransition(page, previousPage, destination);
        }
    }

    /// <summary>
    /// Smooth micro-transition (250ms fade-in and directional slide) for page switches.
    /// Uses horizontal slide (mirrored for RTL) for detail drill-in/back navigation, and subtle vertical slide for top-level tabs.
    /// Resets transforms cleanly on cancellation and respects Windows accessibility animations setting.
    /// </summary>
    private void PlayPageTransition(Page page, Page? previousPage, string destination)
    {
        // Cancel any in-flight transition and reset the previous page state to avoid leaving it partially transparent
        if (_activeTransitionStoryboard is not null)
        {
            _activeTransitionStoryboard.Stop();
            _activeTransitionStoryboard = null;
            if (_transitioningPage is not null)
            {
                _transitioningPage.Opacity = 1.0;
                if (_transitioningPage.RenderTransform is TranslateTransform prevTt)
                {
                    prevTt.X = 0;
                    prevTt.Y = 0;
                }
                _transitioningPage = null;
            }
        }

        // Set up TranslateTransform if not present
        TranslateTransform translateTransform;
        if (page.RenderTransform is TranslateTransform existing)
        {
            translateTransform = existing;
        }
        else
        {
            translateTransform = new TranslateTransform();
            page.RenderTransform = translateTransform;
        }

        // Fast-path: If user disabled animations in Windows settings, apply immediate snap
        if (!_uiSettings.AnimationsEnabled)
        {
            page.Opacity = 1.0;
            translateTransform.X = 0;
            translateTransform.Y = 0;
            return;
        }

        bool isDrillIn = destination is "details" or "show";
        bool isReturningBack = !isDrillIn && previousPage is not null &&
            (ReferenceEquals(previousPage, _movieDetailsPage) || ReferenceEquals(previousPage, _showDetailsPage));
        bool isHorizontal = isDrillIn || isReturningBack;

        double startOffset;
        string slideProperty;
        if (isHorizontal)
        {
            double direction = isDrillIn ? 1.0 : -1.0;
            if (RootGrid.FlowDirection == FlowDirection.RightToLeft)
            {
                direction = -direction;
            }
            startOffset = 28.0 * direction;
            slideProperty = "X";
            translateTransform.X = startOffset;
            translateTransform.Y = 0;
        }
        else
        {
            startOffset = 12.0;
            slideProperty = "Y";
            translateTransform.X = 0;
            translateTransform.Y = startOffset;
        }

        _transitioningPage = page;
        page.Opacity = 0.0;

        var duration = TimeSpan.FromMilliseconds(250);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var opacityAnim = new DoubleAnimation
        {
            From = 0.0,
            To = 1.0,
            Duration = duration,
            EasingFunction = ease
        };
        Storyboard.SetTarget(opacityAnim, page);
        Storyboard.SetTargetProperty(opacityAnim, "Opacity");

        var slideAnim = new DoubleAnimation
        {
            From = startOffset,
            To = 0.0,
            Duration = duration,
            EasingFunction = ease
        };
        Storyboard.SetTarget(slideAnim, translateTransform);
        Storyboard.SetTargetProperty(slideAnim, slideProperty);

        var storyboard = new Storyboard();
        storyboard.Children.Add(opacityAnim);
        storyboard.Children.Add(slideAnim);

        storyboard.Completed += (_, _) =>
        {
            page.Opacity = 1.0;
            translateTransform.X = 0;
            translateTransform.Y = 0;
            if (ReferenceEquals(_activeTransitionStoryboard, storyboard))
            {
                _activeTransitionStoryboard = null;
                _transitioningPage = null;
            }
        };

        _activeTransitionStoryboard = storyboard;
        try
        {
            storyboard.Begin();
        }
        catch
        {
            page.Opacity = 1.0;
            translateTransform.X = 0;
            translateTransform.Y = 0;
            _activeTransitionStoryboard = null;
            _transitioningPage = null;
        }
    }

    private void ApplyLocalization()
    {
        RootGrid.FlowDirection = LocalizationService.FlowDirection;
        if (AmbientRainLayer is not null)
        {
            AmbientRainLayer.IsRightToLeft = LocalizationService.FlowDirection == FlowDirection.RightToLeft;
        }

        // Font properties inherit down the tree, but only from an element that owns them: a Grid
        // does not, the shell's NavigationView does, and everything the user reads - the pane, the
        // title bar text and every page inside ContentHost - sits underneath these two.
        var family = new FontFamily(LocalizationService.FontFamily);
        ShellNavigation.FontFamily = family;
        WindowTitleText.FontFamily = family;
        LiveTrackingPill.FlowDirection = LocalizationService.FlowDirection;
        LiveTrackingPillText.FontFamily = family;
        LiveTrackingPillText.Text = LocalizationService.Text("LiveTrackingPlaybackLabel");
        QuickSearchBox.FontFamily = family;
        QuickSearchEmptyText.FontFamily = family;
        QuickSearchHintText.FontFamily = family;
        QuickSearchKeyHintsText.FontFamily = family;
        QuickSearchKeyHintsText.Text = LocalizationService.Text("CommandPaletteKeyHintsActionable");

        Title = LocalizationService.Text("WindowTitle");
        AutomationProperties.SetName(QuickSearchBox, LocalizationService.Text("QuickSearchTitle"));
        SetNavigationItemText(DiscoverFeaturesNavItem, DiscoverFeaturesNavLabel, "DiscoverFeaturesNav", null);
        SetNavigationItemText(QuickSearchNavItem, QuickSearchNavLabel, "QuickSearchTitle", "Ctrl+K");
        SetNavigationItemText(HomeNavItem, HomeNavLabel, "Home");
        SetNavigationItemText(LibraryNavItem, LibraryNavLabel, "Library");
        SetNavigationItemText(MyListsNavItem, MyListsNavLabel, "MyLists");
        SetNavigationItemText(StatsNavItem, StatsNavLabel, "StatsNav");
        SetNavigationItemText(AddMediaNavItem, AddMediaNavLabel, "AddMedia");
        SetNavigationItemText(CheckLibraryNavItem, CheckLibraryNavLabel, "CheckLibrary");
        SetNavigationItemText(SettingsNavItem, SettingsNavLabel, "Settings");
        if (UpdateAvailableInfoBar is not null)
        {
            UpdateAvailableInfoBar.FlowDirection = LocalizationService.FlowDirection;
            UpdateAvailableNowButton.Content = LocalizationService.Text("UpdateNowAction");
            if (TBDMovies.UI.Helpers.AppUpdateFlow.PendingRelease is not null)
            {
                UpdateAvailableInfoBar.Message = LocalizationService.Format(
                    "UpdateAvailableBanner",
                    TBDMovies.UI.Helpers.AppUpdateFlow.PendingRelease.Version);
            }
        }
    }

    // Startup update check is claimed synchronously when scheduled (not after the 5s delay),
    // so a shell restart inside that window cannot schedule a second concurrent check. The
    // generation lets a closing window hand the claim back without the old background task
    // later clearing a claim the new window owns. A definitive result keeps the claim for the
    // session; a failed/rate-limited/cancelled check releases it (the backoff timestamp
    // still prevents an immediate re-check).
    private static int _startupUpdateCheckClaimed;
    private static int _startupUpdateCheckGeneration;
    private int _myStartupCheckGeneration;
    private volatile bool _myStartupCheckDefinitive;
    private CancellationTokenSource? _updateCheckCts;

    internal void PrepareForUpdateExit()
    {
        try { SaveWindowBounds(); } catch { }
        _suppressShutdownOnClose = true;
    }

    private void ScheduleStartupUpdateCheck()
    {
        if (_isClosed || !AppServices.IsAvailable) return;

        // A settings-read failure here must never escape into the startup sequence.
        try
        {
            ScheduleStartupUpdateCheckCore();
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Record("MainWindow.ScheduleStartupUpdateCheck", ex.Message);
        }
    }

    private void ScheduleStartupUpdateCheckCore()
    {
        var flow = TBDMovies.UI.Helpers.AppUpdateFlow.Service;
        var rawAuto = AppServices.SettingsStore.Get(TBDMovies.Application.Configuration.SettingsKeys.AutoCheckForUpdates);
        var autoCheckOff = string.Equals(rawAuto, "false", StringComparison.OrdinalIgnoreCase);
        var skipped = AppServices.SettingsStore.Get(TBDMovies.Application.Configuration.SettingsKeys.SkippedUpdateVersion);

        // If a previous MainWindow (before language switch) already discovered an update,
        // re-show it — but respect auto-check-off and skipped-version here too, otherwise
        // dismissing/skipping/disabling could never actually silence the banner.
        var pendingRelease = TBDMovies.UI.Helpers.AppUpdateFlow.PendingRelease;
        if (pendingRelease is not null)
        {
            if (autoCheckOff)
            {
                return;
            }

            if (TBDMovies.Application.Updates.AppUpdateService.IsVersionSkipped(pendingRelease.Version, skipped))
            {
                TBDMovies.UI.Helpers.AppUpdateFlow.PendingRelease = null;
                TBDMovies.UI.Helpers.AppUpdateFlow.TryClearPendingUpdateVersion();
            }
            else
            {
                ShowUpdateAvailableBanner(pendingRelease);
                return;
            }
        }

        if (autoCheckOff) return;

        var currentVersion = TBDMovies.UI.Helpers.AppUpdateFlow.GetCurrentAppVersion();
        if (currentVersion is null)
        {
            // Unknown version: never guess, never offer a phantom update.
            AppDiagnosticsLog.Record("MainWindow.StartupUpdateCheck", "Current app version unknown; skipping update check.");
            return;
        }

        // Pending-update marker: an update was found (or its silent install was launched) but
        // this build is still older, so the install evidently did not take. Re-offer promptly
        // by bypassing the 24h throttle. Once current >= pending, the marker is cleared.
        var pendingVersion = AppServices.SettingsStore.Get(TBDMovies.Application.Configuration.SettingsKeys.PendingUpdateVersion);
        var pendingNewer = false;
        if (!string.IsNullOrWhiteSpace(pendingVersion))
        {
            if (TBDMovies.Application.Updates.AppVersionComparer.IsNewer(pendingVersion, currentVersion))
            {
                if (TBDMovies.Application.Updates.AppUpdateService.IsVersionSkipped(pendingVersion, skipped))
                {
                    TBDMovies.UI.Helpers.AppUpdateFlow.TryClearPendingUpdateVersion();
                }
                else
                {
                    pendingNewer = true;
                }
            }
            else
            {
                TBDMovies.UI.Helpers.AppUpdateFlow.TryClearPendingUpdateVersion();
            }
        }

        if (!pendingNewer)
        {
            var lastCheck = AppServices.SettingsStore.Get(TBDMovies.Application.Configuration.SettingsKeys.LastUpdateCheckUtc);
            if (!flow.IsAutoCheckDue(lastCheck)) return;
        }
        else if (TBDMovies.UI.Helpers.AppUpdateFlow.IsUpdateCheckFailureBackoffActive())
        {
            // Pending marker bypasses the 24h throttle, not the failure backoff.
            return;
        }

        // Claim synchronously, before any delay/background work.
        if (System.Threading.Interlocked.CompareExchange(ref _startupUpdateCheckClaimed, 1, 0) != 0) return;
        var generation = System.Threading.Interlocked.Increment(ref _startupUpdateCheckGeneration);
        _myStartupCheckGeneration = generation;
        _myStartupCheckDefinitive = false;

        var cts = new CancellationTokenSource();
        _updateCheckCts = cts;
        var ct = cts.Token;

        // Audit 2026-12-28 M16: do not pass ct to Task.Run — if it is already
        // cancelled when scheduled, the lambda (and its claim-releasing
        // finally) never runs and the claim leaks for the session. The
        // lambda observes ct itself.
        _ = Task.Run(async () =>
        {
            var definitive = false;
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || _isClosed || !AppServices.IsAvailable) return;

                var result = await flow.CheckForUpdateAsync(currentVersion, ct).ConfigureAwait(false);

                if (ct.IsCancellationRequested || _isClosed || !AppServices.IsAvailable) return;

                switch (result.Status)
                {
                    case TBDMovies.Application.Updates.UpdateCheckStatus.UpToDate:
                        definitive = true;
                        _myStartupCheckDefinitive = true;
                        TBDMovies.UI.Helpers.AppUpdateFlow.TryStampUpdateCheckNow();
                        TBDMovies.UI.Helpers.AppUpdateFlow.PendingRelease = null;
                        TBDMovies.UI.Helpers.AppUpdateFlow.TryClearPendingUpdateVersion();
                        return;

                    case TBDMovies.Application.Updates.UpdateCheckStatus.UpdateAvailable when result.Release is not null:
                        definitive = true;
                        _myStartupCheckDefinitive = true;
                        // Guarded stamp: a settings-write failure must not swallow a found update.
                        TBDMovies.UI.Helpers.AppUpdateFlow.TryStampUpdateCheckNow();
                        var skippedNow = AppServices.SettingsStore.Get(
                            TBDMovies.Application.Configuration.SettingsKeys.SkippedUpdateVersion);
                        if (TBDMovies.Application.Updates.AppUpdateService.IsVersionSkipped(result.Release.Version, skippedNow))
                        {
                            TBDMovies.UI.Helpers.AppUpdateFlow.TryClearPendingUpdateVersion();
                            return;
                        }

                        TBDMovies.UI.Helpers.AppUpdateFlow.PendingRelease = result.Release;
                        TBDMovies.UI.Helpers.AppUpdateFlow.TryPersistPendingUpdateVersion(result.Release.Version);
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            if (_isClosed) return;
                            ShowUpdateAvailableBanner(result.Release);
                        });
                        return;

                    default:
                        // OfflineOrFailed / RateLimited: back off ~2h instead of re-checking
                        // on every startup.
                        TBDMovies.UI.Helpers.AppUpdateFlow.TryStampUpdateCheckBackoff();
                        return;
                }
            }
            catch (OperationCanceledException)
            {
                // Window closed before startup update check ran.
            }
            catch (Exception ex)
            {
                AppDiagnosticsLog.Record("MainWindow.StartupUpdateCheck", ex.Message);
                TBDMovies.UI.Helpers.AppUpdateFlow.TryStampUpdateCheckBackoff();
            }
            finally
            {
                // Release the claim unless this check produced a definitive result, and only
                // if no newer window has taken the claim over in the meantime.
                if (!definitive &&
                    System.Threading.Volatile.Read(ref _startupUpdateCheckGeneration) == generation)
                {
                    System.Threading.Interlocked.Exchange(ref _startupUpdateCheckClaimed, 0);
                }
            }
        });
    }

    private void ShowUpdateAvailableBanner(TBDMovies.Application.Updates.AppUpdateReleaseInfo release)
    {
        if (_isClosed || UpdateAvailableInfoBar is null) return;
        UpdateAvailableInfoBar.FlowDirection = LocalizationService.FlowDirection;
        UpdateAvailableInfoBar.Message = LocalizationService.Format("UpdateAvailableBanner", release.Version);
        UpdateAvailableNowButton.Content = LocalizationService.Text("UpdateNowAction");
        UpdateAvailableInfoBar.Visibility = Visibility.Visible;
        UpdateAvailableInfoBar.IsOpen = true;
    }

    private void HideUpdateAvailableBanner()
    {
        // Visibility only, never IsOpen=false: IsOpen=false raises Closed, which is reserved
        // for the user dismissing the banner (that clears PendingRelease). Programmatic
        // hides (dialog opening) must keep PendingRelease so the banner can be restored.
        if (UpdateAvailableInfoBar is not null)
        {
            UpdateAvailableInfoBar.Visibility = Visibility.Collapsed;
        }
    }

    private async Task StartUpdateInstallDialogAsync(TBDMovies.Application.Updates.AppUpdateReleaseInfo release)
    {
        if (_isClosed || RootGrid?.XamlRoot is null) return;

        TBDMovies.UI.Helpers.AppUpdateFlow.UpdateDialogOutcome outcome;
        try
        {
            outcome = await TBDMovies.UI.Helpers.AppUpdateFlow.ShowUpdateDialogAsync(
                RootGrid.XamlRoot,
                release,
                PrepareForUpdateExit,
                onSkipVersion: () =>
                {
                    try
                    {
                        if (AppServices.IsAvailable)
                        {
                            AppServices.SettingsStore.Set(
                                TBDMovies.Application.Configuration.SettingsKeys.SkippedUpdateVersion,
                                release.Version,
                                DateTimeOffset.UtcNow);
                        }
                    }
                    catch (Exception ex)
                    {
                        AppDiagnosticsLog.Record("MainWindow.SkipUpdateVersion", ex.Message);
                    }
                    TBDMovies.UI.Helpers.AppUpdateFlow.PendingRelease = null;
                    TBDMovies.UI.Helpers.AppUpdateFlow.TryClearPendingUpdateVersion();
                },
                // Hide the banner only once the dialog actually opens.
                onDialogShown: HideUpdateAvailableBanner,
                // Installer launch failed and the app stayed alive: window-close must shut
                // down normally again.
                onLaunchFailedStayAlive: () => _suppressShutdownOnClose = false);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Record("MainWindow.StartUpdateInstallDialog", ex.ToString());
            outcome = TBDMovies.UI.Helpers.AppUpdateFlow.UpdateDialogOutcome.FailedToShow;
        }

        if (_isClosed) return;

        if (outcome == TBDMovies.UI.Helpers.AppUpdateFlow.UpdateDialogOutcome.FailedToShow)
        {
            AppToastService.Show(LocalizationService.Text("UpdateDownloadFailed"), InfoBarSeverity.Warning);
        }

        // Restore the banner when the update is still pending (dialog cancelled, download
        // failed then closed, release page opened, dialog failed to show). Skip/up-to-date
        // clear PendingRelease, so nothing resurrects in those cases.
        var pending = TBDMovies.UI.Helpers.AppUpdateFlow.PendingRelease;
        if (pending is not null)
        {
            ShowUpdateAvailableBanner(pending);
        }
        else
        {
            HideUpdateAvailableBanner();
        }
    }

    private void UpdateAvailableNowButton_Click(object sender, RoutedEventArgs e)
    {
        var release = TBDMovies.UI.Helpers.AppUpdateFlow.PendingRelease;
        if (release is null)
        {
            // Stale banner (e.g. a Settings manual check found up-to-date/skip and
            // cleared the pending release): hide instead of a dead button.
            HideUpdateAvailableBanner();
            return;
        }
        _ = StartUpdateInstallDialogAsync(release);
    }

    private void UpdateAvailableInfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        // User dismissed the banner: clear the pending release and the persisted marker so
        // neither a shell restart nor the pending-marker throttle bypass re-shows it. The
        // update is offered again by the normal throttled check (or a manual Settings check).
        // A failed silent install never passes through here (the app exited), so its marker
        // survives for the prompt re-offer.
        sender.Visibility = Visibility.Collapsed;
        TBDMovies.UI.Helpers.AppUpdateFlow.PendingRelease = null;
        TBDMovies.UI.Helpers.AppUpdateFlow.TryClearPendingUpdateVersion();
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            SetNavShortcutBadgesVisible(false);
        }
    }

    private static bool IsControlKey(Windows.System.VirtualKey key) =>
        key is Windows.System.VirtualKey.Control
            or Windows.System.VirtualKey.LeftControl
            or Windows.System.VirtualKey.RightControl;

    private void SetNavShortcutBadgesVisible(bool visible)
    {
        var target = visible ? Visibility.Visible : Visibility.Collapsed;
        if (HomeShortcutBadge.Visibility == target) return;
        HomeShortcutBadge.Visibility = target;
        LibraryShortcutBadge.Visibility = target;
        MyListsShortcutBadge.Visibility = target;
        StatsShortcutBadge.Visibility = target;
        AddMediaShortcutBadge.Visibility = target;
        CheckLibraryShortcutBadge.Visibility = target;
        SettingsShortcutBadge.Visibility = target;
    }

    private static void SetNavigationItemText(NavigationViewItem item, TextBlock label, string key, string? shortcutHint = null)
    {
        var text = LocalizationService.Text(key);
        label.Text = text;
        item.SetValue(AutomationProperties.NameProperty, text);
        ToolTipService.SetToolTip(item, shortcutHint is null ? text : $"{text} ({shortcutHint})");
    }

    /// <summary>
    /// One assignment drives the whole shell: RootGrid is the window's content root, so every page,
    /// card, input and flyout under it re-resolves its {ThemeResource} brushes the moment the
    /// requested theme changes - no page needs to be rebuilt and no cached page keeps the old theme.
    /// Nothing here resolves a brush out of Application.Resources: that lookup answers for the
    /// process theme, not the element theme, which is what used to keep the shell dark in Light.
    /// </summary>
    private void ApplyTheme()
    {
        var isSlate = ThemeService.UsesSlateSurface && !_accessibilitySettings.HighContrast;

        if (isSlate)
        {
            foreach (var key in _slatePaletteResources.Keys)
            {
                RootGrid.Resources[key] = _slatePaletteResources[key];
            }
        }
        else
        {
            RootGrid.Resources.Clear();
        }

        var targetTheme = ThemeService.ElementTheme;
        RootGrid.RequestedTheme = targetTheme;
        SlateSurface.Visibility = isSlate ? Visibility.Visible : Visibility.Collapsed;

        UpdateNavigationPaneBackgrounds();
        UpdateTitleBarColors();
    }

    private void OnSystemColorsChanged(Windows.UI.ViewManagement.UISettings sender, object args) =>
        RootGrid.DispatcherQueue.TryEnqueue(ApplyTheme);

    private void UpdateNavigationPaneBackgrounds()
    {
        // Dark theme uses the Slate navy palette (#18222D). Bind the pane brushes explicitly on each app
        // theme change, using element-resolved colors so native theme/contrast updates stay live.
        var resources = (ResourceDictionary)ShellNavigation.Resources.ThemeDictionaries["Default"];
        var overlay = (SolidColorBrush)resources["NavigationViewDefaultPaneBackground"];
        var inline = (SolidColorBrush)resources["NavigationViewExpandedPaneBackground"];
        var surface = ThemeService.UsesSlateSurface ? (FrameworkElement)SlateSurface : RootGrid;
        BindingOperations.SetBinding(overlay, SolidColorBrush.ColorProperty, new Binding
        {
            Source = surface,
            Path = new PropertyPath("Background.Color"),
            Mode = BindingMode.OneWay,
        });

        if (ThemeService.UsesSlateSurface)
        {
            BindingOperations.SetBinding(inline, SolidColorBrush.ColorProperty, new Binding
            {
                Source = SlateSurface,
                Path = new PropertyPath("Background.Color"),
                Mode = BindingMode.OneWay,
            });
        }
        else
        {
            inline.ClearValue(SolidColorBrush.ColorProperty);
            inline.Color = Colors.Transparent;
        }
    }

    private void UpdateTitleBarColors()
    {
        if (_appWindow?.TitleBar is not AppWindowTitleBar titleBar)
        {
            return;
        }

        var foreground = Colors.White;
        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        titleBar.ButtonForegroundColor = foreground;
        titleBar.ButtonInactiveForegroundColor = ColorHelper.FromArgb(0x8B, foreground.R, foreground.G, foreground.B);
        titleBar.ButtonHoverBackgroundColor = ColorHelper.FromArgb(0x1A, foreground.R, foreground.G, foreground.B);
        titleBar.ButtonHoverForegroundColor = foreground;
        titleBar.ButtonPressedBackgroundColor = ColorHelper.FromArgb(0x33, foreground.R, foreground.G, foreground.B);
        titleBar.ButtonPressedForegroundColor = foreground;
    }

    private static ResourceDictionary CreateSlatePaletteResources()
    {
        var resources = new ResourceDictionary();

        static SolidColorBrush Brush(byte r, byte g, byte b, byte alpha = 0xFF) =>
            new(ColorHelper.FromArgb(alpha, r, g, b));

        // Deep navy shell, with a small peach accent reserved for actions and selection.
        resources["ApplicationPageBackgroundThemeBrush"] = Brush(0x18, 0x22, 0x2D);
        resources["SlateBackgroundBrush"] = Brush(0x18, 0x22, 0x2D);
        resources["ShellPaneBackgroundBrush"] = Brush(0x11, 0x18, 0x22, 0xE6);
        resources["ShellContentBackgroundBrush"] = Brush(0x20, 0x2B, 0x35, 0xB8);
        resources["ShellPaneSeparatorBrush"] = Brush(0x8B, 0xA8, 0xC7, 0x45);

        // Raised card/control surfaces and fine borders.
        resources["CardBackgroundFillColorDefaultBrush"] = Brush(0x29, 0x36, 0x41);
        resources["CardStrokeColorDefaultBrush"] = Brush(0x83, 0x92, 0xA6, 0x55);
        resources["ControlFillColorDefaultBrush"] = Brush(0x24, 0x32, 0x42);
        resources["ControlFillColorSecondaryBrush"] = Brush(0x2B, 0x3A, 0x4B);
        resources["ControlFillColorTertiaryBrush"] = Brush(0x32, 0x43, 0x55);
        resources["ControlStrongStrokeColorDefaultBrush"] = Brush(0x8B, 0xA8, 0xC7, 0xD0);

        // Windows 11 Fluent Blue unified accent palette.
        resources["AccentFillColorDefaultBrush"] = Brush(0x00, 0x78, 0xD4);
        resources["AccentFillColorSecondaryBrush"] = Brush(0x00, 0x67, 0xC0);
        resources["AccentFillColorTertiaryBrush"] = Brush(0x00, 0x5F, 0xB8);
        resources["AccentFillColorDisabledBrush"] = Brush(0x00, 0x78, 0xD4, 0x52);
        resources["AccentTextFillColorPrimaryBrush"] = Brush(0x60, 0xCD, 0xFF);
        resources["AccentTextFillColorSecondaryBrush"] = Brush(0x00, 0x78, 0xD4);
        resources["TextOnAccentFillColorPrimaryBrush"] = Brush(0xFF, 0xFF, 0xFF);
        resources["TextOnAccentFillColorSecondaryBrush"] = Brush(0xFF, 0xFF, 0xFF);

        // Native templates consume these aliases directly; replacing the underlying accent
        // brush alone cannot replace aliases already resolved in the WinUI resource dictionary.
        resources["AccentButtonBackground"] = resources["AccentFillColorDefaultBrush"];
        resources["AccentButtonBackgroundPointerOver"] = resources["AccentFillColorSecondaryBrush"];
        resources["AccentButtonBackgroundPressed"] = resources["AccentFillColorTertiaryBrush"];
        resources["AccentButtonBackgroundDisabled"] = resources["AccentFillColorDisabledBrush"];
        resources["AccentButtonForeground"] = resources["TextOnAccentFillColorPrimaryBrush"];
        resources["AccentButtonForegroundPointerOver"] = resources["TextOnAccentFillColorPrimaryBrush"];
        resources["AccentButtonForegroundPressed"] = resources["TextOnAccentFillColorSecondaryBrush"];
        resources["NavigationViewSelectionIndicatorForeground"] = resources["AccentFillColorDefaultBrush"];
        resources["NavigationViewItemBackgroundSelected"] = Brush(0x00, 0x78, 0xD4, 0x26);
        resources["NavigationViewItemBackgroundSelectedPointerOver"] = Brush(0x00, 0x78, 0xD4, 0x33);
        resources["NavigationViewItemBackgroundSelectedPressed"] = Brush(0x00, 0x78, 0xD4, 0x1A);
        resources["ButtonBackgroundPointerOver"] = resources["ControlFillColorSecondaryBrush"];
        resources["ButtonBackgroundPressed"] = resources["ControlFillColorTertiaryBrush"];
        resources["ButtonBorderBrushPointerOver"] = Brush(0x00, 0x78, 0xD4, 0xC0);

        // Figma semantic surfaces are shared by the details pages. Keep their Slate tint in
        // this window-local overlay; the Default dictionary remains the neutral Dark palette.
        resources["FigmaSurfaceAppBrush"] = Brush(0x20, 0x27, 0x2E);
        resources["FigmaSurfaceSecondaryBrush"] = Brush(0x1A, 0x20, 0x26);
        resources["FigmaSurfaceControlBrush"] = Brush(0x29, 0x31, 0x39);
        resources["FigmaBorderDefaultBrush"] = Brush(0x41, 0x4B, 0x54);
        resources["FigmaTextPrimaryBrush"] = Brush(0xF4, 0xF2, 0xEF);
        resources["FigmaTextSecondaryBrush"] = Brush(0xB2, 0xBA, 0xC1);
        resources["FigmaTextTertiaryBrush"] = Brush(0x8C, 0x98, 0xA2);
        resources["FigmaAccentButtonBrush"] = resources["AccentFillColorDefaultBrush"];
        resources["FigmaAccentForegroundBrush"] = Brush(0xFF, 0xFF, 0xFF);
        resources["FigmaAccentSelectedSurfaceBrush"] = Brush(0x00, 0x78, 0xD4, 0x26);
        resources["FigmaStatusAvailableBrush"] = Brush(0xA5, 0xC8, 0xAD);
        resources["FigmaStatusStorageGoldBrush"] = Brush(0x00, 0x78, 0xD4);

        return resources;
    }

    private void OnThemeChanged(object? sender, EventArgs e) => ApplyTheme();

    /// <summary>
    /// Every page is cached for the lifetime of the shell, so all of them have to be re-localized:
    /// only re-localizing the visible one would leave stale text behind the first navigation.
    /// </summary>
    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        InvalidateQuickSearchCache();
        if (_isClosed || _suppressShutdownOnClose) return;
        if (Microsoft.UI.Xaml.Application.Current is App app)
        {
            app.RestartShellWindow();
        }
    }

    private void LocalizeViews()
    {
        _homePage.ApplyLocalization();
        _libraryPage?.ApplyLocalization();
        _myListsPage?.ApplyLocalization();
        _statsPage?.ApplyLocalization();
        _addMediaPage?.ApplyLocalization();
        _checkLibraryPage?.ApplyLocalization();
        _settingsPage?.ApplyLocalization();
        _operationsLogPage?.ApplyLocalization();
        _movieDetailsPage?.ApplyLocalization();
        _showDetailsPage?.ApplyLocalization();
    }

    private readonly record struct QuickSearchCacheKey(
        long CatalogRevision,
        long PersonalRevision,
        TBDMovies.Domain.Configuration.UiLanguage Language,
        bool KeepForeignTitlesInEnglish);

    internal static bool IsQuickSearchVisible { get; private set; }

    private object? _quickSearchPreviousFocus;
    private QuickSearchCacheKey? _quickSearchCacheKey;
    private bool _suppressQuickSearchTextChanged;
    private int _directPlayInFlight;

    /// <summary>Key of the background index build in flight, if any (one at a time).</summary>
    private QuickSearchCacheKey? _quickSearchBuildKey;

    /// <summary>Serial of the latest index build; older completions are dropped.</summary>
    private int _quickSearchBuildSerial;

    /// <summary>
    /// Bumped on every populate/close so a background Continue Watching load can tell whether
    /// the palette still shows the empty query it was started for.
    /// </summary>
    private int _quickSearchGeneration;

    /// <summary>
    /// Decoded small posters by file path. Typing used to allocate (and re-decode) a fresh
    /// BitmapImage per result row per keystroke.
    /// </summary>
    private readonly Dictionary<string, Microsoft.UI.Xaml.Media.ImageSource> _quickSearchPosterCache =
        new(StringComparer.OrdinalIgnoreCase);

    private IReadOnlyList<TBDMovies.Application.Services.GlobalSearchEntry> _quickSearchEntries =
        Array.Empty<TBDMovies.Application.Services.GlobalSearchEntry>();
    private Dictionary<(TBDMovies.Application.Services.GlobalSearchEntryKind Kind, int Id), string> _quickSearchPosterPaths = new();

    private void InvalidateQuickSearchCache()
    {
        _quickSearchCacheKey = null;
        // A build started before this invalidation must not land afterwards and
        // repopulate the palette with its pre-invalidation snapshot: bumping the
        // serial makes its completion drop the result, and clearing the build key
        // lets the next open start a fresh build instead of joining the stale one.
        _quickSearchBuildSerial++;
        _quickSearchBuildKey = null;
        _quickSearchEntries = Array.Empty<TBDMovies.Application.Services.GlobalSearchEntry>();
        _quickSearchPosterPaths = new();
        _quickSearchPosterCache.Clear();
    }

    private async Task ShowDiscoverFeaturesDialogAsync()
    {
        if (_isClosed || ContentDialogCoordinator.IsOpen || RootGrid.XamlRoot is null) return;
        await DiscoverFeaturesDialog.ShowAsync(RootGrid.XamlRoot, route => NavigateFromService(route));
    }

    private void OpenQuickSearch()
    {
        if (!AppServices.IsAvailable) return;

        if (QuickSearchOverlay.Visibility != Visibility.Visible && Content?.XamlRoot is not null)
        {
            _quickSearchPreviousFocus = FocusManager.GetFocusedElement(Content.XamlRoot);
        }

        var currentKey = new QuickSearchCacheKey(
            AppServices.CatalogRevision,
            AppServices.PersonalRevision,
            LocalizationService.CurrentLanguage,
            AppSettingsStore.KeepForeignTitlesInEnglish);

        if (_quickSearchCacheKey != currentKey)
        {
            // Drop the stale index before rebuilding: until the new build lands the
            // palette must serve quick actions + Continue Watching only, never media
            // results from before the library/language change that moved the key
            // (a failed build likewise leaves an empty index, retried next open).
            _quickSearchEntries = Array.Empty<TBDMovies.Application.Services.GlobalSearchEntry>();
            _quickSearchPosterPaths = new();
            _quickSearchPosterCache.Clear();
            // The cleared index must not keep the old key: if the key reverts before
            // the build lands (or after it fails), a matching key would serve the
            // empty index forever instead of rebuilding (review 2026-12-27 #5).
            _quickSearchCacheKey = null;
            // The index build is several full-catalog database reads; it used to run here on
            // the UI thread and freeze the shell on the first open after any library change.
            // Show the palette immediately (quick actions + Continue Watching work without
            // the index) and fill media results in when the background build lands.
            StartQuickSearchIndexBuild(currentKey);
        }

        QuickSearchBox.PlaceholderText = LocalizationService.Text("CommandPalettePlaceholder");
        QuickSearchEmptyText.Text = LocalizationService.Text("QuickSearchEmpty");
        QuickSearchHintText.Text = LocalizationService.Text("CommandPaletteHintActionable");
        QuickSearchKeyHintsText.Text = LocalizationService.Text("CommandPaletteKeyHintsActionable");
        // Setting Text fires TextChanged -> Populate; suppress it so opening
        // populates exactly once (the explicit call below).
        _suppressQuickSearchTextChanged = true;
        try
        {
            QuickSearchBox.Text = string.Empty;
        }
        finally
        {
            _suppressQuickSearchTextChanged = false;
        }
        PopulateQuickSearchResults(string.Empty);
        QuickSearchOverlay.Visibility = Visibility.Visible;
        IsQuickSearchVisible = true;
        TBDMovies.UI.Helpers.MotionHelper.AnimateModalEntrance(QuickSearchCard, QuickSearchBackdrop);
        DispatcherQueue?.TryEnqueue(() =>
        {
            if (QuickSearchOverlay.Visibility == Visibility.Visible)
            {
                QuickSearchBox.Focus(FocusState.Programmatic);
            }
        });
    }

    private void StartQuickSearchIndexBuild(QuickSearchCacheKey key)
    {
        if (_quickSearchBuildKey == key)
        {
            return;
        }

        _quickSearchBuildKey = key;
        var serial = ++_quickSearchBuildSerial;
        _ = Task.Run(() => BuildQuickSearchEntries(key.Language, key.KeepForeignTitlesInEnglish))
            .ContinueWith(task =>
            {
                // Marshal back through the dispatcher; it survives a closed window.
                DispatcherQueue?.TryEnqueue(() =>
                {
                    if (_quickSearchBuildKey == key && serial == _quickSearchBuildSerial)
                    {
                        _quickSearchBuildKey = null;
                    }
                    if (_isClosed)
                    {
                        return;
                    }
                    if (task.IsFaulted)
                    {
                        // Leave the cache unset so the next open retries; the palette still
                        // works for commands and Continue Watching meanwhile.
                        SecurityDiagnostics.Record(
                            "MainWindow.QuickSearchIndex",
                            task.Exception?.GetBaseException() ?? new InvalidOperationException("Quick search index build failed."),
                            AppServices.DataFolder);
                        return;
                    }
                    if (task.IsCanceled)
                    {
                        return;
                    }

                    // A newer build superseded this one; drop the stale result.
                    if (serial != _quickSearchBuildSerial)
                    {
                        return;
                    }

                    (_quickSearchEntries, _quickSearchPosterPaths) = task.Result;
                    _quickSearchCacheKey = key;

                    if (QuickSearchOverlay.Visibility == Visibility.Visible)
                    {
                        // Async landing: the user may already have arrowed to a row
                        // while the index built; never steal that selection.
                        PopulateQuickSearchResults(QuickSearchBox.Text, preserveSelection: true);
                    }
                });
            }, TaskScheduler.Default);
    }

    private static (List<TBDMovies.Application.Services.GlobalSearchEntry> Entries, Dictionary<(TBDMovies.Application.Services.GlobalSearchEntryKind Kind, int Id), string> PosterPaths) BuildQuickSearchEntries(
        TBDMovies.Domain.Configuration.UiLanguage language,
        bool keepForeignTitlesInEnglish)
    {
        var entries = new List<TBDMovies.Application.Services.GlobalSearchEntry>();
        var posterPaths = new Dictionary<(TBDMovies.Application.Services.GlobalSearchEntryKind Kind, int Id), string>();
        var locStore = AppServices.LocalizedMetadata;
        var isArabic = language == TBDMovies.Domain.Configuration.UiLanguage.Arabic;
        var activeLang = isArabic ? "ar" : "en";
        var altLang = isArabic ? "en" : "ar";

        var movieActive = locStore?.GetByType("movie", activeLang);
        var movieAlt = locStore?.GetByType("movie", altLang);
        var movieLabel = LocalizationService.Text("Movie");
        var movieFilePaths = AppServices.Library.ListMovieFilePaths();
        foreach (var m in AppServices.Library.ListMoviesIncludingCloud())
        {
            TBDMovies.Application.Repositories.LocalizedMetadataView? av = null;
            var hasActive = movieActive is not null && movieActive.TryGetValue(m.Id, out av);
            var title = hasActive && av is not null
                ? (av.ResolveTitle(keepForeignTitlesInEnglish, isArabic, m.CanonicalTitle ?? m.Title) ?? m.Title)
                : m.Title;
            var alt = hasActive && av is not null && !string.Equals(av.ActiveTitle, title, StringComparison.OrdinalIgnoreCase)
                ? av.ActiveTitle
                : (movieAlt is not null && movieAlt.TryGetValue(m.Id, out var altV) ? altV.ActiveTitle : m.CanonicalTitle);
            entries.Add(new TBDMovies.Application.Services.GlobalSearchEntry(
                TBDMovies.Application.Services.GlobalSearchEntryKind.Movie,
                m.Id,
                title,
                alt,
                m.CanonicalTitle,
                m.Year,
                movieLabel,
                GenreLocalization.ExpandBilingual(m.Genres, language),
                movieFilePaths.GetValueOrDefault(m.Id),
                CollectionName: m.CollectionName,
                RuntimeMinutes: m.RuntimeMinutes,
                IsWatched: m.Watched));
            if (!string.IsNullOrWhiteSpace(m.PosterReference)
                && AppServices.TryGetCachedPosterPathInMemory("TMDB", m.PosterReference) is { } moviePoster)
            {
                posterPaths[(TBDMovies.Application.Services.GlobalSearchEntryKind.Movie, m.Id)] = moviePoster;
            }
        }

        var showActive = locStore?.GetByType("show", activeLang);
        var showAlt = locStore?.GetByType("show", altLang);
        var showLabel = LocalizationService.Text("TvShow");
        var showFilePaths = AppServices.Tv.ListShowFilePaths();
        foreach (var s in AppServices.Tv.ListShowsIncludingCloud())
        {
            TBDMovies.Application.Repositories.LocalizedMetadataView? av = null;
            var hasActive = showActive is not null && showActive.TryGetValue(s.Id, out av);
            var title = hasActive && av is not null
                ? (av.ResolveTitle(keepForeignTitlesInEnglish, isArabic, s.CanonicalTitle ?? s.Title) ?? s.Title)
                : s.Title;
            var alt = hasActive && av is not null && !string.Equals(av.ActiveTitle, title, StringComparison.OrdinalIgnoreCase)
                ? av.ActiveTitle
                : (showAlt is not null && showAlt.TryGetValue(s.Id, out var altV) ? altV.ActiveTitle : s.CanonicalTitle);
            entries.Add(new TBDMovies.Application.Services.GlobalSearchEntry(
                TBDMovies.Application.Services.GlobalSearchEntryKind.Show,
                s.Id,
                title,
                alt,
                s.CanonicalTitle,
                s.Year,
                showLabel,
                GenreLocalization.ExpandBilingual(s.Genres, language),
                showFilePaths.GetValueOrDefault(s.Id),
                IsWatched: s.EpisodeCount > 0 && s.WatchedEpisodeCount >= s.EpisodeCount));
            if (!string.IsNullOrWhiteSpace(s.PosterReference)
                && AppServices.TryGetCachedPosterPathInMemory("TMDB", s.PosterReference) is { } showPoster)
            {
                posterPaths[(TBDMovies.Application.Services.GlobalSearchEntryKind.Show, s.Id)] = showPoster;
            }
        }

        return (entries, posterPaths);
    }

    private void CloseQuickSearch(bool restoreFocus = true)
    {
        _quickSearchGeneration++;
        IsQuickSearchVisible = false;
        if (QuickSearchOverlay.Visibility != Visibility.Visible) return;
        QuickSearchOverlay.Visibility = Visibility.Collapsed;
        QuickSearchResultsList.ItemsSource = Array.Empty<QuickSearchRow>();
        var previousFocus = _quickSearchPreviousFocus;
        _quickSearchPreviousFocus = null;
        if (restoreFocus
            && previousFocus is FrameworkElement fe
            && fe.IsLoaded
            && fe.Visibility == Visibility.Visible
            && fe.XamlRoot is not null)
        {
            try
            {
                fe.Focus(FocusState.Programmatic);
            }
            catch (System.Runtime.InteropServices.COMException)
            {
            }
        }
    }

    private void QuickSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressQuickSearchTextChanged) return;
        PopulateQuickSearchResults(QuickSearchBox.Text);
    }

    /// <summary>
    /// Continue Watching data only (database reads, no UI objects), so it can run on a
    /// background thread; rows are materialized on the UI thread by
    /// <see cref="BuildContinueWatchingPaletteRows"/>.
    /// </summary>
    private static IReadOnlyList<TBDMovies.Application.Services.CommandPaletteContinueItem> LoadContinueWatchingPaletteItems()
    {
        if (!AppServices.IsAvailable)
        {
            return Array.Empty<TBDMovies.Application.Services.CommandPaletteContinueItem>();
        }

        try
        {
            var activeItems = AppServices.ViewingActivity.ListActive(12);
            if (activeItems.Count == 0)
            {
                return Array.Empty<TBDMovies.Application.Services.CommandPaletteContinueItem>();
            }

            IReadOnlyDictionary<int, (int PositionSeconds, int DurationSeconds)> movieProgress;
            try
            {
                movieProgress = AppServices.Library.ListActivePlaybackProgress();
            }
            catch
            {
                movieProgress = new Dictionary<int, (int PositionSeconds, int DurationSeconds)>();
            }

            var candidates = new List<TBDMovies.Application.Services.CommandPaletteContinueItem>(activeItems.Count);
            Dictionary<int, TBDMovies.Application.Dto.TvShowDetails>? showCache = null;

            foreach (var item in activeItems)
            {
                double? resumeSeconds = null;
                double? durationSeconds = null;

                if (item.MovieId is int movieId)
                {
                    if (movieProgress.TryGetValue(movieId, out var prog)
                        && prog.PositionSeconds >= 10
                        && !(prog.DurationSeconds > 0 && (double)prog.PositionSeconds / prog.DurationSeconds >= 0.80))
                    {
                        resumeSeconds = prog.PositionSeconds;
                        if (prog.DurationSeconds > 0)
                        {
                            durationSeconds = prog.DurationSeconds;
                        }
                    }
                    else
                    {
                        resumeSeconds = AppServices.GetMovieResumeSeconds(movieId);
                    }
                }
                else if (item.EpisodeId is int episodeId)
                {
                    resumeSeconds = AppServices.GetEpisodeResumeSeconds(episodeId);
                    if (resumeSeconds is not null && item.ShowId is int showId)
                    {
                        showCache ??= new Dictionary<int, TBDMovies.Application.Dto.TvShowDetails>();
                        if (!showCache.TryGetValue(showId, out var details))
                        {
                            try
                            {
                                details = AppServices.Tv.GetShowDetails(showId);
                                showCache[showId] = details;
                            }
                            catch
                            {
                                details = null!;
                            }
                        }

                        var ep = details?.Seasons
                            .SelectMany(s => s.Episodes)
                            .FirstOrDefault(e => e.Id == episodeId);
                        if (ep?.RuntimeMinutes is int mins && mins > 0)
                        {
                            durationSeconds = mins * 60.0;
                        }
                    }
                }

                candidates.Add(new TBDMovies.Application.Services.CommandPaletteContinueItem(
                    item.MovieId,
                    item.ShowId,
                    item.EpisodeId,
                    item.Title,
                    item.Year,
                    item.SeasonNumber,
                    item.EpisodeNumber,
                    item.EpisodeTitle,
                    item.Path,
                    resumeSeconds,
                    durationSeconds,
                    item.StartedAt));
            }

            var topItems = TBDMovies.Application.Services.CommandPaletteCommands.SelectTopContinueWatching(candidates, maxItems: 3);
            if (topItems.Count == 0)
            {
                return Array.Empty<TBDMovies.Application.Services.CommandPaletteContinueItem>();
            }

            return topItems;
        }
        catch
        {
            return Array.Empty<TBDMovies.Application.Services.CommandPaletteContinueItem>();
        }
    }

    private QuickSearchRow[] BuildContinueWatchingPaletteRows(
        IReadOnlyList<TBDMovies.Application.Services.CommandPaletteContinueItem> topItems)
    {
        var continueLabel = LocalizationService.Text("ContinueWatching");
        var playTooltip = LocalizationService.Text("CommandPaletteDirectPlayTooltip");
        return topItems.Select(item =>
        {
            var resumeStamp = item.ResumeSeconds is >= 10.0
                ? LocalizationService.Format("ResumeFromFormat", LocalizationService.Digits(AppServices.FormatResumeTimestamp(item.ResumeSeconds.Value)))
                : null;
            var subtitle = TBDMovies.Application.Services.CommandPaletteCommands.FormatContinueSubtitle(item, continueLabel, resumeStamp);
            string? posterPath = null;
            if (item.MovieId is int mId && mId > 0)
            {
                _quickSearchPosterPaths.TryGetValue((TBDMovies.Application.Services.GlobalSearchEntryKind.Movie, mId), out posterPath);
            }
            else if (item.ShowId is int sId && sId > 0)
            {
                _quickSearchPosterPaths.TryGetValue((TBDMovies.Application.Services.GlobalSearchEntryKind.Show, sId), out posterPath);
            }
            return new QuickSearchRow(
                Entry: null,
                Title: item.Title,
                Subtitle: subtitle,
                ContinueItem: item,
                DirectPlayTooltipText: playTooltip,
                PosterSource: CreateSmallPosterImage(posterPath));
        }).ToArray();
    }

    private QuickSearchRow[] BuildQuickActionRows()
    {
        var category = LocalizationService.Text("CommandPaletteQuickActions");
        return new QuickSearchRow[]
        {
            new(null, LocalizationService.Text("CommandSyncTrakt"), category, CommandId: "sync-trakt"),
            new(null, LocalizationService.Text("AddMedia"), category, CommandId: "add-media", ShortcutHint: "Ctrl+5"),
            new(null, LocalizationService.Text("CheckLibrary"), category, CommandId: "check-library", ShortcutHint: "Ctrl+6"),
            new(null, LocalizationService.Text("CommandOpenOperationsLog"), category, CommandId: "operations-log"),
            new(null, LocalizationService.Text("CommandPickRandom"), category, CommandId: "random-movie"),
            new(null, LocalizationService.Text("CommandShowShortcuts"), category, CommandId: "shortcuts", ShortcutHint: "Ctrl+/"),
            new(null, LocalizationService.Text("Settings"), category, CommandId: "settings", ShortcutHint: "Ctrl+,"),
        };
    }

    private QuickSearchRow[] BuildFilterJumpRows(string rawQuery)
    {
        var matches = TBDMovies.Application.Services.CommandPaletteCommands.MatchFilterJumpCommands(
            rawQuery,
            LocalizationService.Text);
        if (matches.Count == 0)
        {
            return Array.Empty<QuickSearchRow>();
        }

        var category = LocalizationService.Text("CommandPaletteFilterCategory");
        return matches.Select(cmd => new QuickSearchRow(
            Entry: null,
            Title: LocalizationService.Text(cmd.TitleKey),
            Subtitle: category,
            CommandId: cmd.CommandId,
            FilterCommand: cmd)).ToArray();
    }

    private static string GetCommandSearchAliases(string? commandId) => commandId switch
    {
        "sync-trakt" => "sync trakt refresh cloud مزامنة تراكت",
        "add-media" => "add media import scan folder files إضافة وسائط أفلام مسلسلات استيراد",
        "check-library" => "check library scan duplicates missing gaps فحص المكتبة",
        "operations-log" => "operations log undo history journal سجل العمليات التراجع",
        "random-movie" => "random movie pick surprise عشوائي فيلم",
        "shortcuts" => "keyboard shortcuts help keys اختصارات لوحة المفاتيح",
        "settings" => "settings preferences options الإعدادات",
        _ => string.Empty,
    };

    private void PopulateQuickSearchResults(string? rawQuery, bool preserveSelection = false)
    {
        var trimmed = rawQuery?.Trim() ?? string.Empty;
        var generation = ++_quickSearchGeneration;
        // An async landing (index build) repopulates under the user's hands: keep
        // the row they explicitly arrowed to, matched by identity in the new rows.
        var preservedRow = preserveSelection
            ? QuickSearchResultsList.SelectedItem as QuickSearchRow
            : null;

        if (string.IsNullOrEmpty(trimmed))
        {
            // Quick actions immediately; Continue Watching loads in the background (its
            // database reads used to run on the UI thread on every open) and is prepended
            // when ready, if the palette still shows this empty query.
            var quickActionRows = BuildQuickActionRows();
            QuickSearchResultsList.ItemsSource = quickActionRows;
            // Nothing pre-selected yet: a bare Ctrl+K → Enter must not fire the first
            // quick action (Sync Trakt — network + remote mutations) without an explicit
            // arrow/click selection; the Enter handlers no-op when SelectedItem is null.
            // A preserved explicit selection is restored instead (a preserved Continue
            // Watching row is not in this interim list; the CW landing below restores it).
            QuickSearchResultsList.SelectedIndex = preservedRow is null
                ? -1
                : FindQuickSearchRowIndex(quickActionRows, preservedRow);
            QuickSearchEmptyText.Visibility = quickActionRows.Length > 0 ? Visibility.Collapsed : Visibility.Visible;

            _ = Task.Run(LoadContinueWatchingPaletteItems).ContinueWith(task =>
            {
                DispatcherQueue?.TryEnqueue(() =>
                {
                    if (_isClosed
                        || generation != _quickSearchGeneration
                        || QuickSearchOverlay.Visibility != Visibility.Visible
                        || !string.IsNullOrWhiteSpace(QuickSearchBox.Text)
                        || task.IsFaulted
                        || task.IsCanceled
                        || task.Result.Count == 0)
                    {
                        return;
                    }

                    // Whatever the user explicitly selected while Continue Watching
                    // loaded (or before an index-build repopulate) wins over the
                    // pre-selection: Ctrl+K → arrow → Enter must fire their row,
                    // not the Continue Watching row that landed underneath it.
                    var explicitRow = QuickSearchResultsList.SelectedItem as QuickSearchRow
                        ?? preservedRow;
                    var rows = BuildContinueWatchingPaletteRows(task.Result)
                        .Concat(BuildQuickActionRows())
                        .ToArray();
                    QuickSearchResultsList.ItemsSource = rows;
                    QuickSearchResultsList.SelectedIndex = explicitRow is not null
                        ? FindQuickSearchRowIndex(rows, explicitRow)
                        // Pre-select only the Continue Watching row (see above).
                        : rows.Length > 0 && rows[0].ContinueItem is not null ? 0 : -1;
                    QuickSearchEmptyText.Visibility = rows.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
                });
            }, TaskScheduler.Default);
            return;
        }

        var isCommandMode = TBDMovies.Application.Services.CommandPaletteCommands.IsCommandModeQuery(trimmed, out var commandQuery);
        var effectiveQuery = isCommandMode ? commandQuery : trimmed;

        // Filter jumps match with or without the ">" prefix; quick actions
        // match on their localized title or their EN/AR search aliases, so
        // typing "settings"/"sync" (or the Arabic equivalents) finds them.
        var filterRows = effectiveQuery.Length == 0
            ? BuildFilterJumpRows(">")
            : BuildFilterJumpRows(">" + effectiveQuery);
        var actionRows = BuildMatchingQuickActionRows(effectiveQuery);

        var mediaRows = Array.Empty<QuickSearchRow>();
        if (!isCommandMode)
        {
            var matches = TBDMovies.Application.Services.GlobalSearchService.SearchWithContext(trimmed, _quickSearchEntries, maxResults: 12);
            var playTooltip = LocalizationService.Text("CommandPaletteDirectPlayTooltip");
            mediaRows = matches.Select(m =>
            {
                var formattedYear = m.Entry.Year is > 0
                    ? LocalizationService.Digits(m.Entry.Year.Value.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    : null;
                var subtitle = TBDMovies.Application.Services.GlobalSearchService.FormatSubtitle(m, formattedYear);
                _quickSearchPosterPaths.TryGetValue((m.Entry.Kind, m.Entry.Id), out var posterPath);
                return new QuickSearchRow(
                    m.Entry,
                    m.Entry.Title,
                    subtitle,
                    DirectPlayTooltipText: playTooltip,
                    PosterSource: CreateSmallPosterImage(posterPath));
            }).ToArray();
        }

        // Media matches keep the top slots (Enter still opens the best title
        // match); command rows follow. In ">" command mode there are no media
        // rows, so commands lead.
        var allRows = mediaRows
            .Concat(filterRows.Take(6))
            .Concat(actionRows)
            .ToArray();

        QuickSearchResultsList.ItemsSource = allRows;
        if (allRows.Length > 0)
        {
            // Typing resets to the best match; an async landing instead restores the
            // explicit selection, and if that row vanished from the new index it
            // selects nothing rather than letting Enter fire a different row.
            QuickSearchResultsList.SelectedIndex = preservedRow is null
                ? 0
                : FindQuickSearchRowIndex(allRows, preservedRow);
            QuickSearchEmptyText.Visibility = Visibility.Collapsed;
        }
        else
        {
            QuickSearchResultsList.SelectedIndex = -1;
            QuickSearchEmptyText.Visibility = Visibility.Visible;
        }
    }

    private static int FindQuickSearchRowIndex(QuickSearchRow[] rows, QuickSearchRow wanted)
    {
        for (var i = 0; i < rows.Length; i++)
        {
            if (IsSameQuickSearchRow(rows[i], wanted))
            {
                return i;
            }
        }

        return -1;
    }

    private static bool IsSameQuickSearchRow(QuickSearchRow a, QuickSearchRow b)
    {
        if (a.Entry is not null || b.Entry is not null)
        {
            return a.Entry is not null && b.Entry is not null
                && a.Entry.Kind == b.Entry.Kind && a.Entry.Id == b.Entry.Id;
        }

        if (a.ContinueItem is not null || b.ContinueItem is not null)
        {
            return a.ContinueItem is not null && b.ContinueItem is not null
                && a.ContinueItem.MovieId == b.ContinueItem.MovieId
                && a.ContinueItem.ShowId == b.ContinueItem.ShowId
                && a.ContinueItem.EpisodeId == b.ContinueItem.EpisodeId;
        }

        // Quick actions and filter jumps are identified by command id; the
        // FilterCommand presence separates a filter jump from a quick action
        // that happens to share an id.
        return a.CommandId is not null
            && string.Equals(a.CommandId, b.CommandId, StringComparison.Ordinal)
            && (a.FilterCommand is null) == (b.FilterCommand is null);
    }

    private QuickSearchRow[] BuildMatchingQuickActionRows(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return BuildQuickActionRows();
        }

        var normalizedQuery = TBDMovies.Application.Services.CommandPaletteCommands.NormalizeForBilingualSearch(query.Trim());
        return BuildQuickActionRows()
            .Where(row =>
                TBDMovies.Application.Services.CommandPaletteCommands.NormalizeForBilingualSearch(row.Title)
                    .Contains(normalizedQuery, StringComparison.CurrentCultureIgnoreCase)
                || TBDMovies.Application.Services.CommandPaletteCommands.NormalizeForBilingualSearch(GetCommandSearchAliases(row.CommandId))
                    .Contains(normalizedQuery, StringComparison.CurrentCultureIgnoreCase))
            .ToArray();
    }

    private static bool IsControlModifierDown()
    {
        var ctrlState = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control);
        return (ctrlState & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;
    }

    private Microsoft.UI.Xaml.Media.ImageSource? CreateSmallPosterImage(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        if (_quickSearchPosterCache.TryGetValue(path, out var cached))
        {
            return cached;
        }

        try
        {
            var image = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(path))
            {
                DecodePixelWidth = 56,
                DecodePixelType = Microsoft.UI.Xaml.Media.Imaging.DecodePixelType.Logical,
            };
            // Bounded: a long typing session across a large library must not retain every
            // decoded poster for the life of the window.
            if (_quickSearchPosterCache.Count >= 256)
            {
                _quickSearchPosterCache.Clear();
            }
            _quickSearchPosterCache[path] = image;
            return image;
        }
        catch
        {
            return null;
        }
    }

    private void QuickSearchBox_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape)
        {
            CloseQuickSearch();
            e.Handled = true;
            return;
        }

        if (e.Key == Windows.System.VirtualKey.Down && QuickSearchResultsList.Items.Count > 0)
        {
            var next = Math.Min(QuickSearchResultsList.SelectedIndex + 1, QuickSearchResultsList.Items.Count - 1);
            QuickSearchResultsList.SelectedIndex = next < 0 ? 0 : next;
            QuickSearchResultsList.ScrollIntoView(QuickSearchResultsList.SelectedItem);
            e.Handled = true;
            return;
        }

        if (e.Key == Windows.System.VirtualKey.Up && QuickSearchResultsList.Items.Count > 0)
        {
            var prev = Math.Max(QuickSearchResultsList.SelectedIndex - 1, 0);
            QuickSearchResultsList.SelectedIndex = prev;
            QuickSearchResultsList.ScrollIntoView(QuickSearchResultsList.SelectedItem);
            e.Handled = true;
            return;
        }

        if (e.Key == Windows.System.VirtualKey.Enter && QuickSearchResultsList.SelectedItem is QuickSearchRow row)
        {
            if (IsControlModifierDown() && row.CanDirectPlay)
            {
                _ = DirectPlayQuickSearchRowAsync(row);
            }
            else
            {
                ExecuteQuickSearchRow(row);
            }
            e.Handled = true;
        }
    }

    private void QuickSearchResultsList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is QuickSearchRow row)
        {
            ExecuteQuickSearchRow(row);
        }
    }

    private void QuickSearchResultsList_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter && QuickSearchResultsList.SelectedItem is QuickSearchRow row)
        {
            if (IsControlModifierDown() && row.CanDirectPlay)
            {
                _ = DirectPlayQuickSearchRowAsync(row);
            }
            else
            {
                ExecuteQuickSearchRow(row);
            }
            e.Handled = true;
        }
    }

    private void QuickSearchDirectPlay_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: QuickSearchRow row } && row.CanDirectPlay)
        {
            // RoutedEventArgs has no Handled in WinUI; the DirectPlay
            // in-flight guard covers a click also surfacing as ItemClick.
            _ = DirectPlayQuickSearchRowAsync(row);
        }
    }

    private void ExecuteQuickSearchRow(QuickSearchRow row)
    {
        if (row.ContinueItem is { } continueItem)
        {
            if (continueItem.IsPlayable)
            {
                _ = DirectPlayQuickSearchRowAsync(row);
            }
            else
            {
                OpenContinueWatchingFallback(continueItem);
            }
            return;
        }

        if (row.FilterCommand is { } filterCommand)
        {
            CloseQuickSearch(restoreFocus: false);
            ExecuteFilterJumpCommand(filterCommand);
            return;
        }

        if (!string.IsNullOrWhiteSpace(row.CommandId))
        {
            CloseQuickSearch(restoreFocus: false);
            ExecutePaletteCommand(row.CommandId);
            return;
        }

        if (row.Entry is not null)
        {
            OpenQuickSearchEntry(row.Entry);
        }
    }

    private void ExecuteFilterJumpCommand(TBDMovies.Application.Services.CommandPaletteFilterCommand filterCommand)
    {
        if (filterCommand.LibraryFilter is not null)
        {
            OpenLibraryWithFilter(this, filterCommand.LibraryFilter);
            return;
        }

        if (!string.IsNullOrWhiteSpace(filterCommand.SystemListKey))
        {
            Navigate("lists");
            GetMyListsPage().SelectSystemList(filterCommand.SystemListKey);
        }
    }

    private void OpenContinueWatchingFallback(TBDMovies.Application.Services.CommandPaletteContinueItem item)
    {
        CloseQuickSearch(restoreFocus: false);
        if (item.MovieId is int movieId && movieId > 0)
        {
            if (_currentPage is not (MovieDetailsPage or TVShowDetailsPage))
            {
                _detailsReturnDestination = ReturnDestinationFor(_currentPage);
            }
            var details = GetMovieDetailsPage();
            details.SetReturnDestination(_detailsReturnDestination);
            details.LoadMovie(movieId);
            Navigate("details");
        }
        else if (item.ShowId is int showId && showId > 0)
        {
            if (_currentPage is not (MovieDetailsPage or TVShowDetailsPage))
            {
                _detailsReturnDestination = ReturnDestinationFor(_currentPage);
            }
            var details = GetShowDetailsPage();
            details.SetReturnDestination(_detailsReturnDestination);
            details.LoadShow(showId);
            Navigate("show");
        }
    }

    private async Task DirectPlayQuickSearchRowAsync(QuickSearchRow row)
    {
        if (!AppServices.IsAvailable) return;
        // A second queued Enter/click must not launch playback twice.
        if (System.Threading.Interlocked.Exchange(ref _directPlayInFlight, 1) == 1) return;
        try
        {
            await DirectPlayQuickSearchRowCoreAsync(row);
        }
        finally
        {
            System.Threading.Volatile.Write(ref _directPlayInFlight, 0);
        }
    }

    private async Task DirectPlayQuickSearchRowCoreAsync(QuickSearchRow row)
    {
        CloseQuickSearch(restoreFocus: false);

        // BuildDirectPlayTarget is synchronous database reads; keep them off the UI thread.
        var target = await Task.Run(() => BuildDirectPlayTarget(row));
        if (target is null || string.IsNullOrWhiteSpace(target.FilePath))
        {
            AppToastService.Show(LocalizationService.Text("PlaybackFailed"), InfoBarSeverity.Warning);
            return;
        }

        try
        {
            var started = await AppServices.PlaybackTracking.StartPlaybackAsync(target, System.Threading.CancellationToken.None);
            if (started)
            {
                return;
            }

            var result = await AppServices.PlayMediaFileAsync(target.FilePath, System.Threading.CancellationToken.None);
            if (result.ErrorCode == "PlaybackActivityNotSaved")
            {
                AppToastService.Show(LocalizationService.Text("PlaybackActivityNotSaved"), InfoBarSeverity.Warning);
                return;
            }

            if (result.Status == TBDMovies.Domain.Library.Availability.AvailabilityInspectionStatus.Present)
            {
                return;
            }

            if (result.Status == TBDMovies.Domain.Library.Availability.AvailabilityInspectionStatus.StorageUnavailable)
            {
                AppToastService.Show(LocalizationService.Text("StorageUnavailable"), InfoBarSeverity.Warning);
            }
            else
            {
                AppToastService.Show(LocalizationService.Text("PlaybackFailed"), InfoBarSeverity.Warning);
            }
        }
        catch (Exception ex)
        {
            SecurityDiagnostics.Record("MainWindow.CommandPaletteDirectPlay", ex, AppServices.DataFolder);
            AppToastService.Show(LocalizationService.Text("PlaybackFailed"), InfoBarSeverity.Error);
        }
    }

    private static TBDMovies.Application.Playback.PlaybackMediaTarget? BuildDirectPlayTarget(QuickSearchRow row)
    {
        if (row.ContinueItem is { } item && !string.IsNullOrWhiteSpace(item.FilePath))
        {
            if (item.MovieId is int movieId && movieId > 0)
            {
                var mediaFileId = 0;
                try
                {
                    var files = AppServices.MediaFilesForMovie(movieId);
                    var matched = files.FirstOrDefault(f => string.Equals(f.CurrentPath, item.FilePath, StringComparison.OrdinalIgnoreCase));
                    mediaFileId = matched?.Id ?? 0;
                }
                catch
                {
                    mediaFileId = 0;
                }

                int? movieTmdbId = null;
                try { movieTmdbId = AppServices.GetMovieTmdbId(movieId); }
                catch { movieTmdbId = null; }

                return new TBDMovies.Application.Playback.PlaybackMediaTarget(
                    MediaFileId: mediaFileId,
                    FilePath: item.FilePath,
                    TotalDurationSeconds: item.DurationSeconds,
                    IsMovie: true,
                    MovieId: movieId,
                    MovieTmdbId: movieTmdbId,
                    MovieTitle: item.Title,
                    MovieYear: item.Year is > 0 ? item.Year : null);
            }

            if (item.EpisodeId is int episodeId && episodeId > 0)
            {
                var mediaFileId = 0;
                if (item.ShowId is int showId && showId > 0)
                {
                    try
                    {
                        var filesByEpisode = AppServices.ListEpisodeMediaFilesByShow(showId);
                        if (filesByEpisode.TryGetValue(episodeId, out var files))
                        {
                            var matched = files.FirstOrDefault(f => string.Equals(f.CurrentPath, item.FilePath, StringComparison.OrdinalIgnoreCase));
                            mediaFileId = matched?.Id ?? 0;
                        }
                    }
                    catch
                    {
                        mediaFileId = 0;
                    }
                }

                int? showTmdbId = null;
                if (item.ShowId is int sid && sid > 0)
                {
                    try { showTmdbId = AppServices.GetShowTmdbId(sid); }
                    catch { showTmdbId = null; }
                }

                return new TBDMovies.Application.Playback.PlaybackMediaTarget(
                    MediaFileId: mediaFileId,
                    FilePath: item.FilePath,
                    TotalDurationSeconds: item.DurationSeconds,
                    IsMovie: false,
                    EpisodeId: episodeId,
                    ShowTmdbId: showTmdbId,
                    ShowTitle: item.Title,
                    ShowYear: item.Year is > 0 ? item.Year : null,
                    SeasonNumber: item.SeasonNumber,
                    EpisodeNumber: item.EpisodeNumber,
                    EpisodeTitle: item.EpisodeTitle);
            }
        }

        if (row.Entry is not { } entry)
        {
            return null;
        }

        if (entry.Kind == TBDMovies.Application.Services.GlobalSearchEntryKind.Movie)
        {
            try
            {
                var files = AppServices.MediaFilesForMovie(entry.Id);
                var file = files.FirstOrDefault(f => f.Status == TBDMovies.Domain.Library.Movies.MediaFileStatus.Present)
                    ?? files.FirstOrDefault();
                var filePath = file?.CurrentPath ?? TBDMovies.Application.Services.CommandPaletteCommands.GetPrimaryLocalFilePath(entry);
                if (string.IsNullOrWhiteSpace(filePath)) return null;

                int? movieTmdbId = null;
                try { movieTmdbId = AppServices.GetMovieTmdbId(entry.Id); }
                catch { movieTmdbId = null; }

                double? durationSeconds = entry.RuntimeMinutes is > 0 ? entry.RuntimeMinutes.Value * 60.0 : null;
                return new TBDMovies.Application.Playback.PlaybackMediaTarget(
                    MediaFileId: file?.Id ?? 0,
                    FilePath: filePath,
                    TotalDurationSeconds: durationSeconds,
                    IsMovie: true,
                    MovieId: entry.Id,
                    MovieTmdbId: movieTmdbId,
                    MovieTitle: entry.Title,
                    MovieYear: entry.Year is > 0 ? entry.Year : null);
            }
            catch
            {
                return null;
            }
        }

        if (entry.Kind == TBDMovies.Application.Services.GlobalSearchEntryKind.Episode)
        {
            var filePath = TBDMovies.Application.Services.CommandPaletteCommands.GetPrimaryLocalFilePath(entry);
            if (string.IsNullOrWhiteSpace(filePath)) return null;

            var mediaFileId = 0;
            int? showTmdbId = null;
            if (entry.ShowId is int showId && showId > 0)
            {
                try
                {
                    var filesByEpisode = AppServices.ListEpisodeMediaFilesByShow(showId);
                    if (filesByEpisode.TryGetValue(entry.Id, out var files))
                    {
                        var matched = files.FirstOrDefault(f => string.Equals(f.CurrentPath, filePath, StringComparison.OrdinalIgnoreCase))
                            ?? files.FirstOrDefault();
                        mediaFileId = matched?.Id ?? 0;
                    }
                    showTmdbId = AppServices.GetShowTmdbId(showId);
                }
                catch
                {
                    mediaFileId = 0;
                }
            }

            double? durationSeconds = entry.RuntimeMinutes is > 0 ? entry.RuntimeMinutes.Value * 60.0 : null;
            return new TBDMovies.Application.Playback.PlaybackMediaTarget(
                MediaFileId: mediaFileId,
                FilePath: filePath,
                TotalDurationSeconds: durationSeconds,
                IsMovie: false,
                EpisodeId: entry.Id,
                ShowTmdbId: showTmdbId,
                ShowTitle: entry.Title,
                ShowYear: entry.Year is > 0 ? entry.Year : null,
                SeasonNumber: entry.SeasonNumber,
                EpisodeNumber: entry.EpisodeNumber);
        }

        if (entry.Kind == TBDMovies.Application.Services.GlobalSearchEntryKind.Show)
        {
            try
            {
                var details = AppServices.Tv.GetShowDetails(entry.Id);
                var filesByEpisode = AppServices.ListEpisodeMediaFilesByShow(entry.Id);
                var allEpisodes = details.Seasons
                    .OrderBy(s => s.Number)
                    .SelectMany(s => s.Episodes.OrderBy(ep => ep.Number).Select(ep => (Season: s.Number, Episode: ep)))
                    .Where(x => filesByEpisode.TryGetValue(x.Episode.Id, out var epFiles) && epFiles.Count > 0)
                    .ToArray();

                if (allEpisodes.Length == 0) return null;

                var chosen = allEpisodes.FirstOrDefault(x => !x.Episode.Watched);
                if (chosen.Episode is null)
                {
                    chosen = allEpisodes[0];
                }

                var epFileList = filesByEpisode[chosen.Episode.Id];
                var file = epFileList.FirstOrDefault(f => f.Status == TBDMovies.Domain.Library.Movies.MediaFileStatus.Present)
                    ?? epFileList[0];
                if (string.IsNullOrWhiteSpace(file.CurrentPath)) return null;

                int? showTmdbId = null;
                try { showTmdbId = AppServices.GetShowTmdbId(entry.Id); }
                catch { showTmdbId = null; }

                double? durationSeconds = chosen.Episode.RuntimeMinutes is > 0 ? chosen.Episode.RuntimeMinutes.Value * 60.0 : null;
                return new TBDMovies.Application.Playback.PlaybackMediaTarget(
                    MediaFileId: file.Id,
                    FilePath: file.CurrentPath,
                    TotalDurationSeconds: durationSeconds,
                    IsMovie: false,
                    EpisodeId: chosen.Episode.Id,
                    ShowTmdbId: showTmdbId,
                    ShowTitle: entry.Title,
                    ShowYear: entry.Year is > 0 ? entry.Year : null,
                    SeasonNumber: chosen.Season,
                    EpisodeNumber: chosen.Episode.Number,
                    EpisodeTitle: chosen.Episode.Title);
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    private void ExecutePaletteCommand(string commandId)
    {
        switch (commandId)
        {
            case "sync-trakt":
                _ = TriggerTraktSyncFromPaletteAsync();
                break;
            case "add-media":
                Navigate("add");
                break;
            case "check-library":
                Navigate("check");
                break;
            case "operations-log":
                Navigate("operations");
                break;
            case "random-movie":
                Navigate("library");
                GetLibraryPage().TriggerRandomPicker();
                break;
            case "shortcuts":
                _ = ShowKeyboardShortcutsDialogAsync();
                break;
            case "settings":
                Navigate("settings");
                break;
        }
    }

    private async Task TriggerTraktSyncFromPaletteAsync()
    {
        if (!AppServices.IsAvailable) return;
        var trakt = AppServices.Trakt;
        if (trakt is null || !trakt.GetSyncState().AuthState.IsConnected)
        {
            AppToastService.Show(
                LocalizationService.Text("CommandSyncTrakt"),
                InfoBarSeverity.Informational,
                LocalizationService.Text("ConnectTraktAction"),
                () => Navigate("settings:trakt"));
            return;
        }

        if (trakt.GetSyncState().IsSyncing) return;

        AppToastService.Show(LocalizationService.Text("TraktSyncStartedToast"), InfoBarSeverity.Informational);

        try
        {
            var result = await Task.Run(async () => await trakt.SyncAsync(System.Threading.CancellationToken.None));
            if (result.Success)
            {
                AppToastService.Show(LocalizationService.Text("TraktSyncCompletedToast"), InfoBarSeverity.Success);
            }
            else
            {
                AppToastService.Show(
                    string.IsNullOrWhiteSpace(result.AbortReason)
                        ? LocalizationService.Text("TraktSyncFailedToast")
                        : result.AbortReason,
                    InfoBarSeverity.Warning);
            }
        }
        catch (Exception ex)
        {
            SecurityDiagnostics.Record("MainWindow.PaletteSyncTrakt", ex, AppServices.DataFolder);
            AppToastService.Show(LocalizationService.Text("TraktSyncFailedToast"), InfoBarSeverity.Error);
        }
    }

    private async Task ShowKeyboardShortcutsDialogAsync()
    {
        if (_isClosed || ContentDialogCoordinator.IsOpen || RootGrid.XamlRoot is null) return;

        var fontFamily = new FontFamily(LocalizationService.FontFamily);
        var rootPanel = new StackPanel { Spacing = 14, MinWidth = 420 };

        void AddSection(string headingKey, (string Keys, string DescriptionKey)[] items)
        {
            var section = new StackPanel { Spacing = 8 };
            section.Children.Add(new TextBlock
            {
                Text = LocalizationService.Text(headingKey),
                FontFamily = fontFamily,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = ThemeService.ResolveThemeBrush("AccentTextFillColorPrimaryBrush"),
            });

            foreach (var (keys, descKey) in items)
            {
                var rowGrid = new Grid { ColumnSpacing = 12 };
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var descBlock = new TextBlock
                {
                    Text = LocalizationService.Text(descKey),
                    FontFamily = fontFamily,
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(descBlock, 0);

                var badge = new Border
                {
                    Padding = new Thickness(8, 3, 8, 3),
                    CornerRadius = new CornerRadius(4),
                    VerticalAlignment = VerticalAlignment.Center,
                    FlowDirection = FlowDirection.LeftToRight,
                    Background = ThemeService.ResolveThemeBrush("ControlFillColorSecondaryBrush"),
                    BorderBrush = ThemeService.ResolveThemeBrush("ControlStrokeColorDefaultBrush"),
                    BorderThickness = new Thickness(1),
                    Child = new TextBlock
                    {
                        Text = keys,
                        FontSize = 12,
                        Foreground = ThemeService.ResolveThemeBrush("TextFillColorSecondaryBrush"),
                    },
                };
                Grid.SetColumn(badge, 1);

                rowGrid.Children.Add(descBlock);
                rowGrid.Children.Add(badge);
                section.Children.Add(rowGrid);
            }

            rootPanel.Children.Add(section);
        }

        AddSection("ShortcutsSearchHeading", new[]
        {
            ("Ctrl+K", "ShortcutQuickSearchDesc"),
            ("Ctrl+F", "ShortcutPageSearchDesc"),
        });

        AddSection("ShortcutsNavigationHeading", new[]
        {
            ("Ctrl+1..7", "ShortcutSwitchPagesDesc"),
            ("Ctrl+,", "ShortcutOpenSettingsDesc"),
            ("Esc / Backspace", "ShortcutGoBackDesc"),
            ("← / →", "ShortcutSwitchSeasonsDesc"),
            ("Ctrl+/ · ?", "CommandShowShortcuts"),
        });

        AddSection("ShortcutsActionsHeading", new[]
        {
            ("Ctrl+P", "ShortcutPlayDesc"),
            ("Ctrl+A", "ShortcutSelectAllDesc"),
            ("F2", "ShortcutRenameDesc"),
        });

        var dialog = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            RequestedTheme = ThemeService.ElementTheme,
            FlowDirection = LocalizationService.FlowDirection,
            Title = LocalizationService.Text("CommandShowShortcuts"),
            CloseButtonText = LocalizationService.Text("Close"),
            Content = new ScrollViewer
            {
                MaxHeight = 460,
                Padding = new Thickness(0, 0, 18, 0),
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = rootPanel,
            },
        };

        try
        {
            await ContentDialogCoordinator.ShowAsync(dialog);
        }
        catch (Exception)
        {
            // Window may close while dialog is queued.
        }
    }

    private void WirePlaybackTracking()
    {
        if (_isPlaybackTrackingWired || !AppServices.IsAvailable) return;
        AppServices.PlaybackTracking.PlaybackStarted += OnPlaybackStarted;
        AppServices.PlaybackTracking.PlaybackEnded += OnPlaybackEnded;
        _isPlaybackTrackingWired = true;
        UpdateLiveTrackingPill(AppServices.PlaybackTracking.IsTrackingActive);
    }

    private void UnwirePlaybackTracking()
    {
        if (!_isPlaybackTrackingWired) return;
        _isPlaybackTrackingWired = false;
        if (AppServices.IsAvailable)
        {
            AppServices.PlaybackTracking.PlaybackStarted -= OnPlaybackStarted;
            AppServices.PlaybackTracking.PlaybackEnded -= OnPlaybackEnded;
        }
    }

    private void OnPlaybackStarted(object? sender, TBDMovies.Application.Playback.PlaybackMediaTarget target)
        => UpdateLiveTrackingPill(true);

    private void OnPlaybackEnded(object? sender, int mediaFileId)
        => UpdateLiveTrackingPill(false);

    private void UpdateLiveTrackingPill(bool isTracking)
    {
        if (_isClosed || LiveTrackingPill is null) return;
        void Apply()
        {
            if (_isClosed || LiveTrackingPill is null) return;
            LiveTrackingPill.Visibility = isTracking ? Visibility.Visible : Visibility.Collapsed;
        }

        if (DispatcherQueue.HasThreadAccess) Apply();
        else DispatcherQueue.TryEnqueue(Apply);
    }

    private void NavigateFromService(string destination)
    {
        if (_isClosed || string.IsNullOrWhiteSpace(destination)) return;
        void Run()
        {
            if (_isClosed || !AppServices.IsAvailable) return;
            CloseQuickSearch(restoreFocus: false);
            if (destination == "movie-rename")
            {
                GetMovieDetailsPage().OpenRenameFileDialog();
                return;
            }
            if (destination == "discover-features")
            {
                _ = ShowDiscoverFeaturesDialogAsync();
                return;
            }
            if (destination == "quick-search")
            {
                OpenQuickSearch();
                return;
            }
            if (destination == "random-movie")
            {
                Navigate("library");
                GetLibraryPage().TriggerRandomPicker();
                return;
            }
            Navigate(destination);
        }

        if (DispatcherQueue.HasThreadAccess) Run();
        else DispatcherQueue.TryEnqueue(Run);
    }

    private void QuickSearchBackdrop_PointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        => CloseQuickSearch();

    private void QuickSearchCard_PointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
        => e.Handled = true;

    private void OpenQuickSearchEntry(TBDMovies.Application.Services.GlobalSearchEntry entry)
    {
        CloseQuickSearch(restoreFocus: false);
        switch (entry.Kind)
        {
            case TBDMovies.Application.Services.GlobalSearchEntryKind.Movie:
                if (_currentPage is not (MovieDetailsPage or TVShowDetailsPage))
                {
                    _detailsReturnDestination = ReturnDestinationFor(_currentPage);
                }
                var movieDetails = GetMovieDetailsPage();
                movieDetails.SetReturnDestination(_detailsReturnDestination);
                movieDetails.LoadMovie(entry.Id);
                Navigate("details");
                break;
            case TBDMovies.Application.Services.GlobalSearchEntryKind.Show:
                if (_currentPage is not (MovieDetailsPage or TVShowDetailsPage))
                {
                    _detailsReturnDestination = ReturnDestinationFor(_currentPage);
                }
                var showDetails = GetShowDetailsPage();
                showDetails.SetReturnDestination(_detailsReturnDestination);
                showDetails.LoadShow(entry.Id);
                Navigate("show");
                break;
            case TBDMovies.Application.Services.GlobalSearchEntryKind.CustomList:
                Navigate("lists");
                GetMyListsPage().SelectCustomList(entry.Id);
                break;
        }
    }

    private void RootGrid_DragOver(object sender, DragEventArgs e)
    {
        if (StartupSplashOverlay.Visibility == Visibility.Visible || !AppServices.IsAvailable
            || ContentDialogCoordinator.IsOpen)
        {
            e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.None;
            return;
        }

        if (e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
        }
    }

    private async void RootGrid_Drop(object sender, DragEventArgs e)
    {
        if (StartupSplashOverlay.Visibility == Visibility.Visible || !AppServices.IsAvailable) return;
        if (!e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)) return;

        var deferral = e.GetDeferral();
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            if (_isClosed) return;
            var paths = items
                .Select(item => item.Path)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .ToArray();

            if (paths.Length == 0) return;
            // A drop behind a modal dialog, or while Add Media is busy, used to navigate and
            // then silently no-op. Say so instead, and stay on the current page.
            var addMediaPage = GetAddMediaPage();
            if (ContentDialogCoordinator.IsOpen || addMediaPage.IsBusyForDrop)
            {
                AppToastService.Show(LocalizationService.Text("AddMediaBusyDrop"), InfoBarSeverity.Warning);
                return;
            }
            CloseQuickSearch(restoreFocus: false);
            addMediaPage.SuppressNextAutoScan();
            Navigate("add");
            await addMediaPage.ImportDroppedPathsAsync(paths);
        }
        catch (Exception ex)
        {
            TBDMovies.Application.Diagnostics.SecurityDiagnostics.Record("DragDropImport", ex, AppServices.DataFolder);
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void ShowGlobalToast(string message, InfoBarSeverity severity, string? actionLabel, Action? onAction)
    {
        if (_isClosed || GlobalStatusInfoBar is null) return;

        void Present()
        {
            if (_isClosed || GlobalStatusInfoBar is null) return;
            GlobalStatusInfoBar.FlowDirection = LocalizationService.FlowDirection;
            GlobalStatusInfoBar.Severity = severity;
            GlobalStatusInfoBar.Message = message;

            var hasAction = !string.IsNullOrWhiteSpace(actionLabel) && onAction is not null;
            _globalToastAction = hasAction ? onAction : null;
            if (GlobalStatusActionButton is not null)
            {
                GlobalStatusActionButton.Content = hasAction ? actionLabel : null;
                GlobalStatusActionButton.Visibility = hasAction ? Visibility.Visible : Visibility.Collapsed;
            }

            GlobalStatusInfoBar.Visibility = Visibility.Visible;
            GlobalStatusInfoBar.IsOpen = true;
            TBDMovies.UI.Helpers.MotionHelper.AnimateToastEntrance(GlobalStatusInfoBar);

            _globalToastTimer?.Stop();
            // Audit 2026-12-28 L9: capture this toast's timer; a queued tick
            // from a replaced timer must not stop/hide the newer toast.
            var toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(hasAction ? 5.5 : 3.5) };
            _globalToastTimer = toastTimer;
            toastTimer.Tick += (_, _) =>
            {
                toastTimer.Stop();
                if (_isClosed || !ReferenceEquals(_globalToastTimer, toastTimer))
                {
                    return;
                }
                _globalToastAction = null;
                if (GlobalStatusActionButton is not null)
                {
                    GlobalStatusActionButton.Visibility = Visibility.Collapsed;
                }
                if (GlobalStatusInfoBar is not null)
                {
                    GlobalStatusInfoBar.IsOpen = false;
                    GlobalStatusInfoBar.Visibility = Visibility.Collapsed;
                }
            };
            toastTimer.Start();
        }

        if (DispatcherQueue.HasThreadAccess)
        {
            Present();
        }
        else
        {
            DispatcherQueue.TryEnqueue(Present);
        }
    }

    private void GlobalStatusActionButton_Click(object sender, RoutedEventArgs e)
    {
        var action = _globalToastAction;
        _globalToastAction = null;
        _globalToastTimer?.Stop();
        if (GlobalStatusActionButton is not null)
        {
            GlobalStatusActionButton.Visibility = Visibility.Collapsed;
        }
        if (GlobalStatusInfoBar is not null)
        {
            GlobalStatusInfoBar.IsOpen = false;
            GlobalStatusInfoBar.Visibility = Visibility.Collapsed;
        }

        try
        {
            action?.Invoke();
        }
        catch (Exception ex)
        {
            SecurityDiagnostics.Record("MainWindow.GlobalStatusAction", ex, AppServices.DataFolder);
        }
    }

    private void GlobalStatusInfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        _globalToastTimer?.Stop();
        _globalToastAction = null;
        if (GlobalStatusActionButton is not null)
        {
            GlobalStatusActionButton.Visibility = Visibility.Collapsed;
        }
        sender.Visibility = Visibility.Collapsed;
    }
}

public sealed record QuickSearchRow(
    TBDMovies.Application.Services.GlobalSearchEntry? Entry,
    string Title,
    string Subtitle,
    string? CommandId = null,
    string? ShortcutHint = null,
    TBDMovies.Application.Services.CommandPaletteContinueItem? ContinueItem = null,
    TBDMovies.Application.Services.CommandPaletteFilterCommand? FilterCommand = null,
    string? DirectPlayTooltipText = null,
    Microsoft.UI.Xaml.Media.ImageSource? PosterSource = null)
{
    public Visibility PosterVisibility =>
        PosterSource is not null ? Visibility.Visible : Visibility.Collapsed;

    public Visibility IconFallbackVisibility =>
        PosterSource is null ? Visibility.Visible : Visibility.Collapsed;

    public bool CanDirectPlay =>
        (ContinueItem?.IsPlayable ?? false)
        || TBDMovies.Application.Services.CommandPaletteCommands.CanDirectPlay(Entry);

    public Visibility DirectPlayVisibility =>
        CanDirectPlay ? Visibility.Visible : Visibility.Collapsed;

    public string DirectPlayTooltip =>
        string.IsNullOrWhiteSpace(DirectPlayTooltipText) ? "Play (Ctrl+Enter)" : DirectPlayTooltipText;

    public Visibility ShortcutHintVisibility =>
        string.IsNullOrWhiteSpace(ShortcutHint) ? Visibility.Collapsed : Visibility.Visible;

    public string IconGlyph
    {
        get
        {
            if (ContinueItem is not null)
            {
                return "\uE768";
            }

            if (FilterCommand is not null)
            {
                return FilterCommand.IconGlyph;
            }

            return CommandId switch
            {
                "sync-trakt" => "\uE895",
                "add-media" => "\uE710",
                "check-library" => "\uE73E",
                "operations-log" => "\uE81C",
                "random-movie" => "\uE8B1",
                "shortcuts" => "\uE765",
                "settings" => "\uE713",
                _ => Entry?.Kind switch
                {
                    TBDMovies.Application.Services.GlobalSearchEntryKind.Movie => "\uE8B2",
                    TBDMovies.Application.Services.GlobalSearchEntryKind.Show => "\uE7F4",
                    TBDMovies.Application.Services.GlobalSearchEntryKind.Episode => "\uE768",
                    TBDMovies.Application.Services.GlobalSearchEntryKind.CustomList => "\uE8FD",
                    _ => "\uE721",
                },
            };
        }
    }
}
