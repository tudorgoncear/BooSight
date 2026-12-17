using System.IO;
using Boo.Ai;
using System.Text;
using System.Windows;

namespace Boo.Workspace;

/// <summary>A tool on the «Tools» screen: title, what it does, whether it uses the AI or runs on your PC, icon and what clicking does.</summary>
public enum ToolGroup { All, Reports, Chat, Local }
public sealed record ToolItem(string Title, string Description, string Summary, ToolGroup Group, string Icon, Func<Task> Run)
{
    public string Kind => Group switch
    {
        ToolGroup.Chat => Loc.T("AI · chat"),
        ToolGroup.Local => Loc.T("On your PC"),
        _ => "Claude Code"
    };
}

/// <summary>A statistics row: language, files, lines, its bar length (0–100, relative to the largest) and its share of the total.</summary>
public sealed record LangStat(string Name, int Files, long Lines, double BarPercent, string Share)
{
    // With your PC's number format (150.180), like the totals; StringFormat in XAML would use English (150,180).
    public string LinesText => Lines.ToString("N0");
    public string FilesText => Files.ToString("N0");
}

/// <summary>Statistics totals (what shows big on top).</summary>
public sealed record StatsTotals(string TotalLines, string TotalFiles, string LanguageCount, string MainLanguage);

/// <summary>
/// Project tools, inside the editor (top-left button; and whenever no files are open): architecture diagram, typical
/// requests to the AI (explain, review, security, tests, document, dependencies) and utilities that run instantly
/// on your PC (statistics, pending tasks).
/// </summary>
public partial class ToolsView : System.Windows.Controls.UserControl
{
    private WorkspaceViewModel _vm = null!;
    private WorkspaceWindow _workspace = null!;

    /// <summary>Card columns depending on the width the editor leaves (3, 2 or 1).</summary>
    public static readonly DependencyProperty ColumnsProperty =
        DependencyProperty.Register(nameof(Columns), typeof(int), typeof(ToolsView), new PropertyMetadata(3));

    public int Columns
    {
        get => (int)GetValue(ColumnsProperty);
        set => SetValue(ColumnsProperty, value);
    }

