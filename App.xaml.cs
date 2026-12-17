using System.IO;
using System.Windows;
using Boo.Server;
using Boo.Themes;
using Boo.Services;
using Boo.ViewModels;
using Boo.Views;

namespace Boo;

public partial class App : Application
{
    private static Mutex? _singleInstance;
    private McpServerHost? _server;

    /// <summary>
    /// BooSight's identity in the taskbar. Without it Windows groups windows by the .exe path and uses the icon
    /// it has stored for that path, which may be an old one (the generic one from when BooSight.exe didn't have the ghost yet).
    /// </summary>
    private const string AppUserModelId = "BooSight.Desktop";

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool SetStdHandle(int stdHandle, IntPtr handle);

    private bool _windowShown;
    // The port is shared, but each edition can only activate windows of the same edition.
#if DEBUG
    private const string ShowHomeEvent = @"Local\BooSight.ShowHome.Debug";
#else
    private const string ShowHomeEvent = @"Local\BooSight.ShowHome.Release";
#endif
    private EventWaitHandle? _showHome;
    private RegisteredWaitHandle? _homeListener;

    /// <summary>
    /// Every window lays things out on whole pixels: thin borders (cards, text boxes)
    /// look crisp instead of a half-grey two-pixel line. Inherited by everything inside (and dropdowns).
    /// </summary>
    static App() =>
        FrameworkElement.UseLayoutRoundingProperty.OverrideMetadata(typeof(Window),
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsMeasure));

    // The UI only enqueues. A failure on every repaint mustn't trigger another cascade of notices.
    private readonly object _faultGate = new();
    private readonly Dictionary<(Type, System.Reflection.MethodBase?), (Exception Error, int Count)> _uiFaults = [];
    private bool _drainingFaults;

    /// <summary>«Invalid document» / «Invalid TextView» from AvalonEdit folding.</summary>
    private static bool IsFoldingMismatch(Exception ex) =>
        ex is ArgumentException && ex.TargetSite?.DeclaringType?.Name is "FoldingElementGenerator" or "FoldingManager";

    private void QueueUiFault(Exception error)
    {
        lock (_faultGate)
        {
            var key = (error.GetType(), error.TargetSite);
            if (_uiFaults.TryGetValue(key, out var item))
                _uiFaults[key] = (item.Error, item.Count + 1);
            else if (_uiFaults.Count < 30) _uiFaults[key] = (error, 1);
            if (_drainingFaults) return;
            _drainingFaults = true;
        }
        _ = Task.Run(DrainUiFaultsAsync);
    }

    private async Task DrainUiFaultsAsync()
    {
        bool announced = false;
        while (true)
        {
            await Task.Delay(announced ? 10000 : 350);
            (Exception Error, int Count)[] batch;
            lock (_faultGate)
            {
                if (_uiFaults.Count == 0) { _drainingFaults = false; return; }
                batch = _uiFaults.Values.ToArray();
                _uiFaults.Clear();
            }
            foreach (var (error, count) in batch)
            {
                try
                {
                    BooLog.Error($"unexpected failure (x{count})", error);
                    var saved = CrashReports.Report("fallo", error, "UI thread", occurrences: count);
                    if (announced || Dispatcher.HasShutdownStarted) continue;
                    announced = true;
                    _ = Dispatcher.InvokeAsync(() =>
                    {
                        try
                        {
                            Troubles.Report(new Trouble("fallo:interfaz", saved
                                ? Loc.T("Something went wrong. A report was saved on this computer. You can view the technical details.")
                                : Loc.T("Something went wrong and the report could not be saved. Copy the technical details."))
                                { Detail = Doctor.Technical(error) + "\n" + error.StackTrace });
                        }
                        catch (Exception ex) { BooLog.Error("show failure notice", ex); }
                    }, System.Windows.Threading.DispatcherPriority.Background);
                }
                catch (Exception ex) { BooLog.Error("handle UI failure", ex); }
            }
        }
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        // An unexpected failure doesn't close BooSight: it is logged and told in one sentence (with the technical part folded).
        DispatcherUnhandledException += (_, ev) =>
        {
            ev.Handled = true;
            // Folding from another document in an editor: it would fail on every measure and hang the window. Fixed right here.
            if (IsFoldingMismatch(ev.Exception) && Workspace.EditorAssist.RepairAll() > 0)
            {
                // Fixed by itself: logged (and included in the report) but no «something went wrong» notice.
                BooLog.Error("folding from another document (fixed)", ev.Exception);
                CrashReports.Report("fallo", ev.Exception, "Folding from another document, fixed by itself");
                return;
            }
            if (_windowShown)
            {
                QueueUiFault(ev.Exception);
                return;
            }
            BooLog.Error("unexpected failure", ev.Exception);
            CrashReports.Report("arranque", ev.Exception, "UI thread");
            if (!IsCommandLineTask(e.Args))
            {
                BooDialog.Error(null, Loc.T("BooSight couldn't start"),
                    Loc.T("Reopen the app. If this happens again, see boosight.log for details."),
                    Doctor.Technical(ev.Exception) + "\n\n" + ev.Exception);
                Shutdown(1);
            }
        };
        AppDomain.CurrentDomain.UnhandledException += (_, ev) =>
        {
            if (ev.ExceptionObject is not Exception ex) return;
            BooLog.Error("fatal failure", ex);
            CrashReports.Report("cierre", ex, ev.IsTerminating ? "Failure that closes BooSight" : null, fatal: ev.IsTerminating);
        };
        TaskScheduler.UnobservedTaskException += (_, ev) =>
        {
            BooLog.Error("unawaited task", ev.Exception);
            CrashReports.Report("tarea", ev.Exception, "Background task nobody was awaiting");
            ev.SetObserved();
        };

        // If another program started BooSight with redirected input/output (a script, Claude Code…), the built-in
        // terminal would inherit those pipes instead of its console: PowerShell would write elsewhere and close instantly.
        // BooSight doesn't use the console at all: they are released. (What BooSight launches with ProcessStartInfo brings its own.)
        if (!IsCommandLineTask(e.Args))
            foreach (var std in new[] { -10, -11, -12 }) SetStdHandle(std, IntPtr.Zero); // STD_INPUT, STD_OUTPUT, STD_ERROR

        // Before creating any window: the taskbar reads the identity when the first one appears,
        // and looks for the icon in the Start menu shortcut carrying that same identity.
        SetCurrentProcessExplicitAppUserModelID(AppUserModelId);
        // If the shortcut already exists (the usual case), checking it doesn't hold up the window: it runs on another thread.
        if (!IsCommandLineTask(e.Args))
        {
            if (!StartMenuShortcut.Exists) StartMenuShortcut.Ensure(AppUserModelId);
            else
            {
                var shortcut = new Thread(() => StartMenuShortcut.Ensure(AppUserModelId)) { IsBackground = true, Name = Loc.T("Shortcut") };
                shortcut.SetApartmentState(ApartmentState.STA); // the shortcut is COM
                shortcut.Start();
            }
        }
        base.OnStartup(e);
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler(ApplyDarkChrome));

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var dataDir = AppPaths.DataDir; // the Boo folder was already copied here in Program.Main if needed
#if DEBUG
        // Development: drive BooSight with commands in dev-request.txt, without touching the screen (also with a dialog open).
        if (!IsCommandLineTask(e.Args)) DevHook.Start(dataDir);
