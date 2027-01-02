using System.Diagnostics;
using System.Runtime.InteropServices;
using TBDMovies.Application.Diagnostics;
using TBDMovies.UI.Services;
using Microsoft.UI.Xaml;

namespace TBDMovies.UI;

public partial class App : Microsoft.UI.Xaml.Application
{
    private static System.Threading.Mutex? _appMutex;
    // Audit 2026-12-28 M3: thread that owns _appMutex (Mutex.ReleaseMutex is
    // thread-affine); -1 when this process does not own it.
    private static int _appMutexOwnerThreadId = -1;
    private Window? _window;

    public App()
    {
        this.InitializeComponent();
        UnhandledException += OnUnhandledException;
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var launchSw = Stopwatch.StartNew();

        // Claim single-instance ownership before any window exists. A second TBDMovies process must not
        // open a normal (empty) window it can never fill: the library is already owned, so migration,
        // recovery and every database read are refused. Bring the existing running instance to front
        // and exit cleanly instead. This never weakens LibraryInstanceGuard - it acts on the same refusal, only earlier.
        // Audit 2026-12-28 H2(b): the claim touches AppServices.DataFolder's
        // static initializer (legacy-folder migration, test-root validation)
        // and the instance guard; a throw here previously escaped async void
        // OnLaunched before any window or failure dialog existed.
        try
        {
        if (!AppServices.TryClaimSingleInstance())
        {
            if (TryActivateExistingInstance())
            {
                Environment.Exit(0);
                return;
            }

            // If a zombie process was terminated, retry claiming ownership across a short backoff window
            // to allow Windows kernel / antivirus filter drivers to release file handles.
            var claimed = false;
            for (var retry = 0; retry < 5; retry++)
            {
                await Task.Delay(150);
                if (AppServices.TryClaimSingleInstance())
                {
                    claimed = true;
                    break;
                }
            }

            if (!claimed)
            {
                Environment.Exit(0);
                return;
            }
        }
        }
        catch (Exception claimError)
        {
            try { AppDiagnosticsLog.Record("App.OnLaunched.Claim", claimError.ToString()); } catch { }
            ShowStartupFailureWindow();
            return;
        }

        // Hold named Win32 mutex for process lifetime so Inno Setup installer/uninstaller detects running application
        try
        {
            // Audit 2026-12-28 M3: only keep (and later release) the mutex
            // when this process actually created/owns it. A process that
            // claimed a different library while another instance owns the
            // name must not ReleaseMutex a mutex it never owned.
            var mutex = new System.Threading.Mutex(true, "TBDMovies_SingleInstance_Mutex", out var createdNew);
            if (createdNew)
            {
                _appMutex = mutex;
                _appMutexOwnerThreadId = System.Threading.Thread.CurrentThread.ManagedThreadId;
            }
            else
            {
                mutex.Dispose();
            }
        }
        catch
        {
            // Non-fatal if OS restricts named mutex creation
        }

        try
        {
            StartupTelemetry.PreInitMs = launchSw.ElapsedMilliseconds;

            // Start database migrations, service wiring and journal recovery asynchronously in background
            var initServicesTask = Task.Run(AppServices.Initialize);

            // Construct and display the main window immediately with fast-path preferences and startup splash
            var mainWindow = new MainWindow();
            _window = mainWindow;
            _window.Activate();

            StartupTelemetry.RecordWindowVisible();

            // Await background initialization, hydrate home page, dismiss splash, and record telemetry
            await mainWindow.CompleteStartupAsync(initServicesTask);

            // Best-effort weekly safety backup in the background after startup completes
            _ = Task.Run(() =>
            {
                try
                {
                    if (AppServices.IsAvailable)
                    {
                        AppServices.EnsureWeeklyDatabaseBackupIfDue();
                    }
                }
                catch (Exception backupEx)
                {
                    AppDiagnosticsLog.Record("App.WeeklyBackup", backupEx.Message);
                }
            });
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Record("App.OnLaunched", ex.ToString());
            // If the main window never made it (construction/activation threw), the user
            // would otherwise be left with no window and no explanation at all.
            if (_window is null)
            {
                ShowStartupFailureWindow();
            }
        }
    }

