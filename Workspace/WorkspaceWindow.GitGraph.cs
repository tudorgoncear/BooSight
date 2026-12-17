using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Boo.Workspace;

/// <summary>
/// Git branches and history at a glance: each branch is a vertical line in its colour, merges show where two
/// lines meet, the branch you're on is marked and a click on any branch (in the list or on its history
/// label) switches to it. Works with any remote (GitHub, GitLab…): it's all git on the local repository.
/// </summary>
public partial class WorkspaceWindow
{
    private Window? _graphWindow;

    /// <summary>Closes the git map window (if open).</summary>
    private void CloseGraph() => _graphWindow?.Close();
    private Grid? _graphHost;
    private TextBlock? _graphStatus;
    private WrapPanel? _graphActions;
    private string? _branchFrom;
    private bool _graphBusy;
    private Border? _graphDetail;
    private int _detailSeq;
    private int _graphLimit = 400;
    private string? _graphCurrent;
    /// <summary>The «Uncommitted changes» row: not a real commit, it hangs from where you are (HEAD).</summary>
    internal const string WorktreeHash = "~worktree~";

    internal sealed record GitCommit(string Hash, string[] Parents, string Refs, string Author, DateTime When, string Subject);
    internal enum SegKind { Through, In, Out }
    internal sealed record GraphSeg(SegKind Kind, int From, int To, int Color);
    internal sealed record GraphRow(GitCommit Commit, int Lane, int Color, List<GraphSeg> Segs, int Lanes)
    {
        public bool IsMerge => Commit.Parents.Length > 1;
    }

    private sealed record GitBranch(string Name, string Tip, string Track, bool Remote, string Upstream = "");

    private sealed record GitGraphData(
        List<GitCommit> Commits, List<GitBranch> Branches, string? Current, string? Head,
        List<(string Id, string Message)> Stashes, List<(string Code, string Path, string? Old)> Uncommitted, string? Error, string? Operation, List<string> Conflicts)
    {
        public int Changes => Uncommitted.Count;
    }

    // ───────────── Data ─────────────

    private GitGraphData LoadGitGraph()
    {
        var current = Git("branch", "--show-current").Output.Trim();
        var head = Git("rev-parse", "HEAD") is { Exit: 0 } h ? h.Output.Trim() : null;
        var uncommitted = Git("status", "--porcelain=v1", "-uall").Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(l => l.Length > 3).Select(l =>
            {
                var parts = l[3..].TrimEnd('\r').Split(" -> ");
                var code = l[..2].Contains('?') ? "A" : l[..2].Contains('U') ? "U" : l[..2].Contains('D') ? "D" : l[..2].Contains('R') ? "R" : l[..2].Contains('A') ? "A" : "M";
                return (Code: code, Path: Unquote(parts[^1].Trim()), Old: parts.Length > 1 ? Unquote(parts[0].Trim()) : (string?)null);
            }).ToList();

        var branches = new List<GitBranch>();
        var refs = Git("for-each-ref", "--format=%(refname)%1f%(refname:short)%1f%(objectname)%1f%(upstream:track)%1f%(upstream:short)", "refs/heads", "refs/remotes");
        foreach (var line in refs.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = line.Split('\x1f');
            if (f.Length < 4 || f[0].EndsWith("/HEAD")) continue;
            var remote = f[0].StartsWith("refs/remotes/");
            if (remote && !f[1].Contains('/')) continue; // plain «origin» is the remote's HEAD
            branches.Add(new(f[1], f[2], f[3].Trim('[', ']'), remote, f.Length > 4 ? f[4].Trim() : ""));
        }

        // By its hash, not «stash@{N}» (the number changes if something else is stashed meanwhile).
        var stashes = Git("stash", "list", "--format=%H%x1f%s").Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split('\x1f')).Where(f => f.Length == 2)
            .Select(f => (f[0], System.Text.RegularExpressions.Regex.Replace(f[1], @"^(On|WIP on) [^:]+: ", ""))).ToList();