#endif
        var settings = new SettingsStore(dataDir);
        Glossary.Init(dataDir);
        Attention.Init(dataDir);
        var firstRun = settings.IsFirstRun;
        settings.Load();
        Perf.Mark("settings");


        // The theme goes before any window (if none yet, the traditional one is used until one is chosen).
        ThemeManager.Init(settings);
        ThemeManager.Apply(settings.Current.Theme);


        // BooSight.exe --novedades <path>  → saves each version's release notes as JSON (for the website) and exits.
        int newsIdx = Array.IndexOf(e.Args, "--novedades");
        if (newsIdx >= 0)
        {
            var target = newsIdx + 1 < e.Args.Length ? e.Args[newsIdx + 1] : "novedades.json";
            var news = NewsFeed.Releases.Select(r => new { version = r.Version, date = r.Date, title = r.Title, points = r.Points });
            File.WriteAllText(Path.GetFullPath(target), System.Text.Json.JsonSerializer.Serialize(news,
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            Shutdown();
            return;
        }

        // BooSight.exe --export [path]  → generates the file for the AI and exits (opens no window).
        int exportIdx = Array.IndexOf(e.Args, "--export");
        if (exportIdx >= 0)
        {
            var target = exportIdx + 1 < e.Args.Length ? e.Args[exportIdx + 1] : AiGuideExporter.DefaultFileName;
            AiGuideExporter.Export(settings.Current, Path.GetFullPath(target));
            Shutdown();
            return;
        }

        // BooSight.exe --connect <folder>  → writes CLAUDE.md/AGENTS.md/.mcp.json into the project and exits.
        int connectIdx = Array.IndexOf(e.Args, "--connect");
        if (connectIdx >= 0 && connectIdx + 1 < e.Args.Length)
        {
            var folder = Path.GetFullPath(e.Args[connectIdx + 1]);
            var changes = ProjectConnector.Connect(folder, settings.Current);
            File.WriteAllLines(Path.Combine(dataDir, "ultima-conexion.log"), [folder, .. changes]);
            Shutdown();
            return;
        }

        // Single instance: two apps can't listen on the same port.
        _singleInstance = new Mutex(true, @"Local\BooSight.SingleInstance", out bool isNew);
        if (!isNew)
        {
            // It isn't ours: no need to release it on exit (releasing someone else's mutex throws).
            _singleInstance.Dispose();
            _singleInstance = null;
            if (e.Args.Length == 0 && EventWaitHandle.TryOpenExisting(ShowHomeEvent, out var signal))
            {
                using (signal) signal.Set();
                Shutdown();
                return;
            }
            BooDialog.Info(null, Loc.T("BooSight is already open"),
                e.Args.Length == 0 ? Loc.T("Another edition of BooSight is running. Save your work and close it before starting this version.")
                    : Loc.T("Look for it in the taskbar. Only one can be open at a time: the AIs talk to it through a single port."));
            Shutdown();
            return;
        }

        // Connected projects get the current version's BooSight block (only rewritten if different).
        // After knowing we're the only BooSight open: a second one closing right away left it half done.
        if (!IsCommandLineTask(e.Args))
        {
            var current = settings.Current;
            _ = Task.Run(() => ProjectConnector.RefreshKnownProjects(current));
        }

        // Did it close properly last time? (if not, a report is saved). And this session is recorded until it closes properly.
        CrashReports.StartSession();
        var heartbeat = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background) { Interval = TimeSpan.FromMinutes(5) };
        heartbeat.Tick += (_, _) => CrashReports.Heartbeat();
        heartbeat.Start();

        // No theme chosen (first run, or users from before themes existed): ask before anything else.
        // Meanwhile, the app doesn't close when that window closes (there's no main window yet).
        if (settings.Current.Theme is null)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            new ThemePickerWindow().ShowDialog();
            ShutdownMode = ShutdownMode.OnMainWindowClose;
        }

        var store = new ExplanationStore(Dispatcher, dataDir);
        store.Load();
        Perf.Mark("explanations");

        var vm = new MainViewModel(store, settings);
        Perf.Mark("model");
        var window = new MainWindow { DataContext = vm };
        Perf.Mark("window created");
        MainWindow = window;
        _showHome = new EventWaitHandle(false, EventResetMode.AutoReset, ShowHomeEvent);
        _homeListener = ThreadPool.RegisterWaitForSingleObject(_showHome,
            (_, _) => Dispatcher.InvokeAsync(window.ShowHome), null, Timeout.Infinite, executeOnlyOnce: false);
        window.ContentRendered += (_, _) =>
        {
            Perf.StartupDone();
            Perf.WatchIdle();
            Prewarm.AfterStartup(Dispatcher, settings, store); // opening a project, prepared before you ask
            IdleTrim.Start(this);                              // in the background, little memory
        };
        window.Show();
        _windowShown = true;
        Perf.Mark("window shown");

        // Extensions (the paid plans): after the window, so it isn't delayed. The open source build ships none.
        Extensions.Start(store, settings);

        // The AI has left the session handoff (save_handoff): notify, in case you want to review it before /clear.
        Handoffs.Saved += h => Troubles.Report(new Trouble("handoff:" + h.Project,
            Loc.F("The AI saved the handoff for {0}: the next session will get it when it starts.", h.Project), Loc.T("View and edit"), _ =>
            {
                Dispatcher.Invoke(() => HandoffWindow.Open(Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? MainWindow, h.Project));
                return Task.FromResult<string?>(null);
            }) { IsInfo = true });

        // If it doesn't start (almost always: another program has the port), say why and offer the fix.
        if (await TryStartServerAsync(store, settings, vm) is { } serverError)
        {
            var trouble = await Doctor.ServerFailedAsync(serverError, settings, () => TryStartServerAsync(store, settings, vm));
            vm.SetServerError(trouble.Message);
            Troubles.Report(trouble);
        }
        else Perf.Took(Loc.T("MCP server ready"), Perf.Now);

        // BooSight.exe --open <folder>  → also opens that project in the editor with chat.
        int openIdx = Array.IndexOf(e.Args, "--open");
        if (openIdx >= 0 && openIdx + 1 < e.Args.Length && Directory.Exists(e.Args[openIdx + 1]))
        {
            var wvm = new Workspace.WorkspaceViewModel(e.Args[openIdx + 1], settings, store);
            // BooSight.exe --open <folder> --file <file>  → also opens that file in the editor.
            int fileIdx = Array.IndexOf(e.Args, "--file");
            if (fileIdx >= 0 && fileIdx + 1 < e.Args.Length && File.Exists(e.Args[fileIdx + 1]))
                wvm.OpenFileCommand.Execute(new Workspace.FileNode(Path.GetFileName(e.Args[fileIdx + 1]), Path.GetFullPath(e.Args[fileIdx + 1]), false));
            new Workspace.WorkspaceWindow(wvm).Show();
        }

        // New version on the server: it downloads by itself and offers a restart (otherwise it installs when BooSight closes).
        Updater.Start(this);

        // Is Claude Code still signed in? If its session expired, you find out now, not when the first message fails.
        _ = Task.Delay(TimeSpan.FromSeconds(6)).ContinueWith(_ => Ai.ClaudeSignIn.CheckAsync(), TaskScheduler.Default).Unwrap();
        var signInTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(30) };
        signInTimer.Tick += (_, _) => _ = Ai.ClaudeSignIn.CheckAsync();
        signInTimer.Start();

        // Official version: ask once whether it may send the usage count and crash reports (nothing goes until then).
        DiagnosticsConsent.Schedule(settings);


        if (firstRun)
        {
            // First run: save defaults and open the setup.
            settings.Save(settings.Current);
            new SetupWindow(new SetupViewModel(settings, store)) { Owner = window }.ShowDialog();
        }
    }

    /// <summary>Starts the MCP server (again, if it already failed). Returns the error, or null if it is listening.</summary>
    private async Task<Exception?> TryStartServerAsync(ExplanationStore store, SettingsStore settings, MainViewModel vm)
    {
        if (_server is not null) { try { await _server.DisposeAsync(); } catch { /* el que falló no llegó a arrancar */ } }
        _server = new McpServerHost();
        try
        {
            // Off the window thread: setting up Kestrel takes almost a second and the window mustn't wait for it.
            await Task.Run(() => _server.StartAsync(store, settings));
            vm.SetServerRunning();
            return null;
        }
        catch (Exception ex)
        {
            BooLog.Error("start the server", ex);
            return ex;
        }
    }

    /// <summary>Command-line tasks that do their job and exit, with no window and no side effects on the system.</summary>
    private static bool IsCommandLineTask(string[] args) =>
        args.Contains("--export") || args.Contains("--connect") || args.Contains("--novedades");

    /// <summary>
    /// Title bar in the theme's rail colour (Windows 11; on Windows 10 only light/dark mode).
    /// In Loaded the window hasn't been shown yet and Windows discards the colour: retry once idle.
    /// </summary>
    private static void ApplyDarkChrome(object sender, RoutedEventArgs e)
    {
        var window = (Window)sender;
        ThemeManager.ApplyChrome(window);
        window.Dispatcher.BeginInvoke(() => ThemeManager.ApplyChrome(window), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // Whatever the agents left running (web servers…) stops with BooSight: no orphaned processes.
        Ai.BackgroundProcesses.Stop();
        Extensions.Stop();

        // Stop Kestrel off the UI thread to avoid deadlocks with the SynchronizationContext.
        if (_server is { } server)
        {
            var stop = Task.Run(async () =>
            {
                try { await server.DisposeAsync(); }
                catch (Exception ex) { BooLog.Error("close local server", ex); }
            });
            if (!stop.Wait(TimeSpan.FromSeconds(3))) BooLog.Info("The local server took more than three seconds to close.");
        }

        _homeListener?.Unregister(null);
        _showHome?.Dispose();
        _singleInstance?.ReleaseMutex();
        CrashReports.EndSession();
        Updater.ApplyOnExit(); // if a version has been downloaded, install it now that BooSight is closing
        base.OnExit(e);
    }
}