    /// <summary>
    /// Minimal last-resort error surface when startup fails before a main window exists.
    /// Deliberately built from bare controls: services, theme and localization may be the
    /// very things that failed, so nothing here depends on them beyond best-effort text.
    /// </summary>
    private void ShowStartupFailureWindow()
    {
        try
        {
            var title = new Microsoft.UI.Xaml.Controls.TextBlock
            {
                Text = LocalizationService.Text("StartupFailedTitle"),
                FontSize = 20,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
            };
            var body = new Microsoft.UI.Xaml.Controls.TextBlock
            {
                Text = LocalizationService.Text("StartupFailedBody"),
                TextWrapping = Microsoft.UI.Xaml.TextWrapping.Wrap,
            };
            var closeButton = new Microsoft.UI.Xaml.Controls.Button
            {
                Content = LocalizationService.Text("StartupFailedExit"),
                HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Right,
            };
            closeButton.Click += (_, _) => Environment.Exit(1);

            var panel = new Microsoft.UI.Xaml.Controls.StackPanel
            {
                Padding = new Microsoft.UI.Xaml.Thickness(24),
                Spacing = 16,
                FlowDirection = LocalizationService.FlowDirection,
            };
            panel.Children.Add(title);
            panel.Children.Add(body);
            panel.Children.Add(closeButton);

            var window = new Window
            {
                Title = LocalizationService.Text("StartupFailedTitle"),
                Content = panel,
            };
            _window = window;
            // Audit 2026-12-28 M15: closing via X must behave like the Exit
            // button; otherwise the process can linger holding the instance
            // guard/mutex with no usable window.
            window.Closed += (_, _) => Environment.Exit(1);
            window.Activate();
        }
        catch (Exception fallbackError)
        {
            AppDiagnosticsLog.Record("App.StartupFailureWindow", fallbackError.ToString());
            Environment.Exit(1);
        }
    }

    internal static void ReleaseSingleInstanceMutexForUpdate()
    {
        var mutex = System.Threading.Interlocked.Exchange(ref _appMutex, null);
        if (mutex is null) return;
        var ownerThreadId = System.Threading.Interlocked.Exchange(ref _appMutexOwnerThreadId, -1);
        // Audit 2026-12-28 M3: ReleaseMutex from a non-owning thread throws;
        // only release on the owning thread. Disposing the handle frees the
        // name for Inno Setup either way.
        if (ownerThreadId == System.Threading.Thread.CurrentThread.ManagedThreadId)
        {
            try { mutex.ReleaseMutex(); } catch { }
        }
        try { mutex.Dispose(); } catch { }
    }

