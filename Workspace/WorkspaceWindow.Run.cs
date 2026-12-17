using System.Management;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Boo.Services;

namespace Boo.Workspace;

/// <summary>
/// The side panel's «Run» section: the projects in the folder (there may be several, each with its
/// language), one line per project with its ▶ / ■. Each one starts in its own terminal tab and several can run at
/// once; if one is a website, it opens in BooSight's browser as soon as it prints its address (if there's an API and a website, the
/// website wins). It collapses so it doesn't take space. F5 restarts the last one; Shift+F5 stops all.
/// </summary>
public partial class WorkspaceWindow
{
    private sealed class RunState(RunTarget target, TerminalSession session)
    {
        public RunTarget Target { get; } = target;
        public TerminalSession Session { get; } = session;
        public DateTime Started { get; } = DateTime.Now;
        public bool UrlSeen { get; set; }
    }

    private List<RunTarget> _runTargets = [];
    private readonly Dictionary<string, RunState> _running = [];
    private string? _runLast;
    /// <summary>What opened by itself in the browser in this batch: a page wins over an API.</summary>
    private int _runBrowserRank;
    private readonly DispatcherTimer _runTimer = new() { Interval = TimeSpan.FromSeconds(1.2) };
    private bool _runChecking;

    private static readonly Regex LocalUrl = new(
        @"https?://(?:localhost|127\.0\.0\.1|0\.0\.0\.0|\[::1?\]|[\w.-]+\.localhost)(?::\d{2,5})?(?:/[^\s'""\x1b<>)]*)?", RegexOptions.IgnoreCase);
    private static readonly Regex Ansi = new(@"\x1b\[[0-9;?]*[ -/]*[@-~]|\x1b\][^\x07]*\x07");

    private void InitRun()
    {
        if (_vm.IsGeneralChat) { RunSection.Visibility = Visibility.Collapsed; return; }
        var refresh = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _vm.Tree.CollectionChanged += (_, e) =>
        {
            if (e.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Reset) return;
            refresh.Stop();
            refresh.Start();
        };
        Closed += (_, _) => refresh.Stop();
        refresh.Tick += async (_, _) =>
        {
            refresh.Stop();
            await RefreshRunTargetsAsync();
            await RefreshTestTargetsAsync();
        };
        _runTimer.Tick += async (_, _) => await CheckRunAsync();
        Closed += (_, _) => { _runTimer.Stop(); StopRuns(_running.Values.ToList(), close: true); };
        Loaded += async (_, _) => { await RefreshRunTargetsAsync(); await RefreshTestTargetsAsync(); };
        // When coming back to the window (in case the AI created a new project), check again.
        Activated += async (_, _) => { if (_running.Count == 0) await RefreshRunTargetsAsync(); };
    }

    private bool IsRunningTarget(RunTarget t) => _running.TryGetValue(t.Id, out var s) && TerminalAlive(s.Session);
    private bool IsRunning => _running.Count > 0;

    private int _runSearch;
    private async Task RefreshRunTargetsAsync()
    {
        var root = _vm.Root;
        var roots = _vm.AllRoots.ToArray();
        var version = ++_runSearch;
        try
        {
            var results = await Task.Run(() => RunTargets.FindAcross(roots, RunTargets.Find));
            if (version != _runSearch) return;
            _runTargets = results;
        }
        catch (Exception ex) { BooLog.Error("find what to run", ex); _runTargets = []; }
        // Running ones stay in the list even if they can no longer be found (so they can be stopped).
        foreach (var s in _running.Values)
            if (_runTargets.All(t => t.Id != s.Target.Id)) _runTargets.Add(s.Target);
        _runLast ??= _vm.Settings.Current.RunTargets.TryGetValue(root, out var saved) ? saved : null;
        FillRunList();
    }

    /// <summary>One line per project: dot (green if running), name, language and its ▶ / ■.</summary>
    private void FillRunList()
    {
        RunSection.Visibility = _runTargets.Count > 0 || _testTargets.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_runTargets.Count == 0 && _testTargets.Count == 0) return;
        bool folded = _vm.Settings.Current.RunSectionFolded;
        RunList.Visibility = folded ? Visibility.Collapsed : Visibility.Visible;
        RunFoldArrow.RenderTransform = new RotateTransform(folded ? -90 : 0, 4.5, 2.5);
        // The summary, only when collapsed (expanded it already shows in each row).
        RunSummary.Text = !folded ? "" : _running.Count > 0 ? Loc.F("{0} running", _running.Count)
                        : _runTargets.Count == 1 ? _runTargets[0].Name : Loc.F("{0} projects", _runTargets.Count);
        RunSummary.SetResourceReference(TextBlock.ForegroundProperty, _running.Count > 0 ? "Ok" : "TextFaint");
        RunSummaryDot.Visibility = folded && _running.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        bool any = _running.Count > 0;
        RunAllButton.Visibility = _runTargets.Count > 1 || folded && _runTargets.Count == 1 || any ? Visibility.Visible : Visibility.Collapsed;
        RunAllPlay.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
        RunAllStop.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        RunAllText.Text = any ? Loc.T("Stop") : _runTargets.Count == 1 ? Loc.T("Start") : Loc.T("All");
        RunAllButton.ToolTip = any ? Loc.F("Stop the {0} running (Shift+F5)", _running.Count) : _runTargets.Count == 1 ? Loc.F("Run {0}", _runTargets[0].Name) : Loc.F("Run the {0} projects together", _runTargets.Count);