        var commits = new List<GitCommit>();
        string? error = null;
        if (head is not null)
        {
            // Branches, remotes and tags (not --all: stashes would put odd commits in the drawing).
            var log = Git("log", "--branches", "--remotes", "--tags", "HEAD", "--topo-order", "-n", _graphLimit.ToString(CultureInfo.InvariantCulture), "--decorate=short",
                "--format=%H%x1f%P%x1f%D%x1f%an%x1f%at%x1f%s%x1e");
            if (log.Exit != 0) error = GitError(log);
            foreach (var rec in log.Output.Split('\x1e'))
            {
                var f = rec.Trim('\r', '\n').Split('\x1f');
                if (f.Length < 6) continue;
                var when = long.TryParse(f[4], out var t) ? DateTimeOffset.FromUnixTimeSeconds(t).LocalDateTime : DateTime.MinValue;
                commits.Add(new(f[0], f[1].Split(' ', StringSplitOptions.RemoveEmptyEntries), f[2], f[3], when, f[5]));
            }
        }
        var (operation, conflicts) = GitOperation();
        return new(commits, branches, current.Length > 0 ? current : null, head, stashes, uncommitted, error, operation, conflicts);
    }

    /// <summary>Is there a merge, rebase or cherry-pick half done? And which files have conflicts.</summary>
    private (string? Operation, List<string> Conflicts) GitOperation()
    {
        string? op = null;
        if (Git("rev-parse", "-q", "--verify", "MERGE_HEAD").Exit == 0) op = "merge";
        else if (Git("rev-parse", "-q", "--verify", "CHERRY_PICK_HEAD").Exit == 0) op = "cherry-pick";
        else if (Git("rev-parse", "-q", "--verify", "REVERT_HEAD").Exit == 0) op = "revert";
        else
        {
            foreach (var dir in new[] { "rebase-merge", "rebase-apply" })
                if (Git("rev-parse", "--git-path", dir).Output.Trim() is { Length: > 0 } rel
                    && Directory.Exists(System.IO.Path.Combine(_gitTop!, rel))) op = "rebase";
        }
        var conflicts = Git("diff", "--name-only", "--diff-filter=U").Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        return (op, conflicts);
    }

    /// <summary>
    /// Distributes commits into lanes: each lane waits for a commit (the parent of the one above). A commit stays in the
    /// lane that was waiting for it; its first parent continues along that lane and the other parents (merges) open or reuse another.
    /// Gaps aren't compacted, so a line never jumps column mid-drawing.
    /// </summary>
    internal static List<GraphRow> LayoutGraph(List<GitCommit> commits)
    {
        var lanes = new List<(string Hash, int Color)?>();
        int nextColor = 0;
        int Slot()
        {
            int i = lanes.FindIndex(l => l is null);
            if (i < 0) { lanes.Add(null); i = lanes.Count - 1; }
            return i;
        }

        var rows = new List<GraphRow>(commits.Count);
        foreach (var c in commits)
        {
            var segs = new List<GraphSeg>();
            var before = lanes.ToList();
            int k = before.FindIndex(l => l?.Hash == c.Hash);
            int color;
            if (k < 0) { k = Slot(); color = nextColor++; }
            else color = before[k]!.Value.Color;

            for (int i = 0; i < before.Count; i++)
            {
                if (before[i] is not { } l) continue;
                if (l.Hash == c.Hash) { segs.Add(new(SegKind.In, i, k, l.Color)); lanes[i] = null; }
            }
            lanes[k] = null;

            for (int pi = 0; pi < c.Parents.Length; pi++)
            {
                var p = c.Parents[pi];
                // The first parent always continues along the branch's lane (even if another line already waits for it: they join
                // where that parent is, which is exactly where the branch came out). The other parents join the line already waiting for them.
                int m = pi == 0 ? -1 : lanes.FindIndex(l => l?.Hash == p);
                int segColor;
                if (m >= 0) segColor = lanes[m]!.Value.Color;
                else if (pi == 0) { m = k; lanes[k] = (p, color); segColor = color; }
                else { m = Slot(); lanes[m] = (p, nextColor++); segColor = lanes[m]!.Value.Color; }
                segs.Add(new(SegKind.Out, k, m, segColor));
            }

            for (int i = 0; i < before.Count; i++)
                if (before[i] is { } l && l.Hash != c.Hash) segs.Add(new(SegKind.Through, i, i, l.Color));

            int width = Math.Max(Math.Max(before.Count, lanes.Count), k + 1);
            while (lanes.Count > 0 && lanes[^1] is null) lanes.RemoveAt(lanes.Count - 1);
            rows.Add(new(c, k, color, segs, width));
        }
        return rows;
    }

    // ───────────── Window ─────────────

    private void ShowGitGraph()
    {
        if (!IsGitRepo) { OfferCreateRepo(); return; }
        if (_graphWindow is { IsLoaded: true } open) { open.Activate(); return; }
        _branchFrom = null;
        _graphHost = new Grid();
        // A real window: moves by dragging from the top, resizes from the edges and closes with ✕ or Esc.
        // (It used to be a floating box that closed when clicking outside.)
        var win = _graphWindow = new Window
        {
            Owner = this, Title = Loc.F("Git · {0}", _vm.ProjectName), WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.CanResize,
            ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = _graphHost,
            Width = Math.Clamp(ActualWidth * 0.86, 640, 1240), Height = Math.Clamp(ActualHeight * 0.8, 420, 820), MinWidth = 640, MinHeight = 420,
            UseLayoutRounding = true, FontSize = 14,
        };
        System.Windows.Shell.WindowChrome.SetWindowChrome(win, new System.Windows.Shell.WindowChrome
        {
            CaptionHeight = 0, ResizeBorderThickness = new Thickness(6), GlassFrameThickness = new Thickness(0, 0, 0, 1),
            CornerRadius = new CornerRadius(0), UseAeroCaptionButtons = false,
        });
        win.SetResourceReference(BackgroundProperty, "Panel");
        win.SetResourceReference(FontFamilyProperty, "UiFont");
        win.SetResourceReference(ForegroundProperty, "Text");
        win.SourceInitialized += (_, _) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(win).Handle;
            int round = 2; // Windows 11 rounded corners
            DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int));
            Themes.ThemeManager.ApplyChrome(win);
        };
        win.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape && !(Keyboard.FocusedElement is TextBox { Text.Length: > 0 })) { win.Close(); e.Handled = true; } };
        win.Closed += (_, _) =>
        {
            if (_gitConsoleInMap) DetachGitConsole(); // the console stays for next time (and shows again when opening the map)
            _graphWindow = null;
            _graphHost = null;
            Activate();
        };
        win.Show();
        _ = OpenGraphAsync();
    }

    private DateTime? _lastFetch;

    /// <summary>
    /// What's there is shown right away and, in the background, the server is checked (git fetch): that way «Pull» knows if there's anything new. Without
    /// this, what others pushed didn't show until clicking «Refresh branches».
    /// </summary>
    private async Task OpenGraphAsync()
    {
        await FillGitGraphAsync();
        if (_lastFetch is { } last && DateTime.Now - last < TimeSpan.FromMinutes(2)) return;
        var r = await Task.Run(() => GitTimed(90_000, "fetch", "--all", "--prune", "--quiet"));
        if (r.Exit == 0) _lastFetch = DateTime.Now;
        if (_graphHost is not null && !_graphBusy) await FillGitGraphAsync();
    }

    private async Task FillGitGraphAsync(string? keepStatus = null, string statusBrush = "TextDim")
    {
        if (_graphHost is null) return;
        var data = await Task.Run(LoadGitGraph);
        // What you have uncommitted goes at the very top, hanging from where you are.
        var commits = data.Uncommitted.Count > 0 && data.Head is { } headHash
            ? [new GitCommit(WorktreeHash, [headHash], "", "", DateTime.Now, ""), .. data.Commits]
            : data.Commits;
        var rows = LayoutGraph(commits);
        var colorOf = rows.GroupBy(r => r.Commit.Hash).ToDictionary(g => g.Key, g => g.First().Color);
        _graphCurrent = data.Current;

        var host = _graphHost;
        host.Children.Clear();
        host.RowDefinitions.Clear();
        host.ColumnDefinitions.Clear();
        host.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        host.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        host.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(250) });
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Top: where you are and the usual actions.
        var top = TopBar(data);
        Grid.SetColumnSpan(top, 3);
        host.Children.Add(top);

        // Left: the branches (click = switch).
        var side = new ScrollViewer { Content = SidePanel(data, colorOf), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(10, 6, 6, 10) };
        var sideBorder = new Border { BorderThickness = new Thickness(0, 0, 1, 0), Child = side };
        sideBorder.SetResourceReference(Border.BorderBrushProperty, "Line");
        Grid.SetRow(sideBorder, 1);
        host.Children.Add(sideBorder);

        // Right: the history with its lines.
        UIElement graph;
        if (rows.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = data.Error ?? Loc.T("No commits yet. Make the first one and you'll see the history here."),
                Margin = new Thickness(24), TextWrapping = TextWrapping.Wrap, FontSize = 13,
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
            graph = empty;
        }
        else graph = HistoryList(rows, data);
        Grid.SetRow(graph, 1);
        Grid.SetColumn(graph, 1);
        host.Children.Add(graph);

        // On the right, when a commit is chosen: what changed (click a file: see its changes).
        _graphDetail = new Border { Width = 340, BorderThickness = new Thickness(1, 0, 0, 0), Visibility = Visibility.Collapsed };
        _graphDetail.SetResourceReference(Border.BorderBrushProperty, "Line");
        Grid.SetRow(_graphDetail, 1);
        Grid.SetColumn(_graphDetail, 2);
        host.Children.Add(_graphDetail);

        // Bottom: what just happened (and sometimes a button to fix it).
        _graphStatus = new TextBlock { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        _graphStatus.SetResourceReference(TextBlock.ForegroundProperty, statusBrush);
        _graphStatus.Text = keepStatus ?? (data.Commits.Count >= _graphLimit ? Loc.F("Showing the {0} most recent commits.", _graphLimit) : "");
        _graphActions = new WrapPanel { Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        if (data.Operation is not null || data.Conflicts.Count > 0) Dispatcher.BeginInvoke(() => ShowOperation(data, keepStatus), DispatcherPriority.Loaded);
        var bottom = new DockPanel { Margin = new Thickness(16, 8, 16, 10), MinHeight = 26 };
        DockPanel.SetDock(_graphActions, Dock.Right);
        bottom.Children.Add(_graphActions);
        bottom.Children.Add(_graphStatus);
        var bottomStack = new StackPanel();
        if (_gitConsoleInMap) PlaceGitConsole(bottomStack);
        bottomStack.Children.Add(bottom);
        // The status line only takes space when it says something (otherwise there was an empty gap under the console).
        var statusText = _graphStatus;
        var actions = _graphActions;
        void SyncBottom()
        {
            var want = statusText.Text.Length > 0 || actions.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (bottom.Visibility != want) bottom.Visibility = want;
        }
        SyncBottom();
        bottomStack.LayoutUpdated += (_, _) => SyncBottom();
        var bottomBorder = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Child = bottomStack };
        bottomBorder.SetResourceReference(Border.BorderBrushProperty, "Line");
        Grid.SetRow(bottomBorder, 2);
        Grid.SetColumnSpan(bottomBorder, 3);
        host.Children.Add(bottomBorder);
    }

    // ───── Git console: commands by hand (what has no button: tag, cherry-pick, reset, log with options…) ─────

    private sealed record GitCmdEntry(string Command, string Output, int Exit);
    private readonly List<GitCmdEntry> _gitCmdLog = [];
    private readonly Border _gitConsoleHost = new();
    private bool _gitConsoleInMap; // it stays open in the map (also when reopening it)
    private bool _gitCmdRunning;
    private string? _gitCmdPending;
    private readonly List<string> _gitCmdHistory = [];
    private int _gitCmdHistoryAt = -1;
    private TextBox? _gitCmdBox;

    /// <summary>
    /// A real console inside the map (opened with «›_ Console» at the top): terminal background, what you've run
    /// with its output, and the «❯ git» line at the bottom to type. Shortcuts with the most used commands.
    /// </summary>
    private void RenderGitConsole() => _gitConsoleHost.Child = BuildGitConsole();

    private UIElement BuildGitConsole()
    {
        bool inMap = GitConsoleWhere == GitConsolePlace.Map;
        var frame = new Border { CornerRadius = new CornerRadius(inMap ? 12 : 0), Margin = inMap ? new Thickness(12, 10, 12, 10) : new Thickness(0), BorderThickness = new Thickness(inMap ? 1 : 0), ClipToBounds = true };
        frame.SetResourceReference(Border.BackgroundProperty, "CodeBg");
        frame.SetResourceReference(Border.BorderBrushProperty, "LineStrong");
        var dock = new DockPanel();
        frame.Child = dock;

        // Header: name, shortcuts (click = typed and run) and close.
        var head = new DockPanel { Margin = new Thickness(14, 8, 8, 6) };
        var close = new Button { Content = "✕", Style = (Style)FindResource("IconButton"), Width = 24, Height = 24, FontSize = 11, ToolTip = Loc.T("Close the console") };
        System.Windows.Automation.AutomationProperties.SetName(close, Loc.T("Close the console"));
        close.Click += (_, _) => CloseGitConsole();
        DockPanel.SetDock(close, Dock.Right);
        head.Children.Add(close);
        // Where it shows: in the git map, at the bottom with the terminals or in a side editor.
        var move = new Button { Content = new TextBlock { Text = Loc.T("Move to ▾") }, Style = (Style)FindResource("GhostButton"), Padding = new Thickness(10, 1, 10, 2), MinHeight = 0, FontSize = 12, Margin = new Thickness(0, 0, 4, 0), Cursor = Cursors.Hand };
        System.Windows.Automation.AutomationProperties.SetName(move, Loc.T("Move the console elsewhere"));
        move.Click += (_, _) =>
        {
            var where = GitConsoleWhere;
            var menu = new ContextMenu { PlacementTarget = move, Placement = PlacementMode.Bottom };
            void Add(string text, bool enabled, Action act) { var mi = new MenuItem { Header = text, IsEnabled = enabled }; mi.Click += (_, _) => act(); menu.Items.Add(mi); }
            Add(Loc.T("To the git map"), where != GitConsolePlace.Map, () => { MoveGitConsole(GitConsolePlace.Map); });
            Add(Loc.T("Bottom, with the terminals"), where != GitConsolePlace.Bottom, () => MoveGitConsole(GitConsolePlace.Bottom));
            Add(Loc.T("To an editor on the right"), where != GitConsolePlace.Pane, () => MoveGitConsole(GitConsolePlace.Pane));
            Add(Loc.T("To an editor below"), where != GitConsolePlace.Pane, () => MoveGitConsole(GitConsolePlace.Pane, down: true));
            menu.IsOpen = true;
        };
        DockPanel.SetDock(move, Dock.Right);
        head.Children.Add(move);
        if (_gitCmdLog.Count > 0)
        {
            var clear = new Button { Content = Loc.T("Clear"), Style = (Style)FindResource("GhostButton"), Padding = new Thickness(10, 1, 10, 2), MinHeight = 0, FontSize = 12, Margin = new Thickness(0, 0, 4, 0) };
            clear.Click += (_, _) => { _gitCmdLog.Clear(); RenderGitConsole(); };
            DockPanel.SetDock(clear, Dock.Right);
            head.Children.Add(clear);
        }
        var name = new TextBlock { Text = "›_  " + Loc.T("Git console"), FontSize = 12.5, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
        name.SetResourceReference(TextBlock.ForegroundProperty, "AccentText");
        DockPanel.SetDock(name, Dock.Left);
        head.Children.Add(name);
        var chips = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        foreach (var example in new[] { "status", "log --oneline -10", "stash list", "tag", "remote -v", "diff --stat" })
        {
            var chip = new Button { Content = example, Style = (Style)FindResource("GhostButton"), Padding = new Thickness(9, 1, 9, 2), MinHeight = 0, FontSize = 11.5, Margin = new Thickness(0, 0, 4, 0), Cursor = Cursors.Hand, IsEnabled = !_gitCmdRunning };
            chip.SetResourceReference(Control.FontFamilyProperty, "Mono");
            chip.SetResourceReference(Control.ForegroundProperty, "TextDim");
            chip.ToolTip = Loc.F("Run git {0}", example);
            chip.Click += (_, _) => _ = RunGitCommandAsync(example);
            chips.Children.Add(chip);
        }
        head.Children.Add(chips);
        var headLine = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Child = head };
        headLine.SetResourceReference(Border.BorderBrushProperty, "Line");
        DockPanel.SetDock(headLine, Dock.Top);
        dock.Children.Add(headLine);

        // At the bottom, the typing line: «❯ git ▌», with no separate box (like in a terminal).
        var promptRow = new DockPanel { Margin = new Thickness(14, 6, 14, 10) };
        var prompt = new TextBlock { FontSize = 13, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        prompt.SetResourceReference(TextBlock.FontFamilyProperty, "Mono");
        var arrow = new System.Windows.Documents.Run("❯ ");
        arrow.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, _gitCmdRunning ? "TextFaint" : "AccentText");
        var gitWord = new System.Windows.Documents.Run("git");
        gitWord.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Text");
        prompt.Inlines.Add(arrow);
        prompt.Inlines.Add(gitWord);
        DockPanel.SetDock(prompt, Dock.Left);
        promptRow.Children.Add(prompt);
        var box = _gitCmdBox = new TextBox
        {
            FontSize = 13, BorderThickness = new Thickness(0), Background = Brushes.Transparent, Padding = new Thickness(0, 2, 0, 2),
            VerticalContentAlignment = VerticalAlignment.Center, IsEnabled = !_gitCmdRunning, Text = _gitCmdRunning ? "" : _gitCmdPending ?? "",
            Template = BareTextBox.Value, // without the frame of normal boxes: the line is part of the console
        };
        box.SetResourceReference(Control.FontFamilyProperty, "Mono");
        box.SetResourceReference(Control.ForegroundProperty, "Text");
        box.SetResourceReference(TextBoxBase.CaretBrushProperty, "Accent");
        System.Windows.Automation.AutomationProperties.SetName(box, Loc.T("Git command"));
        var hint = new TextBlock
        {
            Text = _gitCmdRunning ? Loc.T("running…") : Loc.T("type a command and press Enter · ↑ for previous ones"),
            FontSize = 12.5, IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center,
            Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed,
        };
        hint.SetResourceReference(TextBlock.FontFamilyProperty, "Mono");
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
        box.TextChanged += (_, _) => { hint.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; _gitCmdPending = box.Text; };
        box.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; _ = RunGitCommandAsync(box.Text); }
            else if (e.Key == Key.Escape && box.Text.Length > 0) { e.Handled = true; box.Clear(); }
            else if (e.Key == Key.Up && _gitCmdHistory.Count > 0)
            {
                e.Handled = true;
                _gitCmdHistoryAt = _gitCmdHistoryAt <= 0 ? _gitCmdHistory.Count - 1 : _gitCmdHistoryAt - 1;
                box.Text = _gitCmdHistory[_gitCmdHistoryAt];
                box.CaretIndex = box.Text.Length;
            }
            else if (e.Key == Key.Down && _gitCmdHistoryAt >= 0)
            {
                e.Handled = true;
                _gitCmdHistoryAt++;
                box.Text = _gitCmdHistoryAt < _gitCmdHistory.Count ? _gitCmdHistory[_gitCmdHistoryAt] : "";
                if (_gitCmdHistoryAt >= _gitCmdHistory.Count) _gitCmdHistoryAt = -1;
                box.CaretIndex = box.Text.Length;
            }
        };
        promptRow.Children.Add(new Grid { Children = { hint, box } });
        DockPanel.SetDock(promptRow, Dock.Bottom);
        dock.Children.Add(promptRow);

        // In the middle: what was run, each with its output (latest at the bottom, like in a terminal).
        if (_gitCmdLog.Count > 0)
        {
            var log = new StackPanel { Margin = new Thickness(14, 8, 14, 2) };
            foreach (var entry in _gitCmdLog.TakeLast(20))
            {
                var line = new TextBlock { FontSize = 12.5, Margin = new Thickness(0, 4, 0, 2), TextWrapping = TextWrapping.Wrap };
                line.SetResourceReference(TextBlock.FontFamilyProperty, "Mono");
                var a = new System.Windows.Documents.Run(entry.Exit == 0 ? "❯ " : "✗ ") { FontWeight = FontWeights.Bold };
                a.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, entry.Exit == 0 ? "Ok" : "Err");
                var c = new System.Windows.Documents.Run("git " + entry.Command) { FontWeight = FontWeights.SemiBold };
                c.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Text");
                line.Inlines.Add(a);
                line.Inlines.Add(c);
                if (entry.Exit != 0)
                {
                    var code = new System.Windows.Documents.Run("   " + Loc.F("exited with code {0}", entry.Exit)) { FontSize = 11.5 };
                    code.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Err");
                    line.Inlines.Add(code);
                }
                log.Children.Add(line);
                var output = new TextBox
                {
                    Text = entry.Output.Length == 0 ? Loc.T("(no output)") : entry.Output, IsReadOnly = true, BorderThickness = new Thickness(0),
                    Background = Brushes.Transparent, Padding = new Thickness(18, 0, 0, 4), FontSize = 12, TextWrapping = TextWrapping.NoWrap,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, Template = BareTextBox.Value,
                };
                output.SetResourceReference(Control.FontFamilyProperty, "Mono");
                output.SetResourceReference(Control.ForegroundProperty, entry.Output.Length == 0 ? "TextFaint" : "TextDim");
                System.Windows.Automation.AutomationProperties.SetName(output, Loc.F("Output of git {0}", entry.Command));
                log.Children.Add(output);
            }
            var scroll = new ScrollViewer { Content = log, MaxHeight = inMap ? 220 : double.PositiveInfinity, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            scroll.Loaded += (_, _) => scroll.ScrollToEnd();
            dock.Children.Add(scroll);
        }
        else dock.Children.Add(new Border { Height = 2 });

        Dispatcher.BeginInvoke(() => { if (!_gitCmdRunning) box.Focus(); }, DispatcherPriority.Input);
        return frame;
    }

    /// <summary>A text box with no frame or background (just the text, which can be selected and copied).</summary>
    private static readonly Lazy<ControlTemplate> BareTextBox = new(() => (ControlTemplate)System.Windows.Markup.XamlReader.Parse(
        """
        <ControlTemplate TargetType="TextBox" xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                         xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <ScrollViewer x:Name="PART_ContentHost" Padding="{TemplateBinding Padding}" Background="Transparent" Focusable="False"
                        HorizontalScrollBarVisibility="{TemplateBinding HorizontalScrollBarVisibility}" VerticalScrollBarVisibility="Hidden"/>
        </ControlTemplate>
        """));

    private enum GitConsolePlace { None, Map, Bottom, Pane }
    private TerminalSession? _gitConsoleTab;

    /// <summary>Where the git console is now.</summary>
    private GitConsolePlace GitConsoleWhere =>
        _gitConsoleTab is { } t && _paneTerminals.ContainsValue(t) ? GitConsolePlace.Pane
        : _gitConsoleTab is { } b && _terminals.Contains(b) ? GitConsolePlace.Bottom
        : _gitConsoleInMap && _graphHost is not null ? GitConsolePlace.Map
        : GitConsolePlace.None;

    /// <summary>Places it somewhere (in the map, the bottom panel or a side editor) and removes it from wherever it was.</summary>
    private void MoveGitConsole(GitConsolePlace to, bool down = false)
    {
        var from = GitConsoleWhere;
        if (from == to && to != GitConsolePlace.Pane) return;
        if (from == GitConsolePlace.Pane && _paneTerminals.FirstOrDefault(kv => kv.Value == _gitConsoleTab).Key is { } pane)
        {
            ReturnTerminal(pane, show: true); // back to the bottom (and the editor closes)
            from = GitConsolePlace.Bottom;
        }
        if (from == GitConsolePlace.Bottom && to != GitConsolePlace.Pane && _gitConsoleTab is { } tab) { CloseTerminal(tab); from = GitConsolePlace.None; }
        if (from == GitConsolePlace.Map && to != GitConsolePlace.Map) { _gitConsoleInMap = false; DetachGitConsole(); }
        switch (to)
        {
            case GitConsolePlace.Map:
                _gitConsoleInMap = true;
                if (_graphWindow is null) { ShowGitGraph(); return; }
                _ = FillGitGraphAsync();
                return;
            case GitConsolePlace.Bottom:
            case GitConsolePlace.Pane:
                if (_gitConsoleTab is null || !_terminals.Contains(_gitConsoleTab))
                {
                    DetachGitConsole();
                    RenderGitConsole();
                    _gitConsoleHost.Visibility = Visibility.Collapsed;
                    _gitConsoleTab = new TerminalSession(Loc.T("Git"), Loc.T("Git console: type git commands"), _gitConsoleHost, isReadOnly: true) { CanClose = true };
                    _terminals.Add(_gitConsoleTab);
                    TerminalHost.Children.Add(_gitConsoleHost);
                    TerminalTabs.ItemsSource ??= _terminals;
                }
                if (to == GitConsolePlace.Bottom) { Activate(_gitConsoleTab); ShowPanel(); }
                else TerminalToSplit(0, down, _gitConsoleTab);
                break;
        }
        RenderGitConsole();
        if (_graphHost is not null) _ = FillGitGraphAsync();
        Dispatcher.BeginInvoke(() => _gitCmdBox?.Focus(), DispatcherPriority.Input);
    }

    /// <summary>The console's ✕: closes it wherever it is (the command history stays for next time).</summary>
    private void CloseGitConsole()
    {
        switch (GitConsoleWhere)
        {
            case GitConsolePlace.Pane when _paneTerminals.FirstOrDefault(kv => kv.Value == _gitConsoleTab).Key is { } pane:
                ReturnTerminal(pane, show: true);
                if (_gitConsoleTab is { } t1) CloseTerminal(t1);
                break;
            case GitConsolePlace.Bottom when _gitConsoleTab is { } t2:
                CloseTerminal(t2);
                if (_terminals.Count == 0) HideTerminal(); else if (_activeTerminal is null) Activate(_terminals[0]);
                break;
            case GitConsolePlace.Map:
                _gitConsoleInMap = false;
                DetachGitConsole();
                _ = FillGitGraphAsync();
                break;
        }
    }

    private void PlaceGitConsole(Panel into)
    {
        DetachGitConsole();
        _gitConsoleHost.Visibility = Visibility.Visible;
        into.Children.Add(_gitConsoleHost);
        RenderGitConsole();
    }

    private void DetachGitConsole()
    {
        switch (_gitConsoleHost.Parent)
        {
            case Panel p: p.Children.Remove(_gitConsoleHost); break;
            case Decorator d: d.Child = null; break;
        }
    }

    private async Task RunGitCommandAsync(string line)
    {
        var text = line.Trim();
        if (text.StartsWith("git ", StringComparison.OrdinalIgnoreCase)) text = text[4..].Trim();
        if (text.Length == 0 || _gitCmdRunning) return;
        var args = SplitArgs(text);
        _gitCmdHistory.Remove(text);
        _gitCmdHistory.Add(text);
        _gitCmdHistoryAt = -1;
        if (GitConsoleWhere == GitConsolePlace.None) MoveGitConsole(_graphWindow is not null ? GitConsolePlace.Map : GitConsolePlace.Bottom);
        _gitCmdRunning = true;
        _gitCmdPending = null;
        RenderGitConsole();
        // No editor (whatever would open it keeps the default message or is cancelled) and no password prompts here:
        // truly interactive things are better in a terminal.
        var r = await Task.Run(() => Git(["-c", "core.editor=true", "-c", "sequence.editor=true", .. args]));
        var output = (r.Output + (r.Error.Length > 0 ? (r.Output.Length > 0 ? "\n" : "") + r.Error : "")).TrimEnd();
        if (output.Length > 30_000) output = output[..30_000] + "\n…";
        _gitCmdLog.Add(new GitCmdEntry(text, output, r.Exit));
        _gitCmdRunning = false;
        RenderGitConsole();
        await RefreshGitAsync();
        if (_graphHost is not null) await FillGitGraphAsync();
        if (_vm.Documents.Any()) _vm.AfterGitChanged(); // if it changed files (checkout, reset, stash…), the editor updates
    }

    /// <summary>Splits arguments respecting quotes: commit -m "login fix" → [commit, -m, login fix].</summary>
    private static string[] SplitArgs(string s)
    {
        var list = new List<string>();
        var cur = new System.Text.StringBuilder();
        char quote = '\0';
        bool any = false;
        foreach (var c in s)
        {
            if (quote != '\0') { if (c == quote) quote = '\0'; else cur.Append(c); continue; }
            if (c is '"' or '\'') { quote = c; any = true; continue; }
            if (char.IsWhiteSpace(c)) { if (cur.Length > 0 || any) { list.Add(cur.ToString()); cur.Clear(); any = false; } continue; }
            cur.Append(c);
        }
        if (cur.Length > 0 || any) list.Add(cur.ToString());
        return [.. list];
    }

    private UIElement TopBar(GitGraphData data)
    {
        var title = new TextBlock { Text = Loc.T("Git"), FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        title.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        var where = new TextBlock { FontSize = 13, Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        where.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
        if (data.Current is { } cur)
        {
            where.Inlines.Add(Loc.T("You're on branch "));
            var b = new System.Windows.Documents.Run(cur) { FontWeight = FontWeights.SemiBold };
            b.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Text");
            where.Inlines.Add(b);
        }
        else if (data.Head is not null) where.Text = Loc.F("You're on a detached commit ({0}), no branch", data.Head[..7]);
        else where.Text = Loc.T("Repository with no commits yet");

        var commit = new Button
        {
            Content = data.Changes > 0 ? Loc.F("Commit ({0})", data.Changes) : Loc.T("No changes"),
            IsEnabled = data.Changes > 0, Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(6, 0, 0, 0),
            ToolTip = Loc.T("Pick the files and write the commit message"),
        };
        if (data.Changes > 0 && TryFindResource("AccentButton") is Style primary) commit.Style = primary;
        else commit.Style = (Style)FindResource("GhostButton");
        commit.Click += (_, _) => { CloseGraph(); ShowCommit(); };

        Button Ghost(string text, string tip, Func<Task> act)
        {
            var b = new Button { Content = text, Style = (Style)FindResource("GhostButton"), Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(6, 0, 0, 0), ToolTip = tip };
            b.Click += async (_, _) => await act();
            return b;
        }
        var fetch = Ghost(Loc.T("Refresh branches"), Loc.T("Checks the server (GitHub, GitLab…) for new branches or commits without touching your files (git fetch)"),
            () => RunGitAsync(Loc.T("Checking the server…"), Loc.T("Branches refreshed."), ["fetch", "--all", "--prune"]));
        // Pull and push, only when there's something: ↓ server commits you don't have yet, ↑ yours not pushed.
        var mine = data.Branches.FirstOrDefault(b => !b.Remote && b.Name == data.Current);
        int ahead = mine is not null && System.Text.RegularExpressions.Regex.Match(mine.Track, @"ahead (\d+)") is { Success: true } ma ? int.Parse(ma.Groups[1].Value) : 0;
        int behind = mine is not null && System.Text.RegularExpressions.Regex.Match(mine.Track, @"behind (\d+)") is { Success: true } mb ? int.Parse(mb.Groups[1].Value) : 0;
        bool hasUpstream = mine is { Upstream.Length: > 0 } && !mine.Track.Contains("gone");
        bool hasRemote = data.Branches.Any(b => b.Remote);
        var checkedAt = _lastFetch is { } lf ? Loc.F(" (checked at {0:HH:mm})", lf) : "";
        var pull = Ghost(behind > 0 ? Loc.F("Pull ↓{0}", behind) : Loc.T("Pull"),
            behind > 0 ? Loc.F("Pulls the {0} new commits of your branch from the server (git pull)", behind)
            : hasUpstream ? Loc.T("You already have everything from your branch on the server") + checkedAt : Loc.T("Your branch isn't on the server: nothing to pull"),
            () => PullAsync());
        pull.IsEnabled = behind > 0;
        var push = Ghost(ahead > 0 ? Loc.F("Push ↑{0}", ahead) : !hasUpstream && hasRemote && data.Current is not null ? Loc.T("Publish branch") : Loc.T("Push"),
            ahead > 0 ? Loc.F("Pushes your {0} commits to the server (git push)", ahead)
            : !hasUpstream && hasRemote && data.Current is not null ? Loc.T("Your branch isn't on the server yet: push it so others can see it (git push)")
            : Loc.T("Nothing to push: the server already has all your commits"),
            PushAsync);
        push.IsEnabled = ahead > 0 || (!hasUpstream && hasRemote && data.Current is not null);
        foreach (var b in new[] { pull, push }) { ToolTipService.SetShowOnDisabled(b, true); if (!b.IsEnabled) b.Opacity = 0.45; }
        if (behind > 0 && TryFindResource("AccentText") is Brush accent) pull.Foreground = accent;

        // The console: for what has no button. Opened and closed here.
        var console = new Button
        {
            Content = new TextBlock { Text = "›_  " + Loc.T("Console") }, Style = (Style)FindResource("GhostButton"), Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(6, 0, 0, 0),
            ToolTip = Loc.T("Type git commands (tag, cherry-pick, reset, log with options…)"),
        };
        bool consoleHere = GitConsoleWhere == GitConsolePlace.Map;
        if (consoleHere) { console.SetResourceReference(Control.BackgroundProperty, "Panel3"); console.SetResourceReference(Control.ForegroundProperty, "AccentText"); }
        console.Cursor = Cursors.Hand;
        System.Windows.Automation.AutomationProperties.SetName(console, consoleHere ? Loc.T("Close the git console") : Loc.T("Open the git console"));
        console.Click += (_, _) => { if (consoleHere) CloseGitConsole(); else MoveGitConsole(GitConsolePlace.Map); };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { console, fetch, pull, push, commit } };
        var closeWin = new Button { Content = "✕", Style = (Style)FindResource("IconButton"), Width = 30, Height = 30, FontSize = 13, Margin = new Thickness(10, 0, 0, 0), ToolTip = Loc.T("Close (Esc)") };
        System.Windows.Automation.AutomationProperties.SetName(closeWin, Loc.T("Close the git map"));
        closeWin.Click += (_, _) => CloseGraph();
        buttons.Children.Add(closeWin);
        var bar = new DockPanel { Margin = new Thickness(18, 12, 14, 12), Background = Brushes.Transparent };
        // Dragging from the top bar (where there are no buttons) moves the window.
        bar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject d && FindUp<ButtonBase>(d) is null && e.ClickCount == 1)
                try { _graphWindow?.DragMove(); } catch (InvalidOperationException) { }
        };
        bar.Cursor = Cursors.SizeAll;
        DockPanel.SetDock(buttons, Dock.Right);
        bar.Children.Add(buttons);
        bar.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { title, where } });
        var border = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Child = bar };
        border.SetResourceReference(Border.BorderBrushProperty, "Line");
        return border;
    }

    private static TextBlock GitSection(string text)
    {
        var t = new TextBlock { Text = text, FontSize = 11.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(6, 12, 0, 4) };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
        return t;
    }

    private UIElement SidePanel(GitGraphData data, Dictionary<string, int> colorOf)
    {
        var panel = new StackPanel();
        var locals = data.Branches.Where(b => !b.Remote).OrderByDescending(b => b.Name == data.Current).ThenBy(b => b.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var localNames = data.Branches.Where(b => !b.Remote).Select(b => b.Name).ToHashSet();
        // From the server, only the ones you don't have here are listed (the rest are already above, with ☁ if they track the server).
        var remotes = data.Branches.Where(b => b.Remote && !localNames.Contains(b.Name[(b.Name.IndexOf('/') + 1)..]))
            .OrderBy(b => b.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var remoteTails = data.Branches.Where(b => b.Remote).Select(b => b.Name[(b.Name.IndexOf('/') + 1)..]).ToHashSet();

        panel.Children.Add(GitSection(Loc.T("Branches")));
        foreach (var b in locals) panel.Children.Add(BranchRow(b, b.Name == data.Current, colorOf, remoteTails.Contains(b.Name), data.Current));
        if (locals.Count == 0)
        {
            var none = new TextBlock { Text = Loc.T("No branches yet."), Margin = new Thickness(8, 2, 0, 4), FontSize = 12.5 };
            none.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
            panel.Children.Add(none);
        }

        // New branch (from where you are, or from the commit chosen in the history).
        var label = new TextBlock
        {
            Text = _branchFrom is null ? Loc.T("New branch from here") : Loc.F("New branch from {0}", _branchFrom[..7]),
            FontSize = 11.5, Margin = new Thickness(6, 12, 0, 4),
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
        var name = new TextBox { Padding = new Thickness(6, 4, 6, 4), FontSize = 12.5, VerticalContentAlignment = VerticalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetName(name, Loc.T("New branch name"));
        var create = new Button { Content = Loc.T("Create"), Style = (Style)FindResource("GhostButton"), Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(6, 0, 0, 0) };
        async Task Create()
        {
            var n = name.Text.Trim().Replace(' ', '-');
            if (n.Length == 0) { name.Focus(); return; }
            string[] args = _branchFrom is null ? ["switch", "-c", n] : ["switch", "-c", n, _branchFrom];
            await RunGitAsync(Loc.F("Creating branch {0}…", n), Loc.F("Branch {0} created; you're on it now.", n), args, reloadFiles: _branchFrom is not null);
        }
        create.Click += async (_, _) => await Create();
        name.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; await Create(); } };
        var newRow = new DockPanel { Margin = new Thickness(4, 0, 2, 0) };
        DockPanel.SetDock(create, Dock.Right);
        newRow.Children.Add(create);
        newRow.Children.Add(name);
        panel.Children.Add(label);
        panel.Children.Add(newRow);
        if (_branchFrom is not null) Dispatcher.BeginInvoke(() => name.Focus(), DispatcherPriority.Input);

        if (remotes.Count > 0)
        {
            panel.Children.Add(GitSection(Loc.T("Only on the server")));
            foreach (var b in remotes) panel.Children.Add(BranchRow(b, false, colorOf, false, data.Current));
        }

        if (data.Stashes.Count > 0)
        {
            panel.Children.Add(GitSection(Loc.T("Changes set aside")));
            foreach (var (id, message) in data.Stashes)
            {
                var text = new TextBlock { Text = message, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, ToolTip = message };
                text.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
                var restore = new Button { Content = Loc.T("Restore"), Style = (Style)FindResource("GhostButton"), Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(6, 0, 0, 0),
                    ToolTip = Loc.T("Puts these changes back into your files (git stash apply; if it works, it's removed from the list)") };
                var stashSha = id;
                restore.Click += async (_, _) => await RestoreStashAsync(stashSha);
                var row = new DockPanel { Margin = new Thickness(8, 2, 2, 2) };
                DockPanel.SetDock(restore, Dock.Right);
                row.Children.Add(restore);
                row.Children.Add(text);
                panel.Children.Add(row);
            }
        }
        return panel;
    }

    private Button BranchRow(GitBranch b, bool current, Dictionary<string, int> colorOf, bool onServer, string? currentBranch)
    {
        var dot = new Ellipse { Width = 9, Height = 9, Margin = new Thickness(0, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center, StrokeThickness = 1.6 };
        if (colorOf.TryGetValue(b.Tip, out var c)) { dot.Fill = GitGraphCell.LaneBrush(c); }
        else dot.SetResourceReference(Shape.StrokeProperty, "TextFaint");
        if (current) { dot.SetResourceReference(Shape.StrokeProperty, "Text"); dot.Width = dot.Height = 11; }

        var name = new TextBlock { Text = b.Name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, FontSize = 13 };
        name.SetResourceReference(TextBlock.ForegroundProperty, current ? "Text" : b.Remote ? "TextDim" : "Text");
        if (current) name.FontWeight = FontWeights.SemiBold;
        var track = new TextBlock { FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
        track.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
        track.Text = current ? Loc.T("here") : "";
        if (b.Track.Length > 0)
        {
            var up = System.Text.RegularExpressions.Regex.Match(b.Track, @"ahead (\d+)");
            var down = System.Text.RegularExpressions.Regex.Match(b.Track, @"behind (\d+)");
            var t = (up.Success ? "↑" + up.Groups[1].Value + " " : "") + (down.Success ? "↓" + down.Groups[1].Value : "");
            if (t.Trim().Length > 0) track.Text = (track.Text + "  " + t).Trim();
        }
        if (onServer) track.Text = (track.Text + "  ☁").Trim();
        var row = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(dot, Dock.Left);
        DockPanel.SetDock(track, Dock.Right);
        row.Children.Add(dot);
        row.Children.Add(track);
        row.Children.Add(name);

        var button = new Button
        {
            Content = row, Style = (Style)FindResource("GhostButton"), Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 1, 0, 1),
            HorizontalContentAlignment = HorizontalAlignment.Stretch, MinHeight = 0, Cursor = current ? Cursors.Arrow : Cursors.Hand,
            ToolTip = (b.Track.Contains("ahead") || b.Track.Contains("behind") ? Loc.T("↑ your commits not pushed yet · ↓ server commits you don't have yet") + "\n" : "")
                + (onServer ? Loc.T("☁ also on the server") + "\n" : "")
                + (current ? Loc.T("This is the branch you're on")
                : b.Remote ? Loc.F("Click: work on {0} (creates your local copy of the server branch)", b.Name)
                : Loc.T("Click: switch to this branch")),
        };
        if (!current) button.Click += async (_, _) => await SwitchBranchAsync(b.Name, b.Remote);
        button.ContextMenu = BranchMenu(b.Name, b.Remote, current, currentBranch);
        button.ToolTip += "\n" + Loc.T("Right-click: merge, rename or delete");
        return button;
    }

    /// <summary>What can be done with a branch: merge it into yours, switch to it, rename it or delete it.</summary>
    private ContextMenu BranchMenu(string name, bool remote, bool current, string? currentBranch)
    {
        var menu = new ContextMenu();
        void Add(string header, Func<Task> act)
        {
            var mi = new MenuItem { Header = header };
            mi.Click += async (_, _) => await act();
            menu.Items.Add(mi);
        }
        if (!current)
        {
            Add(remote ? Loc.F("Work on {0}", name) : Loc.T("Switch to this branch"), () => SwitchBranchAsync(name, remote));
            if (currentBranch is not null)
                Add(Loc.F("Merge {0} into {1}", name, currentBranch), () => MergeBranchAsync(name, currentBranch));
        }
        if (!remote)
        {
            Add(Loc.T("Rename…"), () => { AskName(Loc.F("New name for {0}:", name), name, Loc.T("Rename"), n =>
                RunGitAsync(Loc.F("Renaming {0}…", name), Loc.F("It's now called {0}.", n), ["branch", "-m", name, n])); return Task.CompletedTask; });
            if (!current) Add(Loc.T("Delete the branch"), () => DeleteBranchAsync(name, force: false));
        }
        else Add(Loc.T("Delete from the server…"), () => { ConfirmDeleteRemote(name); return Task.CompletedTask; });
        return menu;
    }

    private static readonly Lazy<Style> GraphItemStyle = new(() => (Style)System.Windows.Markup.XamlReader.Parse(
        """
        <Style TargetType="ListBoxItem" xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
               xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <Setter Property="FocusVisualStyle" Value="{x:Null}"/>
          <Setter Property="HorizontalContentAlignment" Value="Stretch"/>
          <Setter Property="Template">
            <Setter.Value>
              <ControlTemplate TargetType="ListBoxItem">
                <Border x:Name="b" Background="Transparent" Padding="0">
                  <ContentPresenter/>
                </Border>
                <ControlTemplate.Triggers>
                  <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="b" Property="Background" Value="{DynamicResource HoverWash}"/></Trigger>
                  <Trigger Property="IsSelected" Value="True"><Setter TargetName="b" Property="Background" Value="{DynamicResource Panel2}"/></Trigger>
                </ControlTemplate.Triggers>
              </ControlTemplate>
            </Setter.Value>
          </Setter>
        </Style>
        """));

    private UIElement HistoryList(List<GraphRow> rows, GitGraphData data)
    {
        int lanes = Math.Min(16, rows.Max(r => r.Lanes));
        double cellWidth = GitGraphCell.Pad * 2 + Math.Max(0, lanes - 1) * GitGraphCell.LaneW;
        var locals = data.Branches.Where(b => !b.Remote).Select(b => b.Name).ToHashSet();

        var list = new ListBox { BorderThickness = new Thickness(0), Background = Brushes.Transparent, Padding = new Thickness(0, 4, 0, 4) };
        list.ItemContainerStyle = GraphItemStyle.Value;
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        var colorOf = rows.GroupBy(r => r.Commit.Hash).ToDictionary(g => g.Key, g => g.First().Color);
        var items = new List<FrameworkElement>();
        foreach (var r in rows)
        {
            var row = r.Commit.Hash == WorktreeHash ? WorktreeRow(r, cellWidth, data) : CommitRow(r, cellWidth, data, locals, colorOf);
            // What the screen reader reads (otherwise it said «DockPanel»).
            System.Windows.Automation.AutomationProperties.SetName(row, r.Commit.Hash == WorktreeHash ? Loc.T("Uncommitted changes") : $"{r.Commit.Subject}, {r.Commit.Author}, {r.Commit.Hash[..Math.Min(7, r.Commit.Hash.Length)]}");
            items.Add(row);
            list.Items.Add(row);
        }
        if (data.Commits.Count >= _graphLimit)
        {
            var more = new Button { Content = Loc.F("Load {0} more commits", 400), Style = (Style)FindResource("GhostButton"), Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(0, 8, 0, 8), HorizontalAlignment = HorizontalAlignment.Center };
            more.Click += async (_, _) => { if (_graphBusy) return; _graphLimit += 400; await FillGitGraphAsync(); };
            list.Items.Add(more);
        }
        list.SelectionChanged += async (_, _) =>
        {
            if (list.SelectedIndex >= 0 && list.SelectedIndex < rows.Count) await ShowCommitDetailAsync(rows[list.SelectedIndex], data);
        };

        // Search: message, author, hash, branch or tag, and commits that touched a file with that name.
        var search = new TextBox { Padding = new Thickness(8, 5, 8, 5), FontSize = 13, VerticalContentAlignment = VerticalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetName(search, Loc.T("Search the history"));
        var hint = new TextBlock { Text = Loc.T("Search the history: message, author, hash, branch or file"), FontSize = 13, Margin = new Thickness(11, 6, 0, 0), IsHitTestVisible = false };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
        var found = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        found.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(280) };
        int searchSeq = 0;
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            var q = search.Text.Trim();
            int seq = ++searchSeq;
            if (q.Length == 0)
            {
                foreach (var it in items) it.Visibility = Visibility.Visible;
                found.Text = "";
                return;
            }
            var byFile = q.Length < 2 ? [] : await Task.Run(() =>
            {
                var glob = new string(q.Where(ch => ch is not ('*' or '?' or '[' or ']')).ToArray());
                return Git("log", "--branches", "--remotes", "--tags", "HEAD", "-n", _graphLimit.ToString(CultureInfo.InvariantCulture), "--format=%H", "--",
                    $":(icase,glob)**/*{glob}*").Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet();
            });
            if (seq != searchSeq) return;
            int n = 0;
            for (int k = 0; k < rows.Count; k++)
            {
                var c = rows[k].Commit;
                bool hit = c.Hash != WorktreeHash && (c.Subject.Contains(q, StringComparison.OrdinalIgnoreCase) || c.Author.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || c.Hash.StartsWith(q, StringComparison.OrdinalIgnoreCase) || c.Refs.Contains(q, StringComparison.OrdinalIgnoreCase) || byFile.Contains(c.Hash));
                items[k].Visibility = hit ? Visibility.Visible : Visibility.Collapsed;
                if (hit) n++;
            }
            found.Text = n == 1 ? Loc.T("1 commit") : Loc.F("{0} commits", n);
        };
        search.TextChanged += (_, _) => { hint.Visibility = search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; timer.Stop(); timer.Start(); };
        search.KeyDown += (_, e) => { if (e.Key == Key.Escape && search.Text.Length > 0) { search.Text = ""; e.Handled = true; } };

        var bar = new DockPanel { Margin = new Thickness(12, 8, 14, 4) };
        DockPanel.SetDock(found, Dock.Right);
        bar.Children.Add(found);
        bar.Children.Add(new Grid { Children = { search, hint } });
        var panel = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        panel.Children.Add(bar);
        panel.Children.Add(list);
        return panel;
    }

    /// <summary>The top row: what you've changed that isn't in any commit yet.</summary>
    private FrameworkElement WorktreeRow(GraphRow r, double cellWidth, GitGraphData data)
    {
        var cell = new GitGraphCell(r, false) { Width = cellWidth, Height = GraphRowHeight, ClipToBounds = true };
        var text = new TextBlock
        {
            Text = data.Changes == 1 ? Loc.T("Uncommitted changes (1 file)") : Loc.F("Uncommitted changes ({0} files)", data.Changes),
            FontStyle = FontStyles.Italic, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0),
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
        var row = new DockPanel { Height = GraphRowHeight, Background = Brushes.Transparent, Margin = new Thickness(6, 0, 14, 0),
            ToolTip = Loc.T("What you've changed that isn't in any commit yet · click: see the files") };
        DockPanel.SetDock(cell, Dock.Left);
        row.Children.Add(cell);
        row.Children.Add(text);
        return row;
    }

    private const double GraphRowHeight = 28;

    private FrameworkElement CommitRow(GraphRow r, double cellWidth, GitGraphData data, HashSet<string> locals, Dictionary<string, int> colorOf)
    {
        var c = r.Commit;
        var cell = new GitGraphCell(r, c.Hash == data.Head) { Width = cellWidth, Height = GraphRowHeight, ClipToBounds = true };

        TextBlock Col(string text, double width, string brush, bool mono = false)
        {
            var t = new TextBlock { Text = text, Width = width, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Margin = new Thickness(10, 0, 0, 0) };
            t.SetResourceReference(TextBlock.ForegroundProperty, brush);
            if (mono) t.SetResourceReference(TextBlock.FontFamilyProperty, "Mono");
            return t;
        }
        var date = Col(GitAgo(c.When), 92, "TextFaint");
        var author = Col(c.Author, 120, "TextDim");
        var hash = Col(c.Hash[..7], 62, "TextFaint", mono: true);

        var chips = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var refs = c.Refs.Split(", ", StringSplitOptions.RemoveEmptyEntries).ToList();
        string LocalName(string x) => x.StartsWith("HEAD -> ") ? x[8..] : x;
        // A branch that's the same here and on the server shows just once, with ☁.
        var here = refs.Select(LocalName).Where(x => locals.Contains(x)).ToHashSet();
        bool Synced(string local) => refs.Any(x => !locals.Contains(x) && x.Contains('/') && x[(x.IndexOf('/') + 1)..] == local);
        var laneColor = r.Color;
        foreach (var raw in refs)
        {
            if (raw == "HEAD") chips.Children.Add(GitChip(Loc.T("here (no branch)"), ChipKind.Here, null, false, laneColor));
            else if (raw.StartsWith("HEAD -> ")) chips.Children.Add(GitChip(raw[8..], ChipKind.Current, null, false, laneColor, Synced(raw[8..])));
            else if (raw.StartsWith("tag: ")) chips.Children.Add(GitChip(raw[5..], ChipKind.Tag, null, false, laneColor));
            else if (locals.Contains(raw)) chips.Children.Add(GitChip(raw, ChipKind.Local, raw, false, laneColor, Synced(raw)));
            else if (!raw.EndsWith("/HEAD") && !(raw.Contains('/') && here.Contains(raw[(raw.IndexOf('/') + 1)..])))
                chips.Children.Add(GitChip(raw, ChipKind.Remote, raw, true, laneColor));
        }

        var subject = new TextBlock { Text = c.Subject, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, FontSize = 13, Margin = new Thickness(4, 0, 0, 0) };
        subject.SetResourceReference(TextBlock.ForegroundProperty, r.IsMerge ? "TextDim" : "Text");

        var row = new DockPanel { Height = GraphRowHeight, Background = Brushes.Transparent, Margin = new Thickness(6, 0, 14, 0) };
        DockPanel.SetDock(cell, Dock.Left);
        foreach (var e in new UIElement[] { date, author, hash }) DockPanel.SetDock(e, Dock.Right);
        row.Children.Add(cell);
        row.Children.Add(date);
        row.Children.Add(author);
        row.Children.Add(hash);
        row.Children.Add(new DockPanel { Children = { chips, subject } });
        DockPanel.SetDock(chips, Dock.Left);

        row.ToolTip = $"{c.Subject}\n{c.Author} · {c.When:g}\n{c.Hash}" + (r.IsMerge ? "\n" + Loc.T("Merge: two branches join here") : "");
        var menu = new ContextMenu();
        var fromHere = new MenuItem { Header = Loc.T("Create a branch from this commit") };
        fromHere.Click += async (_, _) => { if (_graphBusy) return; _branchFrom = c.Hash; await FillGitGraphAsync(Loc.F("Type the name of the new branch (it will start from {0}).", c.Hash[..7])); };
        var detach = new MenuItem { Header = Loc.T("View the project as it was in this commit") };
        detach.Click += async (_, _) => await SwitchBranchAsync(c.Hash, false, detach: true);
        var copy = new MenuItem { Header = Loc.T("Copy the hash") };
        copy.Click += (_, _) => { try { Clipboard.SetText(c.Hash); } catch { } };
        menu.Items.Add(fromHere);
        menu.Items.Add(detach);
        menu.Items.Add(copy);
        row.ContextMenu = menu;
        return row;
    }

    private enum ChipKind { Current, Local, Remote, Tag, Here }

    private FrameworkElement GitChip(string text, ChipKind kind, string? branch, bool remote, int color, bool synced = false)
    {
        var label = new TextBlock
        {
            Text = kind switch { ChipKind.Current => "✓ " + text, ChipKind.Tag => "◆ " + text, _ => text } + (synced ? "  ☁" : ""),
            FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center,
        };
        UIElement content = label;
        if (kind is ChipKind.Local or ChipKind.Remote)
        {
            var dot = new Ellipse { Width = 7, Height = 7, Fill = GitGraphCell.LaneBrush(color), Margin = new Thickness(0, 1, 5, 0), VerticalAlignment = VerticalAlignment.Center };
            content = new StackPanel { Orientation = Orientation.Horizontal, Children = { dot, label } };
        }
        var border = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(6, 1, 6, 2), Margin = new Thickness(0, 0, 5, 0), BorderThickness = new Thickness(1), Child = content, VerticalAlignment = VerticalAlignment.Center };
        if (synced) border.ToolTip = Loc.T("It's the same on the server too");
        switch (kind)
        {
            case ChipKind.Current or ChipKind.Here:
                border.SetResourceReference(Border.BackgroundProperty, "Accent");
                border.SetResourceReference(Border.BorderBrushProperty, "Accent");
                label.SetResourceReference(TextBlock.ForegroundProperty, "OnAccent");
                label.FontWeight = FontWeights.SemiBold;
                break;
            case ChipKind.Local:
                border.SetResourceReference(Border.BackgroundProperty, "Panel2");
                border.SetResourceReference(Border.BorderBrushProperty, "LineStrong");
                label.SetResourceReference(TextBlock.ForegroundProperty, "Text");
                break;
            default:
                border.Background = Brushes.Transparent;
                border.SetResourceReference(Border.BorderBrushProperty, "Line");
                label.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
                break;
        }
        if (branch is null) return border;
        border.Cursor = Cursors.Hand;
        border.ToolTip = Loc.F("Click: switch to {0}", branch) + (synced ? "\n" + Loc.T("It's the same on the server too") : "");
        border.MouseLeftButtonUp += async (_, e) => { e.Handled = true; await SwitchBranchAsync(branch, remote); };
        border.ContextMenu = BranchMenu(branch, remote, false, _graphCurrent);
        return border;
    }

    private static string GitAgo(DateTime t)
    {
        var d = DateTime.Now - t;
        if (d.TotalMinutes < 1) return Loc.T("now");
        if (d.TotalHours < 1) return Loc.F("{0} min ago", (int)d.TotalMinutes);
        if (d.TotalDays < 1) return Loc.F("{0} h ago", (int)d.TotalHours);
        if (d.TotalDays < 2) return Loc.T("yesterday");
        if (d.TotalDays < 30) return Loc.F("{0} days ago", (int)d.TotalDays);
        return t.ToString("d MMM yyyy", CultureInfo.CurrentUICulture);
    }

    // ───────────── A commit's details ─────────────

    private async Task ShowCommitDetailAsync(GraphRow r, GitGraphData data)
    {
        if (_graphDetail is not { } detail) return;
        if (r.Commit.Hash == WorktreeHash) { ShowWorktreeDetail(detail, data); return; }
        int seq = ++_detailSeq;
        var c = r.Commit;
        var parent = c.Parents.FirstOrDefault();
        var (body, files) = await Task.Run(() =>
        {
            var b = Git("log", "-1", "--format=%B", c.Hash).Output.Trim();
            string[] args = parent is null
                ? ["diff-tree", "--root", "--no-commit-id", "--name-status", "-r", "-M", c.Hash]
                : ["diff-tree", "--no-commit-id", "--name-status", "-r", "-M", parent, c.Hash];
            var f = Git(args).Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.TrimEnd('\r').Split('\t')).Where(x => x.Length >= 2)
                .Select(x => (Code: x[0][..1], Path: x[^1], Old: x.Length > 2 ? x[1] : x[^1])).ToList();
            return (b, f);
        });
        if (seq != _detailSeq || detail != _graphDetail) return; // you've already chosen another commit

        TextBlock Text(string text, double size, string brush, bool wrap = true)
        {
            var t = new TextBlock { Text = text, FontSize = size, TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis };
            t.SetResourceReference(TextBlock.ForegroundProperty, brush);
            return t;
        }
        var panel = new StackPanel { Margin = new Thickness(16, 12, 14, 14) };
        var close = new Button { Content = "✕", Style = (Style)FindResource("GhostButton"), Padding = new Thickness(8, 2, 8, 2), MinHeight = 0, ToolTip = Loc.T("Close") };
        close.Click += (_, _) => detail.Visibility = Visibility.Collapsed;
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(close, Dock.Right);
        head.Children.Add(close);
        var dot = new Ellipse { Width = 10, Height = 10, Fill = GitGraphCell.LaneBrush(r.Color), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        head.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { dot, Text(r.IsMerge ? Loc.T("Merge") : Loc.T("Commit"), 12, "TextFaint", false) } });
        panel.Children.Add(head);

        var subject = Text(body.Length > 0 ? body : c.Subject, 13.5, "Text");
        subject.FontWeight = FontWeights.SemiBold;
        panel.Children.Add(subject);
        var meta = Text($"{c.Author} · {c.When:f}", 12, "TextDim");
        meta.Margin = new Thickness(0, 6, 0, 0);
        panel.Children.Add(meta);
        var hash = Text(c.Hash, 11.5, "TextFaint", false);
        hash.SetResourceReference(TextBlock.FontFamilyProperty, "Mono");
        hash.Cursor = Cursors.Hand;
        hash.ToolTip = Loc.T("Click: copy the hash");
        hash.MouseLeftButtonUp += (_, _) => { try { Clipboard.SetText(c.Hash); GraphStatus(Loc.T("Hash copied.")); } catch { } };
        hash.Margin = new Thickness(0, 4, 0, 0);
        panel.Children.Add(hash);
        if (r.IsMerge)
        {
            var m = Text(Loc.F("Another branch ({0}) was merged into this one ({1}) here. Below, what it brought.", c.Parents[1][..7], c.Parents[0][..7]), 12, "TextDim");
            m.Margin = new Thickness(0, 8, 0, 0);
            panel.Children.Add(m);
        }

        var filesTitle = GitSection(files.Count == 1 ? Loc.T("1 file changed") : Loc.F("{0} files changed", files.Count));
        filesTitle.Margin = new Thickness(0, 14, 0, 4);
        panel.Children.Add(filesTitle);
        foreach (var (code, path, old) in files.Take(300))
        {
            var mark = Text(code, 12, code switch { "A" => "Ok", "D" => "Err", _ => "TextDim" }, false);
            mark.Width = 18;
            mark.FontWeight = FontWeights.Bold;
            mark.ToolTip = code switch { "A" => Loc.T("new"), "D" => Loc.T("deleted"), "R" => Loc.T("moved"), _ => Loc.T("changed") };
            var name = Text(path, 12.5, "Text", false);
            name.ToolTip = code == "R" ? $"{old} → {path}" : path;
            var row = new StackPanel { Orientation = Orientation.Horizontal, Children = { mark, name } };
            var b = new Button
            {
                Content = row, Style = (Style)FindResource("GhostButton"), Padding = new Thickness(6, 3, 6, 3), MinHeight = 0,
                HorizontalContentAlignment = HorizontalAlignment.Left, ToolTip = Loc.T("Click: see what changed in this file"),
            };
            var (fCode, fPath, fOld) = (code, path, old);
            b.Click += async (_, _) =>
            {
                var (before, after) = await Task.Run(() => (
                    fCode == "A" || parent is null ? "" : Git("show", $"{parent}:{fOld}").Output,
                    fCode == "D" ? "" : Git("show", $"{c.Hash}:{fPath}").Output));
                if (before.Contains('\0') || after.Contains('\0')) { GraphStatus(Loc.T("It's a binary file: its change can't be shown as text.")); return; }
                CloseGraph();
                _vm.ShowTextDiff(System.IO.Path.Combine(_gitTop!, fPath.Replace('/', System.IO.Path.DirectorySeparatorChar)), before, after, Loc.F("commit {0}", c.Hash[..7]));
            };
            panel.Children.Add(b);
        }

        var fromHere = new Button { Content = Loc.T("Create a branch from here"), Style = (Style)FindResource("GhostButton"), Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 14, 6, 0) };
        fromHere.Click += async (_, _) => { if (_graphBusy) return; _branchFrom = c.Hash; await FillGitGraphAsync(Loc.F("Type the name of the new branch (it will start from {0}).", c.Hash[..7])); };
        var go = new Button { Content = Loc.T("View the project like this"), Style = (Style)FindResource("GhostButton"), Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 14, 0, 0),
            ToolTip = Loc.T("Puts your files as they were in this commit (no branch). To go back, click a branch.") };
        go.Click += async (_, _) => await SwitchBranchAsync(c.Hash, false, detach: true);
        panel.Children.Add(new WrapPanel { Children = { fromHere, go } });

        detail.Child = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        detail.Visibility = Visibility.Visible;
    }

    // ───────────── Actions ─────────────

    private void GraphStatus(string text, string brush = "TextDim")
    {
        if (_graphStatus is null) return;
        _graphStatus.Text = text;
        _graphStatus.SetResourceReference(TextBlock.ForegroundProperty, brush);
        _graphActions?.Children.Clear();
    }

    /// <summary>What's open in the editor without unsaved changes is reread (another branch, other files).</summary>
    private void ReloadAfterGit()
    {
        _vm.AfterGitChanged();
    }

    /// <summary>«git add» of the conflicted files, if they no longer have markers (otherwise, says which are missing).</summary>
    private async Task MarkResolvedAsync(IReadOnlyList<string> conflicts)
    {
        if (_vm.Documents.Where(d => !d.IsDiff && d.IsDirty).ToList() is { Count: > 0 } dirty)
            foreach (var d in dirty) _vm.TrySave(d);
        var pending = await Task.Run(() => conflicts.Where(f =>
        {
            try
            {
                var full = System.IO.Path.Combine(_gitTop!, f.Replace('/', System.IO.Path.DirectorySeparatorChar));
                return System.IO.File.Exists(full) && System.IO.File.ReadLines(full).Any(l => l.StartsWith("<<<<<<<") || l.StartsWith(">>>>>>>"));
            }
            catch (System.IO.IOException) { return true; }
        }).ToList());
        if (pending.Count > 0)
        {
            GraphStatus(Loc.F("There are still conflict markers in: {0}", string.Join(", ", pending.Select(System.IO.Path.GetFileName))), "Err");
            return;
        }
        await RunGitAsync(Loc.T("Marking as resolved…"), Loc.T("Conflicts resolved."), ["add", "--", .. conflicts]);
    }

    private async Task RunGitAsync(string working, string done, string[] args, bool reloadFiles = false)
    {
        if (_graphBusy) return;
        _graphBusy = true;
        GraphStatus(working);
        try
        {
            var r = await Task.Run(() => Git(args));
            if (reloadFiles) ReloadAfterGit(); // also if it fails: a merge with conflicts has already touched files
            if (r.Exit != 0) { await RefreshGitAsync(); await FillGitGraphAsync(GitError(r), "Err"); return; }
            if (args[0] == "switch") _branchFrom = null;
            await RefreshGitAsync();
            await FillGitGraphAsync(done, "Ok");
        }
        finally { _graphBusy = false; }
    }

    private async Task PushAsync()
    {
        if (_graphBusy) return;
        _graphBusy = true;
        GraphStatus(Loc.T("Pushing…"));
        try
        {
            var r = await Task.Run(PushSmart);
            if (r.Exit != 0)
            {
                var behind = await Task.Run(() => Git("rev-list", "--count", "HEAD..@{u}").Output.Trim());
                GraphStatus(behind is { Length: > 0 } and not "0"
                    ? Loc.T("The server has commits you don't have yet: first “Pull”, then “Push”.")
                    : Loc.F("Couldn't push: {0}", GitError(r)), "Err");
                return;
            }
            await RefreshGitAsync();
            await FillGitGraphAsync(Loc.T("Commits pushed."), "Ok");
        }
        finally { _graphBusy = false; }
    }

    /// <summary>
    /// Switch branch with one click. Whatever you have unsaved is saved first; if your uncommitted changes clash with the
    /// other branch, git won't switch and you're offered to set them aside (stash) to get them back later.
    /// </summary>
    private async Task SwitchBranchAsync(string target, bool remote, bool detach = false, bool confirmed = false)
    {
        if (_graphBusy) return;
        _graphBusy = true;
        try
        {
            foreach (var d in _vm.Documents.Where(d => d is { IsDiff: false, IsDirty: true }).ToList())
                if (!_vm.TrySave(d)) { GraphStatus(Loc.F("Couldn't save {0}; not switching branch.", d.FileName), "Err"); return; }
            // «origin/feature» → «feature»: git creates the local branch tracking the server's (or uses the one you already have).
            var name = remote ? target[(target.IndexOf('/') + 1)..] : target;

            // Commits made «without a branch» would be lost from view when leaving: warn first.
            if (!confirmed)
            {
                var orphans = await Task.Run(() => Git("branch", "--show-current").Output.Trim().Length == 0
                    ? Git("log", "HEAD", "--not", "--branches", "--remotes", "--tags", "--oneline").Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length
                    : 0);
                if (orphans > 0)
                {
                    GraphStatus(Loc.F("You have {0} commit(s) made without a branch: if you leave, they'll be lost from view. Create a branch to keep them.", orphans), "Err");
                    var keep = new Button { Content = Loc.T("Create a branch with them"), Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(6, 0, 0, 0) };
                    if (TryFindResource("AccentButton") is Style accent) keep.Style = accent;
                    keep.Click += async (_, _) =>
                    {
                        _branchFrom = (await Task.Run(() => Git("rev-parse", "HEAD").Output.Trim())) is { Length: >= 7 } h ? h : null;
                        await FillGitGraphAsync(Loc.T("Type the name of the new branch for your commits."));
                    };
                    var anyway = new Button { Content = Loc.T("Leave anyway"), Style = (Style)FindResource("GhostButton"), Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(6, 0, 0, 0) };
                    anyway.Click += async (_, _) => await SwitchBranchAsync(target, remote, detach, confirmed: true);
                    _graphActions!.Children.Add(anyway);
                    _graphActions.Children.Add(keep);
                    return;
                }
            }

            string[] args = detach ? ["switch", "--detach", target] : ["switch", name];
            GraphStatus(detach ? Loc.F("Going to commit {0}…", target[..7]) : Loc.F("Switching to {0}…", name));
            var r = await Task.Run(() => Git(args));
            if (r.Exit != 0 && remote && !detach && (await Task.Run(() => Git("show-ref", "--verify", "--quiet", "refs/heads/" + name))).Exit != 0)
            {
                // Several remotes with that branch: the local one is created tracking this specific one.
                var t = await Task.Run(() => Git("switch", "--track", target));
                if (t.Exit == 0) r = t;
            }
            if (r.Exit != 0)
            {
                // Do your changes really clash with the other branch? (your uncommitted files that differ there)
                var dest = detach || remote ? target : name;
                var clash = await Task.Run(() =>
                {
                    var mine = Git("status", "--porcelain=v1", "-uall").Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                        .Where(l => l.Length > 3).Select(l => Unquote(l[3..].Split(" -> ")[^1].Trim())).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    return Git("diff", "--name-only", "HEAD", dest).Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Where(mine.Contains).ToList();
                });
                ReloadAfterGit();
                if (clash.Count == 0) { GraphStatus(GitError(r), "Err"); return; }
                GraphStatus(Loc.F("You have uncommitted changes in {0} that clash with that branch.", string.Join(", ", clash.Take(3)) + (clash.Count > 3 ? "…" : "")), "Err");
                var stash = new Button { Content = Loc.T("Set them aside and switch"), Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(6, 0, 0, 0),
                    ToolTip = Loc.T("Sets all your uncommitted changes aside (git stash); get them back later from “Changes set aside”") };
                if (TryFindResource("AccentButton") is Style primary) stash.Style = primary;
                var commit = new Button { Content = Loc.T("Commit first"), Style = (Style)FindResource("GhostButton"), Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(6, 0, 0, 0) };
                commit.Click += (_, _) => { CloseGraph(); ShowCommit(); };
                stash.Click += async (_, _) =>
                {
                    if (_graphBusy) return;
                    _graphBusy = true;
                    (int Exit, string Output, string Error) s;
                    try
                    {
                        GraphStatus(Loc.T("Setting your changes aside…"));
                        s = await Task.Run(() =>
                        {
                            var from = Git("branch", "--show-current").Output.Trim();
                            return Git("stash", "push", "-u", "-m", Loc.F("Changes from {0} before going to {1}", from.Length > 0 ? from : "HEAD", name));
                        });
                        ReloadAfterGit();
                    }
                    finally { _graphBusy = false; }
                    if (s.Exit != 0) { GraphStatus(GitError(s), "Err"); return; }
                    await SwitchBranchAsync(target, remote, detach, confirmed: true);
                };
                _graphActions!.Children.Add(commit);
                _graphActions.Children.Add(stash);
                return;
            }
            _branchFrom = null;
            ReloadAfterGit();
            await RefreshGitAsync();
            var done = detach ? Loc.F("You're viewing the project at {0}. To go back, click a branch.", target[..7]) : Loc.F("You're now on {0}.", name);
            if (remote && !detach)
            {
                // You already had a local branch with that name and it isn't the same as the server's.
                var (ahead, behind) = await Task.Run(() =>
                {
                    var n = Git("rev-list", "--left-right", "--count", "HEAD..." + target).Output.Split('\t', ' ', StringSplitOptions.RemoveEmptyEntries);
                    return n.Length == 2 && int.TryParse(n[0], out var a) && int.TryParse(n[1], out var b) ? (a, b) : (0, 0);
                });
                if (ahead + behind > 0)
                    done = Loc.F("You're on your branch {0}, which differs from {1} (↑{2} ↓{3}): use “Pull” or “Push” to sync them.", name, target, ahead, behind);
            }
            await FillGitGraphAsync(done, "Ok");
        }
        finally { _graphBusy = false; }
    }

    /// <summary>
    /// Pull only if it's a fast-forward. If your branch and the server's have different commits, ask
    /// how to combine them instead of leaving a half-done merge without warning.
    /// </summary>
    private async Task PullAsync(string[]? mode = null)
    {
        if (_graphBusy) return;
        _graphBusy = true;
        try
        {
            if (!_vm.TrySaveAll()) { GraphStatus(Loc.T("No changes were pulled. There are unsaved files."), "Err"); return; }
            GraphStatus(Loc.T("Pulling changes…"));
            var r = await Task.Run(() => Git(["pull", .. mode ?? ["--ff-only"]]));
            ReloadAfterGit();
            await RefreshGitAsync();
            if (r.Exit == 0) { await FillGitGraphAsync(Loc.T("Branch up to date."), "Ok"); return; }

            var (op, conflicts) = await Task.Run(GitOperation);
            if (op is not null || conflicts.Count > 0) { await FillGitGraphAsync(GitError(r), "Err"); return; }
            var diverged = await Task.Run(() => Git("rev-list", "--left-right", "--count", "HEAD...@{u}").Output
                .Split('\t', ' ', StringSplitOptions.RemoveEmptyEntries) is [var a, var b] && a != "0" && b != "0");
            if (mode is null && diverged)
            {
                GraphStatus(Loc.T("Your branch and the server's have different commits. How should I combine them?"), "Err");
                var merge = new Button { Content = Loc.T("Combine them (merge)"), Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(6, 0, 0, 0),
                    ToolTip = Loc.T("Creates a commit that joins both (git pull --no-rebase)") };
                if (TryFindResource("AccentButton") is Style accent) merge.Style = accent;
                merge.Click += async (_, _) => await PullAsync(["--no-rebase", "--no-edit"]);
                var rebase = new Button { Content = Loc.T("Put mine on top (rebase)"), Style = (Style)FindResource("GhostButton"), Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(6, 0, 0, 0),
                    ToolTip = Loc.T("Reapplies your commits after the server's (git pull --rebase)") };
                rebase.Click += async (_, _) => await PullAsync(["--rebase"]);
                _graphActions!.Children.Add(rebase);
                _graphActions.Children.Add(merge);
                return;
            }
            GraphStatus(GitError(r), "Err");
        }
        finally { _graphBusy = false; }
    }

    /// <summary>Restores stashed changes; if they clash, they also stay in the list so they aren't lost.</summary>
    private async Task RestoreStashAsync(string sha)
    {
        if (_graphBusy) return;
        _graphBusy = true;
        try
        {
            GraphStatus(Loc.T("Restoring the changes…"));
            var r = await Task.Run(() =>
            {
                var a = Git("stash", "apply", sha);
                if (a.Exit != 0) return a;
                var refName = Git("stash", "list", "--format=%gd %H").Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(l => l.Split(' ')).FirstOrDefault(f => f.Length == 2 && f[1] == sha)?[0];
                if (refName is not null) Git("stash", "drop", refName);
                return a;
            });
            ReloadAfterGit();
            await RefreshGitAsync();
            await FillGitGraphAsync(r.Exit == 0 ? Loc.T("Changes restored.") : Loc.F("Couldn't fully restore them (they stay in the list too): {0}", GitError(r)), r.Exit == 0 ? "Ok" : "Err");
        }
        finally { _graphBusy = false; }
    }

    private async Task MergeBranchAsync(string branch, string into)
    {
        foreach (var d in _vm.Documents.Where(d => d is { IsDiff: false, IsDirty: true }).ToList())
            if (!_vm.TrySave(d)) { GraphStatus(Loc.F("Couldn't save {0}.", d.FileName), "Err"); return; }
        await RunGitAsync(Loc.F("Merging {0} into {1}…", branch, into), Loc.F("{0} merged into {1}.", branch, into), ["merge", "--no-edit", branch], reloadFiles: true);
    }

    private async Task DeleteBranchAsync(string name, bool force)
    {
        if (_graphBusy) return;
        _graphBusy = true; // so it doesn't overlap with a branch switch or a merge (or two deletions in a row)
        try { await DeleteBranchCoreAsync(name, force); }
        finally { _graphBusy = false; }
    }

    private async Task DeleteBranchCoreAsync(string name, bool force)
    {
        var r = await Task.Run(() => Git("branch", force ? "-D" : "-d", name));
        if (r.Exit == 0) { await FillGitGraphAsync(Loc.F("Branch {0} deleted.", name), "Ok"); return; }
        // -d refuses if it has commits not on another branch: deleting it would lose them from view.
        var unmerged = await Task.Run(() => Git("log", name, "--not", "--branches", "--remotes", "--tags", "--exclude=" + name, "--oneline")
            .Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        if (force || unmerged == 0) { GraphStatus(GitError(r), "Err"); return; }
        GraphStatus(Loc.F("{0} has {1} commit(s) that aren't in any other branch: if you delete it, they'll be lost.", name, unmerged), "Err");
        var anyway = new Button { Content = Loc.T("Delete anyway"), Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(6, 0, 0, 0) };
        anyway.Style = TryFindResource("DangerGhostButton") as Style ?? (Style)FindResource("GhostButton");
        anyway.Click += async (_, _) => await DeleteBranchAsync(name, force: true);
        _graphActions!.Children.Add(anyway);
    }

    private void ConfirmDeleteRemote(string remoteBranch)
    {
        var slash = remoteBranch.IndexOf('/');
        if (slash < 0) return;
        var (remote, name) = (remoteBranch[..slash], remoteBranch[(slash + 1)..]);
        GraphStatus(Loc.F("Delete {0} from the server? It disappears for everyone using the repository.", remoteBranch), "Err");
        var yes = new Button { Content = Loc.T("Delete from the server"), Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(6, 0, 0, 0) };
        yes.Style = TryFindResource("DangerGhostButton") as Style ?? (Style)FindResource("GhostButton");
        yes.Click += async (_, _) => await RunGitAsync(Loc.F("Deleting {0} from the server…", remoteBranch), Loc.F("{0} deleted from the server.", remoteBranch), ["push", remote, "--delete", name]);
        var no = new Button { Content = Loc.T("Cancel"), Style = (Style)FindResource("GhostButton"), Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(6, 0, 0, 0) };
        no.Click += (_, _) => GraphStatus("");
        _graphActions!.Children.Add(no);
        _graphActions.Children.Add(yes);
    }

    /// <summary>Asks for a name in the bottom bar (renaming a branch…).</summary>
    private void AskName(string prompt, string initial, string ok, Func<string, Task> act)
    {
        GraphStatus(prompt);
        var box = new TextBox { Text = initial, Width = 220, Padding = new Thickness(6, 3, 6, 3), FontSize = 12.5, VerticalContentAlignment = VerticalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetName(box, Loc.T("New name"));
        var go = new Button { Content = ok, Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(6, 0, 0, 0) };
        if (TryFindResource("AccentButton") is Style accent) go.Style = accent;
        async Task Do()
        {
            var n = box.Text.Trim().Replace(' ', '-');
            if (n.Length == 0 || n == initial) { box.Focus(); return; }
            await act(n);
        }
        go.Click += async (_, _) => await Do();
        box.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; await Do(); } else if (e.Key == Key.Escape) { e.Handled = true; GraphStatus(""); } };
        _graphActions!.Children.Add(box);
        _graphActions.Children.Add(go);
        Dispatcher.BeginInvoke(() => { box.Focus(); box.SelectAll(); }, DispatcherPriority.Input);
    }

    /// <summary>«Uncommitted changes» details: each file with its change relative to the last commit, and commit.</summary>
    private void ShowWorktreeDetail(Border detail, GitGraphData data)
    {
        ++_detailSeq;
        var panel = new StackPanel { Margin = new Thickness(16, 12, 14, 14) };
        var close = new Button { Content = "✕", Style = (Style)FindResource("GhostButton"), Padding = new Thickness(8, 2, 8, 2), MinHeight = 0, ToolTip = Loc.T("Close") };
        close.Click += (_, _) => detail.Visibility = Visibility.Collapsed;
        var title = new TextBlock { Text = Loc.T("Uncommitted changes"), FontSize = 13.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        title.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        DockPanel.SetDock(close, Dock.Right);
        head.Children.Add(close);
        head.Children.Add(title);
        panel.Children.Add(head);
        var note = new TextBlock { Text = Loc.T("What you've changed since the last commit. Click a file to see what changed."), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        note.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
        panel.Children.Add(note);
        foreach (var (code, path, old) in data.Uncommitted.OrderBy(u => u.Path, StringComparer.OrdinalIgnoreCase).Take(300))
        {
            var mark = new TextBlock { Text = code == "U" ? "!" : code, Width = 18, FontWeight = FontWeights.Bold, FontSize = 12 };
            mark.SetResourceReference(TextBlock.ForegroundProperty, code switch { "A" => "Ok", "D" or "U" => "Err", _ => "TextDim" });
            mark.ToolTip = code switch { "A" => Loc.T("new"), "D" => Loc.T("deleted"), "R" => Loc.T("moved"), "U" => Loc.T("with conflicts"), _ => Loc.T("changed") };
            var name = new TextBlock { Text = path, FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = old is null ? path : $"{old} → {path}" };
            name.SetResourceReference(TextBlock.ForegroundProperty, "Text");
            var b = new Button
            {
                Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { mark, name } }, Style = (Style)FindResource("GhostButton"),
                Padding = new Thickness(6, 3, 6, 3), MinHeight = 0, HorizontalContentAlignment = HorizontalAlignment.Left,
            };
            var (fCode, fPath, fOld) = (code, path, old ?? path);
            b.Click += async (_, _) =>
            {
                var full = System.IO.Path.Combine(_gitTop!, fPath.Replace('/', System.IO.Path.DirectorySeparatorChar));
                var (before, after) = await Task.Run(() => (
                    fCode == "A" ? "" : Git("show", $"HEAD:{fOld}").Output,
                    File.Exists(full) ? Checkpoint.Decode(File.ReadAllBytes(full)) : ""));
                if (before.Contains('\0') || after.Contains('\0')) { GraphStatus(Loc.T("It's a binary file: its change can't be shown as text.")); return; }
                CloseGraph();
                _vm.ShowTextDiff(full, before, after, Loc.T("uncommitted"));
            };
            panel.Children.Add(b);
        }
        var commit = new Button { Content = Loc.T("Commit…"), Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(0, 14, 0, 0), HorizontalAlignment = HorizontalAlignment.Left };
        if (TryFindResource("AccentButton") is Style accent) commit.Style = accent;
        commit.Click += (_, _) => { CloseGraph(); ShowCommit(); };
        panel.Children.Add(commit);
        detail.Child = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        detail.Visibility = Visibility.Visible;
    }

    /// <summary>A half-done merge, rebase…: which files have conflicts and how to continue or undo it.</summary>
    private void ShowOperation(GitGraphData data, string? keepStatus)
    {
        if (_graphStatus is null || _graphActions is null) return;
        var what = data.Operation switch
        {
            "merge" => Loc.T("a merge"), "rebase" => Loc.T("a rebase"), "cherry-pick" => Loc.T("a cherry-pick"), "revert" => Loc.T("a revert"),
            _ => null,
        };
        bool continues = data.Operation is "rebase" or "cherry-pick" or "revert";
        var text = data.Conflicts.Count > 0
            ? (continues
                ? Loc.F("There are conflicts in {0} file(s): open them, choose what stays between the <<<<<<< and >>>>>>> markers, save, press \"Mark as resolved\" and then \"Continue\".", data.Conflicts.Count)
                : Loc.F("There are conflicts in {0} file(s): open them, choose what stays between the <<<<<<< and >>>>>>> markers, save, press \"Mark as resolved\" and commit.", data.Conflicts.Count))
            : continues ? Loc.T("Conflicts resolved: press \"Continue\" to go on.") : Loc.T("Conflicts resolved: commit to finish.");
        if (what is not null) text = Loc.F("You're in the middle of {0}.", what) + " " + text;
        _graphStatus.Text = (keepStatus is { Length: > 0 } ? keepStatus + "  ·  " : "") + text;
        _graphStatus.SetResourceReference(TextBlock.ForegroundProperty, "Err");
        _graphActions.Children.Clear();

        Button Make(string content, string? tip, bool accent, Action click)
        {
            var b = new Button { Content = content, Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(6, 0, 0, 0), ToolTip = tip };
            b.Style = accent && TryFindResource("AccentButton") is Style a ? a : (Style)FindResource("GhostButton");
            b.Click += (_, _) => click();
            return b;
        }
        if (data.Conflicts.Count > 0)
            _graphActions.Children.Add(Make(Loc.T("Open the conflicted files"), string.Join("\n", data.Conflicts), true, () =>
            {
                CloseGraph();
                foreach (var f in data.Conflicts.Take(10)) OpenFileAt(System.IO.Path.Combine(_gitTop!, f.Replace('/', System.IO.Path.DirectorySeparatorChar)), 1);
            }));
        // Saving a file doesn't tell git it's resolved («git add» is needed): without this you could never continue.
        if (data.Conflicts.Count > 0)
            _graphActions.Children.Add(Make(Loc.T("Mark as resolved"), Loc.T("When there are no <<<<<<< markers left in those files"), false, () => _ = MarkResolvedAsync(data.Conflicts)));
        else if (data.Operation is "rebase" or "cherry-pick" or "revert")
            _graphActions.Children.Add(Make(Loc.T("Continue"), null, true, () =>
                _ = RunGitAsync(Loc.T("Continuing…"), Loc.T("Done."), ["-c", "core.editor=true", data.Operation!, "--continue"], reloadFiles: true)));
        else if (data.Operation is "merge")
            _graphActions.Children.Add(Make(Loc.T("Finish the merge (commit)"), null, true, () => { CloseGraph(); ShowCommit(); }));
        if (data.Operation is not null)
            _graphActions.Children.Add(Make(Loc.F("Undo {0}", what!), Loc.T("Goes back to how everything was before starting"), false, () =>
            {
                // What you've already resolved of the conflicts is lost: ask first.
                if (!Views.BooDialog.Confirm(this, Loc.F("Undo {0}?", what!),
                        Loc.T("Everything goes back to how it was before starting. Whatever conflicts you already resolved are lost."),
                        Loc.T("Undo"), Loc.T("Cancel"), danger: true)) return;
                _ = RunGitAsync(Loc.T("Undoing…"), Loc.T("Undone: everything is as before."), [data.Operation!, "--abort"], reloadFiles: true);
            }));
    }

#if DEBUG
    internal void DevGitGraph() => Dispatcher.BeginInvoke(ShowGitGraph); // without waiting: if the «Create repository?» dialog shows, it doesn't block the commands
    internal string DevGitConsole(string where)
    {
        MoveGitConsole(where switch { "down" => GitConsolePlace.Bottom, "side" => GitConsolePlace.Pane, "close" => GitConsolePlace.None, _ => GitConsolePlace.Map });
        if (where == "close") CloseGitConsole();
        return GitConsoleWhere.ToString();
    }
    internal void DevCloseGraph() => CloseGraph();
    internal async Task<string> DevGitCmd(string text) { await RunGitCommandAsync(text); return _gitCmdLog.LastOrDefault() is { } l ? $"{l.Command} [{l.Exit}] {l.Output.Replace("\n", " / ")[..Math.Min(200, l.Output.Length)]}" : "-"; }
    internal void DevGitAction(string text)
    {
        IEnumerable<DependencyObject> All(DependencyObject o)
        {
            yield return o;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(o); i++) foreach (var c in All(VisualTreeHelper.GetChild(o, i))) yield return c;
        }
        var b = _graphHost is null ? null : All(_graphHost).OfType<Button>().FirstOrDefault(x => (x.Content as string) == text);
        b?.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
    }
    internal async Task<string> DevGitOp(string arg)
    {
        var p = arg.Split(' ');
        switch (p[0])
        {
            case "merge": await MergeBranchAsync(p[1], _graphCurrent ?? "?"); break;
            case "delete": await DeleteBranchAsync(p[1], false); break;
            case "rename": await RunGitAsync("…", "ok", ["branch", "-m", p[1], p[2]]); break;
        }
        return _graphStatus?.Text ?? "";
    }
    internal async Task DevGitSearch(string text)
    {
        IEnumerable<DependencyObject> All(DependencyObject o)
        {
            yield return o;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(o); i++) foreach (var c in All(VisualTreeHelper.GetChild(o, i))) yield return c;
        }
        var box = _graphHost is null ? null : All(_graphHost).OfType<TextBox>().FirstOrDefault(t => t.Width is double.NaN && t.Parent is Grid);
        if (box is not null) box.Text = text;
        await Task.Delay(1500);
    }
    internal void DevGitSelect(int index)
    {
        var list = _graphHost is null ? null : FindList(_graphHost);
        static ListBox? FindList(DependencyObject o)
        {
            if (o is ListBox l) return l;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(o); i++) if (FindList(VisualTreeHelper.GetChild(o, i)) is { } f) return f;
            return null;
        }
        if (list is not null) list.SelectedIndex = index;
    }
    internal async Task<string> DevGitSwitch(string branch)
    {
        await SwitchBranchAsync(branch, branch.StartsWith("origin/"));
        return _graphStatus?.Text ?? "";
    }
    internal IEnumerable<string> DevGitLayout()
    {
        var rows = LayoutGraph(LoadGitGraph().Commits);
        foreach (var r in rows)
            yield return $"{new string(' ', r.Lane * 2)}* {r.Commit.Hash[..7]} {r.Commit.Subject} [{r.Commit.Refs}] " +
                         string.Join(" ", r.Segs.Select(s => $"{s.Kind}{s.From}>{s.To}"));
    }