    /// <summary>
    /// Best-effort reacquire after a failed update-installer launch left this process alive:
    /// the mutex was released for Inno Setup's AppMutex check, and a still-running app should
    /// keep advertising itself so a manual installer/app launch sees the running instance.
    /// </summary>
    internal static bool TryReacquireSingleInstanceMutex(out bool ownedByAnotherInstance)
    {
        ownedByAnotherInstance = false;
        if (System.Threading.Volatile.Read(ref _appMutex) is not null) return true;
        try
        {
            var mutex = new System.Threading.Mutex(true, "TBDMovies_SingleInstance_Mutex", out var createdNew);
            if (!createdNew)
            {
                // Another instance started while the mutex was released and owns it now;
                // this degraded process must not pretend it reacquired ownership.
                try { mutex.Dispose(); } catch { }
                ownedByAnotherInstance = true;
                return false;
            }
            if (System.Threading.Interlocked.CompareExchange(ref _appMutex, mutex, null) is not null)
            {
                try { mutex.ReleaseMutex(); } catch { }
                try { mutex.Dispose(); } catch { }
            }
            else
            {
                _appMutexOwnerThreadId = System.Threading.Thread.CurrentThread.ManagedThreadId;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal async void RestartShellWindow()
    {
        var oldWindow = _window;
        var oldMain = oldWindow as MainWindow;
        var swapped = false;
        MainWindow? newWindow = null;
        try
        {
            // Audit 2026-12-28 M9: construct the replacement BEFORE
            // suppressing shutdown on the old window. If construction or
            // activation throws, the old window must remain fully able to
            // shut the app down (previously it stayed open with shutdown
            // permanently suppressed, holding guard/WAL/watcher).
            oldMain?.SaveWindowBoundsForShellRestart();
            newWindow = new MainWindow();
            if (oldMain is not null)
            {
                oldMain.PrepareForShellRestart();
            }

            _window = newWindow;
            newWindow.Activate();
            swapped = true;
            oldWindow?.Close();

            await newWindow.CompleteStartupAsync(Task.CompletedTask);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Record("App.RestartShellWindow", ex.ToString());
            if (!swapped)
            {
                // Review 2026-12-28 must-fix: dispose of the failed new
                // window BEFORE restoring the old shell. Previously it was
                // leaked open with shutdown-on-close still armed, so
                // closing it later ran AppServices.Shutdown() under the
                // still-live old shell. PrepareForShellRestart suppresses
                // that shutdown; Close() then runs its OnWindowClosed
                // cleanup, unsubscribing the static toast/navigator/theme/
                // language handlers that root it. (If the MainWindow ctor
                // itself threw, no reference exists to close — that
                // residual is noted in the fix report.)
                if (newWindow is not null)
                {
                    try { newWindow.PrepareForShellRestart(); } catch { }
                    try { newWindow.Close(); } catch { }
                }

                // Roll back: globals (dispatcher/toast) may already point at
                // the half-built new window; point them back at the old one
                // and re-enable its shutdown-on-close.
                _window = oldWindow;
                oldMain?.RestoreAsActiveShell();
            }
        }
    }

    private static bool TryActivateExistingInstance()
    {
        var candidates = new List<Process>();
        var verifiedProcesses = new List<Process>();
        try
        {
            using var current = Process.GetCurrentProcess();
            string? currentPath = null;
            try { currentPath = Environment.ProcessPath; } catch { }
            if (string.IsNullOrEmpty(currentPath))
            {
                try { currentPath = current.MainModule?.FileName; } catch { }
            }

            var currentSessionId = current.SessionId;

            // Step 1: Query process candidates matching process name AND Windows session ID
            var initialList = Process.GetProcessesByName(current.ProcessName);
            foreach (var p in initialList)
            {
                if (p.Id != current.Id && p.SessionId == currentSessionId)
                {
                    candidates.Add(p);
                }
                else
                {
                    p.Dispose();
                }
            }

            if (candidates.Count == 0)
                return false;

            // Step 2: Strict executable image path disambiguation
            foreach (var p in candidates)
            {
                try
                {
                    string? targetPath = null;
                    try { targetPath = p.MainModule?.FileName; } catch { }

                    if (!string.IsNullOrEmpty(currentPath) && !string.IsNullOrEmpty(targetPath) &&
                        string.Equals(Path.GetFullPath(currentPath), Path.GetFullPath(targetPath), StringComparison.OrdinalIgnoreCase))
                    {
                        verifiedProcesses.Add(p);
                    }
                }
                catch
                {
                    // Access Denied or privilege mismatch: skip candidate safely
                }
            }

            if (verifiedProcesses.Count == 0)
                return false;

            // Step 3: Primary pass - check for an existing visible application window
            foreach (var target in verifiedProcesses)
            {
                var hWnd = FindApplicationMainWindow(target.Id);
                if (hWnd != IntPtr.Zero)
                {
                    RestoreAndForegroundWindow(hWnd, target.Id);
                    return true;
                }
            }

            // Step 4: Poll briefly for a visible window on any verified running instance (e.g., double-click launch
            // during startup/migration or an instance in the middle of shutdown). Never forcibly kill another
            // verified instance — if it is shutting down, the caller will retry claiming ownership; if it is still
            // running, the caller will exit cleanly without corrupting the live database or WAL.
            for (var i = 0; i < 5; i++)
            {
                var anyAlive = false;
                foreach (var target in verifiedProcesses)
                {
                    try
                    {
                        if (target.HasExited)
                        {
                            continue;
                        }

                        anyAlive = true;
                        var hWnd = FindApplicationMainWindow(target.Id);
                        if (hWnd != IntPtr.Zero)
                        {
                            RestoreAndForegroundWindow(hWnd, target.Id);
                            return true;
                        }
                    }
                    catch
                    {
                        // Ignore transient process inspection errors
                    }
                }

                if (!anyAlive)
                {
                    return false;
                }

                System.Threading.Thread.Sleep(200);
            }

            // Step 5: Final activation check without ever terminating the existing process.
            foreach (var target in verifiedProcesses)
            {
                try
                {
                    if (target.HasExited) continue;

                    var finalWnd = FindApplicationMainWindow(target.Id);
                    if (finalWnd != IntPtr.Zero)
                    {
                        RestoreAndForegroundWindow(finalWnd, target.Id);
                        return true;
                    }
                }
                catch
                {
                    // Best effort activation: never crash startup
                }
            }

            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            foreach (var p in candidates)
            {
                p.Dispose();
            }
        }
    }

    private static IntPtr FindApplicationMainWindow(int processId)
    {
        try
        {
            using var proc = Process.GetProcessById(processId);
            var mainHwnd = proc.MainWindowHandle;
            if (mainHwnd != IntPtr.Zero && IsWindowVisible(mainHwnd))
            {
                return mainHwnd;
            }
        }
        catch
        {
        }

        IntPtr found = IntPtr.Zero;
        EnumWindows((wnd, _) =>
        {
            GetWindowThreadProcessId(wnd, out var pid);
            if (pid == (uint)processId && IsWindowVisible(wnd))
            {
                var length = GetWindowTextLength(wnd);
                if (length > 0)
                {
                    var sb = new System.Text.StringBuilder(length + 1);
                    GetWindowText(wnd, sb, sb.Capacity);
                    var title = sb.ToString();
                    if (title.Contains("TBD Movies", StringComparison.OrdinalIgnoreCase))
                    {
                        found = wnd;
                        return false; // Found definitive shell window
                    }

                    if (found == IntPtr.Zero)
                    {
                        found = wnd;
                    }
                }
            }

            return true;
        }, IntPtr.Zero);

        return found;
    }

    private static void RestoreAndForegroundWindow(IntPtr hWnd, int targetProcessId)
    {
        try
        {
            AllowSetForegroundWindow((uint)targetProcessId);
        }
        catch
        {
        }

        if (IsIconic(hWnd))
        {
            ShowWindowAsync(hWnd, SW_RESTORE);
        }
        else
        {
            // Do not use SW_SHOWNORMAL (1) here: it forces maximized windows into normal restored dimensions.
            // SW_SHOW (5) activates and shows the window while preserving maximized or restored state.
            ShowWindowAsync(hWnd, SW_SHOW);
        }

        SetForegroundWindow(hWnd);
        BringWindowToTop(hWnd);
    }

    private const int SW_SHOW = 5;
    private const int SW_RESTORE = 9;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint dwProcessId);

    /// <summary>
    /// XAML load failures surface as a stowed exception with no message in the event log, so the
    /// real exception is written to the private diagnostics log in AppData before the process dies.
    /// </summary>
    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        try
        {
            var section = (_window as MainWindow)?.ActiveSectionName;
            var context = $"Section={(string.IsNullOrWhiteSpace(section) ? "none" : section)}; EventMessage={e.Message}";
            AppDiagnosticsLog.RecordCrash(e.Exception, AppServices.DataFolder, context);
        }
        catch
        {
            // Diagnostics are best effort: never mask the original failure.
        }
    }
}