        RunList.Children.Clear();
        foreach (var t in _runTargets)
        {
            bool running = IsRunningTarget(t);
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var dot = new Ellipse { Width = 7, Height = 7, Margin = new Thickness(0, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center };
            if (running) dot.SetResourceReference(Shape.FillProperty, "Ok");
            else { dot.SetResourceReference(Shape.StrokeProperty, "LineStrong"); dot.StrokeThickness = 1.4; }
            grid.Children.Add(dot);

            // Name and language on the same line; if it doesn't fit, the language is trimmed.
            var line = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 13 };
            var name = new Run(t.Name) { FontWeight = FontWeights.SemiBold };
            name.SetResourceReference(TextElement.ForegroundProperty, "Text");
            var kind = new Run("  " + (running ? Loc.T("running") : t.Kind)) { FontSize = 11.5 };
            kind.SetResourceReference(TextElement.ForegroundProperty, running ? "Ok" : "TextFaint");
            line.Inlines.Add(name);
            line.Inlines.Add(kind);
            Grid.SetColumn(line, 1);
            grid.Children.Add(line);

            var label = running ? Loc.F("Stop {0}", t.Name) : t.Command is null ? Loc.F("Open {0} in the browser", t.Name) : Loc.F("Run {0}", t.Name);
            var btn = new Button { Style = (Style)FindResource("IconButton"), Width = 24, Height = 24, Margin = new Thickness(4, 0, 0, 0), ToolTip = label };
            System.Windows.Automation.AutomationProperties.SetName(btn, label);
            if (running)
            {
                var r = new Rectangle { Width = 8, Height = 8, RadiusX = 1.5, RadiusY = 1.5 };
                r.SetResourceReference(Shape.FillProperty, "Err");
                btn.Content = r;
            }
            else
            {
                var pth = new Path { Data = Geometry.Parse("M0,0 L10,6 L0,12 Z"), Width = 8, Height = 10, Stretch = Stretch.Uniform, Margin = new Thickness(2, 0, 0, 0) };
                pth.SetResourceReference(Shape.FillProperty, "Ok");
                btn.Content = pth;
            }
            btn.Click += (_, ev) =>
            {
                ev.Handled = true;
                if (IsRunningTarget(t)) StopRuns([_running[t.Id]], close: false); else StartRuns([t]);
            };
            // Debug (C# and Python): with the breakpoints you've set
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            if (!running && Debuggable(t))
            {
                var dbgLabel = Loc.F("Debug {0} (F6)", t.Name);
                var dbg = new Button { Style = (Style)FindResource("IconButton"), Width = 24, Height = 24, Margin = new Thickness(2, 0, 0, 0), ToolTip = dbgLabel };
                System.Windows.Automation.AutomationProperties.SetName(dbg, dbgLabel);
                var bug = new Path
                {
                    Data = Geometry.Parse("M8,2 L9.88,3.88 M14.12,3.88 L16,2 M9,7.13 L9,6 A3,3 0 1 1 15,6 L15,7.13 M12,20 C8.7,20 6,17.3 6,14 L6,11 A4,4 0 0 1 10,7 L14,7 A4,4 0 0 1 18,11 L18,14 C18,17.3 15.3,20 12,20 Z M12,20 L12,11 M6,13 L2,13 M22,13 L18,13"),
                    Width = 12, Height = 12, Stretch = Stretch.Uniform, StrokeThickness = 1.6,
                };
                bug.SetBinding(Shape.StrokeProperty, new System.Windows.Data.Binding("Foreground") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(Button), 1) });
                dbg.Content = bug;
                dbg.Click += (_, ev) => { ev.Handled = true; _ = StartDebugAsync(t); };
                buttons.Children.Add(dbg);
            }
            buttons.Children.Add(btn);
            Grid.SetColumn(buttons, 2);
            grid.Children.Add(buttons);

            var row = new Border
            {
                Child = grid, CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 2, 4, 2), Background = Brushes.Transparent,
                ToolTip = t.Kind + (t.RelativeFolder.Length > 0 ? " · " + t.RelativeFolder.Replace('\\', '/') + "/" : "") + "\n" + (t.Command ?? Loc.T("Opens in BooSight's browser")),
                Cursor = running ? System.Windows.Input.Cursors.Hand : null,
            };
            row.MouseEnter += (_, _) => row.SetResourceReference(Border.BackgroundProperty, "HoverWash");
            row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
            // Running: a click on the row shows its terminal.
            row.MouseLeftButtonUp += (_, _) =>
            {
                if (_running.TryGetValue(t.Id, out var st) && TerminalAlive(st.Session)) ShowTerminalSession(st.Session);
            };
            RunList.Children.Add(row);
        }
    }

    /// <summary>Click on «Run»: collapse or expand the list (remembered).</summary>
    private void RunFold_Click(object sender, RoutedEventArgs e)
    {
        SaveSettings(s => s.RunSectionFolded = !s.RunSectionFolded);
        FillRunList();
    }

    private void RunAll_Click(object sender, RoutedEventArgs e)
    {
        if (_running.Count > 0) StopRuns(_running.Values.ToList(), close: false);
        else StartRuns(_runTargets);
    }

    /// <summary>Starts each one in its own terminal tab (with PowerShell, which is what the commands understand).</summary>
    private void StartRuns(IEnumerable<RunTarget> targets)
    {
        if (_running.Count == 0) _runBrowserRank = 0;
        var list = targets.ToList();
        foreach (var t in list)
        {
            if (IsRunningTarget(t)) continue;
            if (t.Command is null)
            {
                OpenBrowser();
                BrowserPanel.Navigate(t.OpenFile!);
                _runBrowserRank = Math.Max(_runBrowserRank, 2);
                continue;
            }
            if (_running.TryGetValue(t.Id, out var old)) { _running.Remove(t.Id); if (TerminalAlive(old.Session)) CloseAnyTerminal(old.Session); }
            OpenTerminal(t.Folder, t.Command, Services.Habits.ShellFor("powershell"));
            var session = _terminals[^1];
            if (session.Control is EasyWindowsTerminalControl.EasyTerminalControl term) term.LogConPTYOutput = true;
            _running[t.Id] = new RunState(t, session);
        }
        if (list.Count == 1) RememberRun(list[0]);
        if (_running.Count > 0) _runTimer.Start();
        FillRunList();
    }

    /// <summary>F5 restarts the last one you ran in this folder.</summary>
    private void RememberRun(RunTarget t)
    {
        _runLast = t.Id;
        var root = _vm.Root;
        SaveSettings(s => s.RunTargets = new Dictionary<string, string>(s.RunTargets, StringComparer.OrdinalIgnoreCase) { [root] = t.Id });
    }

    /// <summary>
    /// Cuts whatever each command launched (the server, the app and its children) and leaves its terminal open with what it wrote,
    /// in case an error needs looking at. <paramref name="close"/>: also closes the tab.
    /// </summary>
    private void StopRuns(List<RunState> states, bool close)
    {
        foreach (var s in states)
        {
            _running.Remove(s.Target.Id);
            if (ShellPid(s.Session) is int pid)
                foreach (var child in ChildPids(pid))
                    try { System.Diagnostics.Process.GetProcessById(child).Kill(entireProcessTree: true); } catch { }
            if (close && TerminalAlive(s.Session)) CloseAnyTerminal(s.Session);
        }
        if (_running.Count == 0) _runTimer.Stop();
        if (IsLoaded) FillRunList();
    }

    /// <summary>Shift+F5: stops everything running.</summary>
    private void StopRun(bool close) => StopRuns(_running.Values.ToList(), close);

    /// <summary>
    /// Every second, for each one: is it still running? (its terminal has a child process); and if it printed a
    /// local address, it opens in BooSight's browser. A page (Vite, Next, Django, Blazor…) wins over an API.
    /// </summary>
    private async Task CheckRunAsync()
    {
        if (_runChecking) return;
        _runChecking = true;
        try
        {
            bool changed = false;
            foreach (var s in _running.Values.ToList())
            {
                if (!TerminalAlive(s.Session)) { _running.Remove(s.Target.Id); changed = true; continue; }
                if (!s.UrlSeen && s.Session.Control is EasyWindowsTerminalControl.EasyTerminalControl term)
                {
                    string text = "";
                    try { text = term.ConPTYTerm?.GetConsoleText() ?? ""; } catch { }
                    if (LocalUrl.Match(Ansi.Replace(text, "")) is { Success: true } m)
                    {
                        s.UrlSeen = true;
                        int rank = PageRank(s.Target);
                        if (rank > _runBrowserRank)
                        {
                            _runBrowserRank = rank;
                            var url = m.Value.TrimEnd('.', ',', ';').Replace("0.0.0.0", "localhost").Replace("[::]", "localhost").Replace("[::1]", "localhost");
                            OpenBrowser();
                            BrowserPanel.Navigate(url);
                        }
                    }
                }
                if (DateTime.Now - s.Started < TimeSpan.FromSeconds(4)) continue; // how long it takes to start
                var pid = ShellPid(s.Session);
                bool alive = pid is int p && await Task.Run(() => ChildPids(p).Count > 0);
                if (!alive && _running.TryGetValue(s.Target.Id, out var same) && same == s) { _running.Remove(s.Target.Id); changed = true; }
            }
            if (_running.Count == 0) _runTimer.Stop();
            if (changed) FillRunList();
        }
        finally { _runChecking = false; }
    }

    /// <summary>What deserves the browser: 2 = a viewable page; 1 = an API or a service.</summary>
    private static int PageRank(RunTarget t) =>
        t.Framework is "ASP.NET Core" or "FastAPI" or "Flask" or "Express" or "Fastify" or "Hono" or "NestJS" or "Worker" or "Spring Boot" or null ? 1 : 2;

    /// <summary>The PowerShell behind the tab (via reflection: the control doesn't expose it with a fixed type).</summary>
    private static int? ShellPid(TerminalSession session)
    {
        try
        {
            if (session.Control is not EasyWindowsTerminalControl.EasyTerminalControl term || term.ConPTYTerm is not { } pty) return null;
            var proc = pty.GetType().GetProperty("Process")?.GetValue(pty);
            if (proc is null) return null;
            if (proc is System.Diagnostics.Process sp) return sp.Id;
            foreach (var name in new[] { "Pid", "Id", "ProcessId" })
                if (proc.GetType().GetProperty(name)?.GetValue(proc) is int id) return id;
            if (proc.GetType().GetProperty("Process")?.GetValue(proc) is System.Diagnostics.Process inner) return inner.Id;
        }
        catch (Exception ex) { BooLog.Error("terminal pid", ex); }
        return null;
    }

    private static List<int> ChildPids(int parent)
    {
        var list = new List<int>();
        try
        {
            using var q = new ManagementObjectSearcher($"SELECT ProcessId FROM Win32_Process WHERE ParentProcessId={parent}");
            foreach (var o in q.Get()) list.Add(Convert.ToInt32(o["ProcessId"]));
        }
        catch { }
        return list;
    }

    /// <summary>F5: starts the last one you ran (or the first); if it's already running, stops it.</summary>
    private async void RunOrStop()
    {
        if (_runTargets.Count == 0) await RefreshRunTargetsAsync();
        var t = _runTargets.FirstOrDefault(x => x.Id == _runLast) ?? _runTargets.FirstOrDefault();
        if (t is null)
        {
            Views.BooDialog.Info(this, Loc.T("Nothing to run was found"),
                Loc.T("Open the app's folder or add it to the space. If it's a library, open the project that uses it."));
            return;
        }
        if (IsRunningTarget(t)) StopRuns([_running[t.Id]], close: false); else StartRuns([t]);
    }

    /// <summary>The palette: «Choose what to run» expands the section.</summary>
    private void RunPick_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.Settings.Current.RunSectionFolded) SaveSettings(s => s.RunSectionFolded = false);
        FillRunList();
        RunSection.BringIntoView();
    }

#if DEBUG
    internal async Task<List<string>> DevRunList()
    {
        await RefreshRunTargetsAsync();
        return _runTargets.Select((t, i) => $"{i}{(IsRunningTarget(t) ? " (en marcha)" : "")} {t.Name} [{t.Kind}] {t.RelativeFolder} → {t.Command ?? t.OpenFile}").ToList();
    }
    internal Task DevRunMenu() => Task.CompletedTask;
    internal void DevRunPick(int i) { }
    internal void DevRun() => RunOrStop();
    internal void DevRunOne(int i)
    {
        if (i < 0 || i >= _runTargets.Count) return;
        var t = _runTargets[i];
        if (IsRunningTarget(t)) StopRuns([_running[t.Id]], close: false); else StartRuns([t]);
    }
    internal void DevRunFold() => RunFold_Click(this, new RoutedEventArgs());
    internal string DevRunState() =>
        _running.Count == 0 ? "stopped" : "running: " + string.Join(", ", _running.Values.Select(s => s.Target.Name)) + " · " + RunSummary.Text;
#endif
}