    public ToolsView()
    {
        InitializeComponent();
        SizeChanged += (_, e) => Columns = e.NewSize.Width >= 960 ? 3 : e.NewSize.Width >= 640 ? 2 : 1;
        // When it appears, always from the top (otherwise WPF sometimes leaves it scrolled down when placing focus)
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true)
                Dispatcher.BeginInvoke(Scroller.ScrollToTop, System.Windows.Threading.DispatcherPriority.Loaded);
        };
        Loaded += (_, _) => Dispatcher.BeginInvoke(Scroller.ScrollToTop, System.Windows.Threading.DispatcherPriority.ContextIdle);
    }

    private void Back_Click(object sender, RoutedEventArgs e) => _workspace.HideTools();

    /// <summary>Called once, when the project window is created.</summary>
    public void Attach(WorkspaceViewModel vm, WorkspaceWindow workspace)
    {
        _vm = vm;
        _workspace = workspace;
        Heading.Text = Loc.F("Tools for {0}", vm.ProjectName);

        
        var tools = new List<ToolItem>
        {
            new(Loc.T("Architecture diagram"),
                Loc.T("The AI analyzes the project (read-only) and BooSight draws its pieces and how they talk to each other: applications, layers, databases and services."),
                Loc.T("Explore the layers and follow connections on the map."), ToolGroup.Reports, "M16,16 L22,16 L22,22 L16,22 Z M2,16 L8,16 L8,22 L2,22 Z M9,2 L15,2 L15,8 L9,8 Z M5,16 L5,13 A1,1 0 0 1 6,12 L18,12 A1,1 0 0 1 19,13 L19,16 M12,12 L12,8",
                OpenArchitecture),
            new(Loc.T("Explain the project"),
                Loc.T("What it does, how it's organized and where to start reading, as if for someone new."),
                Loc.T("Find out what it does and where to start reading."), ToolGroup.Reports, "M12,7 L12,21 M3,18 A1,1 0 0 1 2,17 L2,4 A1,1 0 0 1 3,3 L8,3 A4,4 0 0 1 12,7 A4,4 0 0 1 16,3 L21,3 A1,1 0 0 1 22,4 L22,17 A1,1 0 0 1 21,18 L15,18 A3,3 0 0 0 12,21 A3,3 0 0 0 9,18 Z",
                () => Report("explicar", Loc.T("Explain the project"), """
                    Explain this project to me as to a newcomer: what it does, how it's organised (folders, projects, layers),
                    what the main pieces are and how they communicate, and where to start reading the code. Don't change anything.
                    """)),
            new(Loc.T("Review the code"),
                Loc.T("Looks for bugs, fragile code and improvements, sorted by importance and with the file and line."),
                Loc.T("Find bugs by severity, with file and line numbers."), ToolGroup.Reports, "M13.25,8.75 L15.5,11 L13.25,13.25 M8.75,8.75 L6.5,11 L8.75,13.25 M11,3 A8,8 0 1 1 11,19 A8,8 0 1 1 11,3 Z M21,21 L16.7,16.7",
                () => Report("revisar", Loc.T("Review the code"), """
                    Review this project's code looking for bugs, unhandled cases, fragile or duplicated code and clear improvements.
                    Order them from most to least important, with the file and line, why it's a problem and how you'd fix it. Don't change anything yet.
                    """)),
            new(Loc.T("Security review"),
                Loc.T("Secrets in the code, unvalidated input, injection, authentication and permissions, dependencies with known flaws."),
                Loc.T("Check secrets, permissions and vulnerable packages."), ToolGroup.Reports, "M20,13 C20,18 16.5,20.5 12.34,21.95 A1,1 0 0 1 11.67,21.94 C7.5,20.5 4,18 4,13 L4,6 A1,1 0 0 1 5,5 C7,5 9.5,3.8 11.24,2.28 A1.17,1.17 0 0 1 12.76,2.28 C14.51,3.81 17,5 19,5 A1,1 0 0 1 20,6 Z",
                () => Report("seguridad", Loc.T("Security review"), """
                    Do a security review of this project: secrets or passwords in the code or configuration, unvalidated inputs,
                    injection (SQL, commands, XSS), authentication and permissions, CORS and headers, and dependencies with known vulnerabilities.
                    For each finding: severity, file and line, how it would be exploited and how to fix it. Don't change anything yet.
                    """)),
            new(Loc.T("Write tests"),
                Loc.T("Tests for the most important things that aren't tested yet, with the framework the project already uses. Done in the chat, where you see and can undo each change."),
                Loc.T("Cover missing cases with your existing test framework."), ToolGroup.Chat, "M10,2 L10,9.5 L4.5,20 A1,1 0 0 0 5.4,21.5 L18.6,21.5 A1,1 0 0 0 19.5,20 L14,9.5 L14,2 M8.5,2 L15.5,2 M7,15 L17,15",
                () => Chat(Loc.T("Write tests"), readOnly: false, """
                    Look at which important parts of the project have no tests and write tests for them, using the test framework the project
                    already uses (or the language's usual one if there's none). Start with the business logic. Run the tests when you're done.
                    """)),
            new(Loc.T("Document the project"),
                Loc.T("A clear README: what it is, how to install, configure, run and deploy it. Done in the chat, where you see and can undo each change."),
                Loc.T("Create a README for setup, usage and deployment."), ToolGroup.Chat, "M15,2 L6,2 A2,2 0 0 0 4,4 L4,20 A2,2 0 0 0 6,22 L18,22 A2,2 0 0 0 20,20 L20,7 Z M14,2 L14,6 A2,2 0 0 0 16,8 L20,8 M10,9 L8,9 M16,13 L8,13 M16,17 L8,17",
                () => Chat(Loc.T("Document the project"), readOnly: false, """
                    Write or improve the project's README.md: what it is, requirements, how to install and configure it (without secrets),
                    how to run it locally, how to run the tests and how to deploy it. Clear and brief, in the language the developer writes to you in.
                    """)),
            new(Loc.T("Dependencies up to date"),
                Loc.T("Which packages are out of date or have security flaws, and what it would take to update them."),
                Loc.T("Check outdated packages and plan upgrades."), ToolGroup.Reports, "M11,21.73 A2,2 0 0 0 13,21.73 L20,17.73 A2,2 0 0 0 21,16 L21,8 A2,2 0 0 0 20,6.27 L13,2.27 A2,2 0 0 0 11,2.27 L4,6.27 A2,2 0 0 0 3,8 L3,16 A2,2 0 0 0 4,17.73 Z M12,22 L12,12 M3.29,7 L12,12 L20.71,7",
                () => Report("dependencias", Loc.T("Dependencies up to date"), """
                    Review the project's dependencies (NuGet, npm, pip, cargo, maven… whatever it uses): which are outdated,
                    which have known vulnerabilities and what breaking changes updating them would bring. Suggest an order to do it. Don't change anything yet.
                    """)),
            new(Loc.T("Browser"),
                Loc.T("Open your app in here and try it while the AI works: it reloads on its own when a file changes, and you can see it at phone size."),
                Loc.T("Try your app at desktop and mobile sizes."), ToolGroup.Local, "M12,2 A10,10 0 1 1 12,22 A10,10 0 1 1 12,2 Z M12,2 A14.5,14.5 0 0 0 12,22 A14.5,14.5 0 0 0 12,2 M2,12 L22,12",
                () => { _workspace.OpenBrowser(); return Task.CompletedTask; }),
            new(Loc.T("Architecture decisions"),
                Loc.T("Turns what the AIs have explained to you into decision records (ADRs) in docs/decisiones, sorted by layer. They stay up to date on their own with every new explanation."),
                Loc.T("Write decision records to docs/decisiones."), ToolGroup.Local, "M4,19.5 A2.5,2.5 0 0 1 6.5,17 L20,17 M6.5,2 L20,2 L20,22 L6.5,22 A2.5,2.5 0 0 1 4,19.5 L4,4.5 A2.5,2.5 0 0 1 6.5,2 Z M9,7 L16,7 M9,11 L14,11",
                Decisions),
            new(Loc.T("Project statistics"),
                Loc.T("How many files and lines there are in each language."),
                Loc.T("Count files and lines by language."), ToolGroup.Local, "M3,3 L3,19 A2,2 0 0 0 5,21 L21,21 M18,17 L18,9 M13,17 L13,5 M8,17 L8,14",
                Stats),
            new(Loc.T("Pending tasks"),
                Loc.T("The TODOs, FIXMEs and HACKs in the code, with their file and line."),
                Loc.T("Jump to TODO, FIXME and HACK comments."), ToolGroup.Local, "M13,5 L21,5 M13,12 L21,12 M13,19 L21,19 M3,17 L5,19 L9,15 M4,4 L8,4 A1,1 0 0 1 9,5 L9,9 A1,1 0 0 1 8,10 L4,10 A1,1 0 0 1 3,9 L3,5 A1,1 0 0 1 4,4 Z",
                Todos),
        };
        // In a workspace, first of all: let the AI complete the system map (how the projects talk).
        if (vm.IsSpace)
            tools.Insert(0, new(Loc.T("System map"),
                Loc.T("The AI looks at all the workspace's projects and writes in CLAUDE.md and AGENTS.md what each one does and how they communicate: that way it knows where to go. Done in the chat."),
                Loc.T("Describe how the projects communicate in the agent files."), ToolGroup.Chat, "M14.11,5.55 L8.89,2.94 A2,2 0 0 0 7.1,2.94 L3.55,4.72 A1,1 0 0 0 3,5.62 L3,19.38 A1,1 0 0 0 4.45,20.28 L7.1,18.95 A2,2 0 0 1 8.89,18.95 L14.11,21.56 A2,2 0 0 0 15.9,21.56 L20.45,19.28 A1,1 0 0 0 21,18.38 L21,4.62 A1,1 0 0 0 19.55,3.72 L16.9,5.05 A2,2 0 0 1 15.11,5.05 Z M15,5.76 L15,21.76 M9,3.24 L9,19.24",
                () => Chat(Loc.T("System map"), readOnly: false, """
                    Complete this workspace's system map. Look at all its projects (Program.cs, appsettings, docker/k8s,
                    HTTP clients, queues, GraphQL, databases) and write in CLAUDE.md and AGENTS.md, right after the marker
                    <!-- espacio:end --> (don't touch what's between the markers: BooSight keeps it up to date), a «## How they communicate» section:
                    what each project does in one line, its entry points (APIs and ports, queues, events) and who calls whom.
                    About 40 lines max: just enough to know which project to go to. Don't change any code.
                    """)));
        _catalog = tools;
        foreach (var (group, title) in new[] {
            (ToolGroup.All, Loc.T("All tools")), (ToolGroup.Reports, Loc.T("AI reports")),
            (ToolGroup.Chat, Loc.T("Edit in chat")), (ToolGroup.Local, Loc.T("On your PC")) })
        {
            var filter = new System.Windows.Controls.RadioButton { Content = title, Tag = group };
            filter.Checked += (_, _) => ShowCatalog(group);
            Filters.Children.Add(filter);
            filter.IsChecked = group == ToolGroup.All;
        }
        workspace.Closed += (_, _) => { _reportTimer.Stop(); _reportCts?.Cancel(); };
    }

    private List<ToolItem> _catalog = [];
    private ToolGroup _group;
    private int _viewVersion;
    private void Catalog_Click(object sender, RoutedEventArgs e) => ShowCatalog(_group);

    private void ShowCatalog(ToolGroup group)
    {
        _viewVersion++;
        _group = group;
        _reportTool = null;
        ResultPanel.Visibility = Visibility.Collapsed;
        Tools.Visibility = Filters.Visibility = Visibility.Visible;
        Tools.ItemsSource = group == ToolGroup.All ? _catalog : _catalog.Where(t => t.Group == group).ToList();
        Guide.Visibility = Visibility.Visible;
        Guide.Text = group switch
        {
            ToolGroup.Reports => Loc.T("Claude Code reads the project and saves the result. New reports use your subscription."),
            ToolGroup.Chat => Loc.T("Your selected agent can edit files in the chat. You can undo the changes."),
            ToolGroup.Local => Loc.T("These tools run on your PC without using AI."),
            _ => Loc.T("Claude Code uses your subscription. Chat tools can edit files.")
        };
        Buddy.Mood = group == ToolGroup.All ? Controls.GhostMood.Listening : Controls.GhostMood.Excited;
        Scroller.ScrollToTop();
    }

    private async void Tool_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ToolItem tool) return;
        _viewVersion++;
        await tool.Run();
    }

    private Task OpenArchitecture()
    {
        var open = Application.Current.Windows.OfType<ArchitectureWindow>().FirstOrDefault(w => w.Owner == _workspace);
        if (open is not null)
        {
            if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
            open.Activate();
        }
        else new ArchitectureWindow(_vm) { Owner = _workspace }.Show();
        return Task.CompletedTask;
    }

    /// <summary>Sends it to the AI right away, in a new conversation (the answer shows in the chat on the right).</summary>
    private Task Chat(string title, bool readOnly, string prompt)
    {
        _workspace.RunTool(title, prompt.ReplaceLineEndings(" ").Replace("  ", " ").Trim(), readOnly);
        return Task.CompletedTask;
    }

    // ───── On your PC ─────

    /// <summary>ADRs from the explanations: written to docs/decisiones and the index is opened.</summary>
    private async Task Decisions()
    {
        var all = _vm.Store.Items.ToList();
        var targets = _vm.NamedRoots
            .Where(p => all.Any(e => string.Equals(e.Project, p.Name, StringComparison.OrdinalIgnoreCase))).ToList();
        if (targets.Count == 0)
        {
            ShowResult(Loc.T("Architecture decisions"),
                Loc.F("There are no explanations for {0} yet. When an AI explains a decision in this project, you'll be able to turn it into an ADR here.", _vm.ProjectName));
            return;
        }
        ShowResult(Loc.T("Architecture decisions"), Loc.T("Writing…"));
        var version = _viewVersion;
        try
        {
            var done = await Task.Run(() => targets.Select(p => Services.AdrWriter.Write(p.Root, p.Name, all)).ToList());
            if (version != _viewVersion) return;
            int total = done.Sum(d => d.Count);
            ShowResult(Loc.T("Architecture decisions"),
                Loc.F("{0} decisions in {1}/, sorted by layer. From now on they update on their own every time an AI explains something in this project.", total, Services.AdrWriter.Folder));
            _workspace.OpenFileAt(done[0].Index, 1);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (version == _viewVersion) ShowResult(Loc.T("Architecture decisions"), Loc.F("Couldn't write them: {0}.", Services.Doctor.Why(ex)));
        }
    }

    private async Task Stats()
    {
        ShowResult(Loc.T("Project statistics"), Loc.T("Counting…"));
        var version = _viewVersion;
        var roots = _vm.AllRoots.ToList(); // in a workspace, all its projects
        var (rows, totals) = await Task.Run(() =>
        {
            var byLang = new Dictionary<string, (int Files, long Lines)>();
            int files = 0;
            foreach (var (root, f) in roots.SelectMany(r => ProjectFiles.Enumerate(r).Select(f => (r, f))))
            {
                if (CodeTodoScanner.InHiddenFolder(root, f) || !CodeTodoScanner.Languages.TryGetValue(Path.GetExtension(f), out var lang)) continue;
                try
                {
                    if (new FileInfo(f).Length > 3_000_000) continue;
                    long lines = File.ReadLines(f).LongCount();
                    var cur = byLang.GetValueOrDefault(lang);
                    byLang[lang] = (cur.Files + 1, cur.Lines + lines);
                    files++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            long total = byLang.Values.Sum(v => v.Lines);
            long max = byLang.Count == 0 ? 0 : byLang.Values.Max(v => v.Lines);
            var list = byLang.OrderByDescending(kv => kv.Value.Lines)
                .Select(kv => new LangStat(kv.Key, kv.Value.Files, kv.Value.Lines,
                    max == 0 ? 0 : 100.0 * kv.Value.Lines / max,
                    total == 0 ? "" : Pct(100.0 * kv.Value.Lines / total)))
                .ToList();
            var main = list.FirstOrDefault();
            return (list, new StatsTotals(total.ToString("N0"), files.ToString("N0"), list.Count.ToString(),
                main is null ? "—" : $"{main.Name} · {main.Share}"));
        });
        if (version != _viewVersion) return;
        if (rows.Count == 0)
        {
            ShowResult(Loc.T("Project statistics"), Loc.T("There are no code files to count."));
            return;
        }
        ShowResult(Loc.T("Project statistics"), "");
        ResultText.Visibility = Visibility.Collapsed;
        StatsPanel.DataContext = totals;
        StatsList.ItemsSource = rows;
        StatsPanel.Visibility = Visibility.Visible;

        static string Pct(double p) => p >= 10 ? $"{p:0} %" : p >= 1 ? $"{p:0.#} %" : "<1 %";
    }

    private async Task Todos()
    {
        ShowResult(Loc.T("Pending tasks"), Loc.T("Searching…"));
        var version = _viewVersion;
        await _vm.RefreshCodeTodosAsync(); // the same as the tasks button (in a workspace, all its projects')
        if (version != _viewVersion) return;
        var hits = _vm.CodeTodos.ToList();
        var count = _vm.CodeTodoTotal;
        const int MaxTodos = CodeTodoScanner.MaxTodos;

        if (count == 0)
        {
            ShowResult(Loc.T("Pending tasks: none"), Loc.T("There are no TODO, FIXME, HACK or XXX in the code comments."));
            return;
        }
        ResultPanel.Visibility = Visibility.Visible;
        ResultTitle.Text = count > MaxTodos ? Loc.F("Pending tasks: {0} (showing {1})", count, MaxTodos) : Loc.F("Pending tasks: {0}", count);
        ResultText.Visibility = Visibility.Collapsed;
        TodoHint.Visibility = Visibility.Visible;
        TodoList.Visibility = Visibility.Visible;
        TodoList.ItemsSource = hits;
        ResultPanel.BringIntoView();
    }

    private void Todo_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TodoHit hit) return;
        _workspace.OpenFileAt(hit.FullPath, hit.Line);
    }

    // ───── AI reports, right here ─────

    private string? _reportTool, _reportTitle, _reportPrompt;   // what's being shown
    private string? _runningTool, _runningTitle;                // what the AI is doing now (one at a time)
    private CancellationTokenSource? _reportCts;
    private ProjectReport? _shown;
    private string _progress = "";
    private DateTime _runStarted;
    private readonly System.Windows.Threading.DispatcherTimer _reportTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    /// <summary>Shows this tool's saved report; if there's none, asks the AI for it.</summary>
    private Task Report(string tool, string title, string prompt)
    {
        ShowResult(title, "");
        ResultText.Visibility = Visibility.Collapsed;
        ReportPanel.Visibility = Visibility.Visible;
        _reportTool = tool; _reportTitle = title; _reportPrompt = prompt;

        // Running: its previous report (or nothing), not the last one seen from another tool.
        if (_runningTool == tool) { ShowReport(ProjectReports.Load(_vm.Root, tool)); return Task.CompletedTask; }
        if (ProjectReports.Load(_vm.Root, tool) is { } saved) { ShowReport(saved); return Task.CompletedTask; }
        if (_runningTool is not null)
        {
            ShowReport(null);
            ReportStatus.Text = Loc.F("The AI is busy with “{0}”. When it finishes you can ask for this one.", _runningTitle);
            return Task.CompletedTask;
        }
        return RunReportAsync();
    }

    private async Task RunReportAsync()
    {
        if (_reportTool is not { } tool || _reportPrompt is not { } prompt || _runningTool is not null) return;
        _runningTool = tool; _runningTitle = _reportTitle;
        _reportCts = new CancellationTokenSource();
        _progress = Loc.T("Starting…");
        _runStarted = DateTime.Now;
        _reportTimer.Tick -= ReportTick;
        _reportTimer.Tick += ReportTick;
        _reportTimer.Start();
        ShowReport(null);
        RefreshReportState();

        var root = _vm.Root;
        var model = _vm.IsClaudeCode ? _vm.SelectedModel?.Key : null;
        var effort = _vm.IsClaudeCode ? _vm.SelectedEffort?.Key : null;
        var ct = _reportCts.Token;
        ProjectReport? result = null;
        string? error = null;
        try
        {
            var extras = _vm.ExtraFolders.ToList();
            result = await Task.Run(() => ProjectReports.RunAsync(root, tool, prompt, model, effort,
                p => Dispatcher.BeginInvoke(() => { _progress = p; RefreshReportState(); }), ct, extras));
        }
        catch (OperationCanceledException) { error = Loc.T("Cancelled."); }
        catch (Exception ex) { error = ex.Message; }
        finally
        {
            _reportTimer.Stop();
            _runningTool = _runningTitle = null;
            _reportCts.Dispose();
            _reportCts = null;
        }

        if (_reportTool != tool)
        {
            RefreshReportState();
            if (_reportTool != null && _shown == null) ReportStatus.Text = Loc.T("Ready to generate this report.");
            return;
        }
        if (result is not null) ShowReport(result);
        else
        {
            ShowReport(ProjectReports.Load(root, tool));
            ReportStatus.Text = error ?? "";
        }
    }

    private void ReportTick(object? sender, EventArgs e) => RefreshReportState();

    /// <summary>Top status and buttons depending on whether the AI is on this report.</summary>
    private void RefreshReportState()
    {
        bool running = _runningTool is not null && _runningTool == _reportTool;
        if (_reportTool != null) Buddy.Mood = running ? Controls.GhostMood.Thinking : Controls.GhostMood.Listening;
        ReportCancel.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        ReportRerun.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
        ReportRerun.IsEnabled = _runningTool is null;
        ReportCopy.Visibility = !running && _shown is not null ? Visibility.Visible : Visibility.Collapsed;
        if (running)
        {
            int s = (int)(DateTime.Now - _runStarted).TotalSeconds;
            ReportStatus.Text = Loc.F("The AI is looking at the project (read-only) · {0} s · {1}", s, _progress);
        }
    }

    private void ShowReport(ProjectReport? r)
    {
        _shown = r;
        ReportStatus.Text = "";
        ReportView.Markdown = r?.Markdown ?? "";
        ReportView.Visibility = r is null ? Visibility.Collapsed : Visibility.Visible;
        if (r is not null)
        {
            var when = r.CreatedAt.Date == DateTime.Today ? Loc.F("today {0:HH:mm}", r.CreatedAt) : r.CreatedAt.ToString(Loc.T("MM/dd/yyyy HH:mm"));
            ReportStatus.Text = Loc.F("Generated {0} with Claude Code", when) + (r.Model is { Length: > 0 } m ? $" ({m})" : "") + Loc.T(" · read-only");
        }
        RefreshReportState();
    }

    private async void ReportRerun_Click(object sender, RoutedEventArgs e) => await RunReportAsync();
    private void ReportCancel_Click(object sender, RoutedEventArgs e) => _reportCts?.Cancel();
    private void ReportCopy_Click(object sender, RoutedEventArgs e)
    {
        if (_shown is not null) Clipboard.SetText(_shown.Markdown);
    }

    private void ShowResult(string title, string text)
    {
        Tools.Visibility = Filters.Visibility = Visibility.Collapsed;
        Guide.Visibility = Visibility.Collapsed;
        Buddy.Mood = Controls.GhostMood.Listening;
        Scroller.ScrollToTop();
        ReportPanel.Visibility = Visibility.Collapsed;
        _reportTool = null;
        ResultPanel.Visibility = Visibility.Visible;
        ResultTitle.Text = title;
        ResultText.Text = text;
        ResultText.Visibility = Visibility.Visible;
        TodoHint.Visibility = Visibility.Collapsed;
        TodoList.Visibility = Visibility.Collapsed;
        TodoList.ItemsSource = null;
        StatsPanel.Visibility = Visibility.Collapsed;
        ResultPanel.BringIntoView();
    }
}