#endif
}

/// <summary>A history row's lines: lanes passing through, the ones reaching the commit and the ones leaving towards its parents.</summary>
internal sealed class GitGraphCell(WorkspaceWindow.GraphRow row, bool head) : FrameworkElement
{
    internal const double LaneW = 15, Pad = 10;

    private static readonly Brush[] Palette = new[]
    {
        "#3B8EEA", "#E0559A", "#3FA66B", "#E08A2E", "#9B6BDB", "#2BA3A3", "#D9534F", "#B59A1F",
    }.Select(h => { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(h)); b.Freeze(); return (Brush)b; }).ToArray();

    private static readonly Pen[] Pens = Palette.Select(b => { var p = new Pen(b, 2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }; p.Freeze(); return p; }).ToArray();

    internal static Brush LaneBrush(int color) => Palette[color % Palette.Length];

    private static double X(int lane) => Pad + lane * LaneW;

    protected override void OnRender(DrawingContext dc)
    {
        double h = ActualHeight, m = h / 2;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        foreach (var s in row.Segs)
        {
            var pen = Pens[s.Color % Pens.Length];
            switch (s.Kind)
            {
                case WorkspaceWindow.SegKind.Through: dc.DrawLine(pen, new Point(X(s.From), 0), new Point(X(s.From), h)); break;
                case WorkspaceWindow.SegKind.In: Curve(dc, pen, new Point(X(s.From), 0), new Point(X(s.To), m)); break;
                case WorkspaceWindow.SegKind.Out: Curve(dc, pen, new Point(X(s.From), m), new Point(X(s.To), h)); break;
            }
        }

        var center = new Point(X(row.Lane), m);
        var fill = LaneBrush(row.Color);
        if (row.Commit.Hash == WorkspaceWindow.WorktreeHash)
        {
            // Uncommitted changes: a dashed circle (it isn't a commit yet).
            var dash = new Pen(fill, 1.8) { DashStyle = new DashStyle([1.5, 1.5], 0) };
            dc.DrawEllipse(TryFindResource("Panel") as Brush ?? Brushes.Black, dash, center, 5, 5);
            return;
        }
        if (head && TryFindResource("Accent") is Brush accent)
            dc.DrawEllipse(null, new Pen(accent, 2), center, 7.5, 7.5);
        if (row.IsMerge)
        {
            // Merge: a hollow circle, to tell where branches join.
            var bg = TryFindResource("Panel") as Brush ?? Brushes.Black;
            dc.DrawEllipse(bg, Pens[row.Color % Pens.Length], center, 4.5, 4.5);
        }
        else dc.DrawEllipse(fill, null, center, 4.5, 4.5);
    }

    private static void Curve(DrawingContext dc, Pen pen, Point a, Point b)
    {
        if (Math.Abs(a.X - b.X) < 0.5) { dc.DrawLine(pen, a, b); return; }
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            double my = (a.Y + b.Y) / 2;
            c.BeginFigure(a, false, false);
            c.BezierTo(new Point(a.X, my), new Point(b.X, my), b, true, true);
        }
        g.Freeze();
        dc.DrawGeometry(null, pen, g);
    }
}
