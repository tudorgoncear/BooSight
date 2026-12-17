using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Boo.Workspace.Lsp;

namespace Boo.Workspace;

/// <summary>
/// «Errors»: one more tab in the bottom panel (next to the terminals), with the errors and warnings of the open files
/// grouped by file. It appears by itself as soon as there's any (without opening the panel or taking your terminal away); the status bar's «✗ 2»
/// and Ctrl+Shift+M open it. Click one: to the file, at that line.
/// </summary>
public partial class WorkspaceWindow
{
    private TerminalSession? _problemsTab;
    private StackPanel? _problemsList;
    private bool _problemsClosedByUser;

    private bool ProblemsTabOpen => _problemsTab is not null && _terminals.Contains(_problemsTab);

    private void EnsureProblemsTab()
    {
        if (ProblemsTabOpen) return;
        _problemsList = new StackPanel { Margin = new Thickness(14, 8, 14, 12) };
        var scroll = new ScrollViewer { Content = _problemsList, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Visibility = Visibility.Collapsed };
        _problemsTab = new TerminalSession(Loc.T("Errors"), Loc.T("Errors and warnings in the open files"), scroll, isReadOnly: true);
        _terminals.Add(_problemsTab);
        TerminalHost.Children.Add(scroll);
        TerminalTabs.ItemsSource ??= _terminals;
    }

    /// <summary>Repaints the list (and the tab's number) with what the language servers say now.</summary>
    private void RefreshProblemsTab()
    {
        var all = _vm.Lsp.AllDiagnostics
            .SelectMany(kv => kv.Value.Where(d => d.Severity <= 2).Select(d => (Path: kv.Key, D: d)))
            .ToList();
        if (!ProblemsTabOpen)
        {
            // It appears by itself the first time there's something (unless you closed it).
            if (all.Count == 0 || _problemsClosedByUser) return;
            EnsureProblemsTab();
        }
        if (_problemsList is null || _problemsTab is null) return;

        int errors = all.Count(x => x.D.Severity <= 1), warnings = all.Count - errors;
        _problemsTab.Title = all.Count == 0 ? Loc.T("Errors") : Loc.F("Errors · {0}", all.Count);
        _problemsList.Children.Clear();

        var warnBrush = new SolidColorBrush(TryFindResource("SynMeta") is Color c ? c : Color.FromRgb(0xE5, 0xA2, 0x4A));
        _problemsList.Children.Add(ProblemsHeader(errors, warnings, warnBrush));

        if (all.Count == 0) return;

        // With errors and warnings at once: see only one kind.
        if (errors > 0 && warnings > 0)
        {
            var chips = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
            chips.Children.Add(FilterChip(Loc.F("All ({0})", all.Count), 0));
            chips.Children.Add(FilterChip(Loc.F("Errors ({0})", errors), 1));
            chips.Children.Add(FilterChip(Loc.F("Warnings ({0})", warnings), 2));
            _problemsList.Children.Add(chips);
        }
        else _problemsFilter = 0;
        var shown = all.Where(x => _problemsFilter switch { 1 => x.D.Severity <= 1, 2 => x.D.Severity == 2, _ => true }).ToList();

        foreach (var file in shown.GroupBy(x => x.Path, StringComparer.OrdinalIgnoreCase)
                     .OrderBy(g => g.Min(x => x.D.Severity)).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase).Take(100))
        {
            // The file: its name, the folder (faint) and how many it has.
            var name = new TextBlock { Text = System.IO.Path.GetFileName(file.Key), FontWeight = FontWeights.Bold, FontSize = 13 };
            name.SetResourceReference(TextBlock.ForegroundProperty, "Text");
            var folder = new TextBlock { Text = System.IO.Path.GetDirectoryName(Rel(file.Key)) ?? "", FontSize = 12, Margin = new Thickness(8, 1, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
            folder.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
            bool fileHasErrors = file.Any(x => x.D.Severity <= 1);
            var countText = new TextBlock { Text = file.Count().ToString(), FontSize = 11.5, FontWeight = FontWeights.Bold };
            if (fileHasErrors) countText.SetResourceReference(TextBlock.ForegroundProperty, "Err"); else countText.Foreground = warnBrush;
            var count = new Border { Child = countText, CornerRadius = new CornerRadius(8), Padding = new Thickness(7, 0, 7, 1), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            count.SetResourceReference(Border.BackgroundProperty, fileHasErrors ? "ErrSoft" : "Panel3");
            var head = new DockPanel { Margin = new Thickness(2, 14, 0, 4) };
            DockPanel.SetDock(count, Dock.Right);
            head.Children.Add(name);
            head.Children.Add(count);
            head.Children.Add(folder);
            DockPanel.SetDock(name, Dock.Left);
            _problemsList.Children.Add(head);

            var lines = LinesOf(file.Key);
            foreach (var (path, d) in file.OrderBy(x => x.D.Severity).ThenBy(x => x.D.Range.StartLine).Take(200))
                _problemsList.Children.Add(ProblemRow(path, d, d.Severity <= 1 ? TryFindResource("Err") as Brush : warnBrush, lines));
        }
    }

    private int _problemsFilter; // 0 all · 1 errors · 2 warnings
    private string? _checkTarget;
    private DateTime? _checkAt;
    private bool _checkFailed;

    /// <summary>
    /// Above the list: how things are (no errors, how many there are or building), where they come from (the last build and
    /// when, or the language servers), the button to build now and whether it builds by itself on save.
    /// </summary>
    private Border ProblemsHeader(int errors, int warnings, Brush warnBrush)
    {
        var title = new TextBlock { FontSize = 14.5, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap };
        if (_checkingProject)
        {
            title.Text = _checkTarget is { } t ? Loc.F("Building {0}…", System.IO.Path.GetFileNameWithoutExtension(t)) : Loc.T("Building…");
            title.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
        }
        else if (errors + warnings == 0)
        {
            title.Text = "✓  " + Loc.T("No errors");
            title.SetResourceReference(TextBlock.ForegroundProperty, "Ok");
        }
        else
        {
            if (errors > 0)
            {
                var r = new System.Windows.Documents.Run("✗  " + (errors == 1 ? Loc.T("1 error") : Loc.F("{0} errors", errors)));
                r.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Err");
                title.Inlines.Add(r);
            }
            if (errors > 0 && warnings > 0)
            {
                var sep = new System.Windows.Documents.Run("   ·   ");
                sep.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "TextFaint");
                title.Inlines.Add(sep);
            }
            if (warnings > 0) title.Inlines.Add(new System.Windows.Documents.Run((errors == 0 ? "⚠  " : "") + (warnings == 1 ? Loc.T("1 warning") : Loc.F("{0} warnings", warnings))) { Foreground = warnBrush });
        }

        var sub = new TextBlock { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) };
        sub.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
        if (_checkingProject)
            sub.Text = Loc.T("The compiler is checking the whole project. You can keep working.");
        else if (_checkDetail.Length > 0 && _checkFailed)
        {
            sub.Text = _checkDetail;
            sub.SetResourceReference(TextBlock.ForegroundProperty, "Err");
        }
        else if (_checkDetail.Length > 0) sub.Text = _checkDetail;
        else if (_checkAt is { } at && _checkTarget is { } target)
            sub.Text = Loc.F("Built {0} at {1:HH:mm}", System.IO.Path.GetFileName(target), at)
                + (_vm.Settings.Current.CheckOnSave ? " · " + Loc.T("rebuilds on save") : "");
        else
            sub.Text = Loc.T("What the language servers see in open files. Build to see the whole project's (including .razor files).");

        var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { title, sub } };
        if (_checkingProject)
            left.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 3, Margin = new Thickness(0, 8, 0, 0), MaxWidth = 260, HorizontalAlignment = HorizontalAlignment.Left });

        var run = new Button
        {
            Content = _checkingProject ? Loc.T("Building…") : Loc.T("Build and check"), IsEnabled = !_checkingProject,
            Padding = new Thickness(14, 5, 14, 6), MinHeight = 0, FontSize = 13, Cursor = Cursors.Hand,
            ToolTip = Loc.T("Builds the active file's .NET project (or checks C/C++ with GCC) using the saved files, and lists its errors and warnings."),
        };
        run.Click += CheckProject_Click;
        var onSave = new CheckBox
        {
            Content = Loc.T("On save"), IsChecked = _vm.Settings.Current.CheckOnSave, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 14, 0), FontSize = 12.5, Cursor = Cursors.Hand,
            ToolTip = Loc.T("Build automatically when saving a .razor, .cs or .cshtml (and when the AI changes them)"),
        };
        onSave.SetResourceReference(Control.ForegroundProperty, "TextDim");
        onSave.Click += (_, _) => { SaveSettings(x => x.CheckOnSave = onSave.IsChecked == true); RefreshProblemsTab(); };
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 0), Children = { onSave, run } };

        var grid = new DockPanel();
        DockPanel.SetDock(right, Dock.Right);
        grid.Children.Add(right);
        grid.Children.Add(left);
        var card = new Border { Child = grid, CornerRadius = new CornerRadius(12), Padding = new Thickness(14, 11, 12, 11), BorderThickness = new Thickness(1) };
        card.SetResourceReference(Border.BackgroundProperty, "Panel2");
        card.SetResourceReference(Border.BorderBrushProperty, errors > 0 && !_checkingProject ? "ErrSoft" : "Line");
        return card;
    }

    private Button FilterChip(string text, int filter)
    {
        bool on = _problemsFilter == filter;
        var b = new Button
        {
            Content = text, Style = (Style)FindResource("GhostButton"), Padding = new Thickness(12, 3, 12, 4), MinHeight = 0, FontSize = 12.5,
            Margin = new Thickness(0, 0, 6, 0), Cursor = Cursors.Hand, FontWeight = on ? FontWeights.Bold : FontWeights.Normal,
        };
        if (on) { b.SetResourceReference(Control.BackgroundProperty, "Panel3"); b.SetResourceReference(Control.ForegroundProperty, "Text"); }
        else b.SetResourceReference(Control.ForegroundProperty, "TextDim");
        b.Click += (_, _) => { _problemsFilter = filter; RefreshProblemsTab(); };
        System.Windows.Automation.AutomationProperties.SetName(b, on ? Loc.F("{0}, selected", text) : text);
        return b;
    }

    /// <summary>The file's lines: what you have in the editor (even if unsaved) or, if it isn't open, what's on disk.</summary>
    private string[]? LinesOf(string path)
    {
        try
        {
            if (_vm.Documents.FirstOrDefault(x => !x.IsDiff && string.Equals(x.FullPath, path, StringComparison.OrdinalIgnoreCase))?.Document is { } doc)
                return doc.Text.Split('\n');
            return System.IO.File.Exists(path) && new System.IO.FileInfo(path).Length < 4_000_000 ? System.IO.File.ReadAllLines(path) : null;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// An error: the whole message, the code line with the piece marked, where it is (line and column), which
    /// check it comes from and its code; and «Fix with the AI» (writes it in the chat) and «Copy».
    /// </summary>
    private Button ProblemRow(string path, LspDiagnostic d, Brush? brush, string[]? lines)
    {
        var icon = new TextBlock { Text = d.Severity <= 1 ? "✗" : "⚠", Width = 22, FontWeight = FontWeights.Bold, FontSize = 13, Foreground = brush, VerticalAlignment = VerticalAlignment.Top };
        var where = new TextBlock
        {
            Text = Loc.F("line {0}, col. {1}", d.Range.StartLine + 1, d.Range.StartChar + 1),
            FontSize = 11.5, FontWeight = FontWeights.Normal, Margin = new Thickness(12, 2, 0, 0), VerticalAlignment = VerticalAlignment.Top,
        };
        where.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
        var message = new TextBlock { Text = d.Message.Trim(), FontSize = 13, FontWeight = FontWeights.Normal, TextWrapping = TextWrapping.Wrap };
        message.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        var top = new DockPanel();
        DockPanel.SetDock(where, Dock.Right);
        top.Children.Add(where);
        top.Children.Add(message);
        var body = new StackPanel { Children = { top } };

        // The code line, with what's wrong underlined in the error's colour.
        if (lines is not null && d.Range.StartLine >= 0 && d.Range.StartLine < lines.Length)
        {
            var raw = lines[d.Range.StartLine].TrimEnd('\r').Replace("\t", "    ");
            int indent = raw.Length - raw.TrimStart().Length;
            var text = raw.TrimStart();
            int from = Math.Clamp(d.Range.StartChar - indent, 0, text.Length);
            int to = d.Range.EndLine == d.Range.StartLine ? Math.Clamp(d.Range.EndChar - indent, from, text.Length) : text.Length;
            if (to == from) to = Math.Min(text.Length, from + 1);
            if (text.Length > 180) { text = text[..180] + "…"; from = Math.Min(from, 180); to = Math.Min(to, 180); }
            var code = new TextBlock { FontSize = 12, Margin = new Thickness(0, 5, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
            code.SetResourceReference(TextBlock.FontFamilyProperty, "Mono");
            var num = new System.Windows.Documents.Run($"{d.Range.StartLine + 1,4} │ ");
            num.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "TextFaint");
            var before = new System.Windows.Documents.Run(text[..from]);
            before.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "TextDim");
            var bad = new System.Windows.Documents.Run(text[from..to]) { Foreground = brush, FontWeight = FontWeights.Bold, TextDecorations = TextDecorations.Underline };
            var after = new System.Windows.Documents.Run(text[to..]);
            after.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "TextDim");
            code.Inlines.Add(num);
            code.Inlines.Add(before);
            code.Inlines.Add(bad);
            code.Inlines.Add(after);
            var well = new Border { Child = code, CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 3, 8, 5), Margin = new Thickness(0, 6, 0, 0) };
            well.SetResourceReference(Border.BackgroundProperty, "CodeBg");
            body.Children.Add(well);
        }

        // Where it comes from (json, C#, eslint…) and its code, and the two actions.
        var origin = string.Join(" · ", new[] { d.Source, d.Code is { Length: > 0 } c ? Loc.F("code {0}", c) : null }.Where(x => !string.IsNullOrEmpty(x)));
        var meta = new TextBlock { Text = origin, FontSize = 11.5, FontWeight = FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center };
        meta.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
        Button Action(string text, string tip, Action run)
        {
            var b = new Button { Content = text, Style = (Style)FindResource("GhostButton"), Padding = new Thickness(8, 1, 8, 2), MinHeight = 0, FontSize = 12, Margin = new Thickness(6, 0, 0, 0), ToolTip = tip };
            b.Click += (_, e) => { e.Handled = true; run(); };
            return b;
        }
        var rel = Rel(path);
        var fix = Action(Loc.T("Fix with AI"), Loc.T("Writes it in the chat for you to send (or change first)"), () =>
        {
            _vm.Input = Loc.F("Fix this error in {0} (line {1}): {2}", rel, d.Range.StartLine + 1, d.Message.Trim());
            ChatInput.Focus();
            ChatInput.CaretIndex = ChatInput.Text.Length;
        });
        var copy = Action(Loc.T("Copy"), Loc.T("Copies the error with its file and line"), () =>
        {
            try { System.Windows.Clipboard.SetText($"{rel}:{d.Range.StartLine + 1}:{d.Range.StartChar + 1}: {d.Message.Trim()}"); } catch { }
        });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Children = { fix, copy } };
        var foot = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        DockPanel.SetDock(actions, Dock.Right);
        foot.Children.Add(actions);
        foot.Children.Add(meta);
        body.Children.Add(foot);

        var row = new DockPanel();
        DockPanel.SetDock(icon, Dock.Left);
        row.Children.Add(icon);
        row.Children.Add(body);

        var button = new Button
        {
            Content = row, Cursor = Cursors.Hand, HorizontalContentAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 0, 4),
            Template = ProblemRowTemplate.Value, ToolTip = Loc.T("Click: go to this line"), FontWeight = FontWeights.Normal, MinHeight = 0,
        };
        System.Windows.Automation.AutomationProperties.SetName(button, Loc.F("{0}: {1}, {2} line {3}", d.Severity <= 1 ? Loc.T("Error") : Loc.T("Warning"), d.Message.Trim(), System.IO.Path.GetFileName(path), d.Range.StartLine + 1));
        button.Click += (_, _) => Navigate(path, d.Range);
        return button;
    }

    private static readonly Lazy<ControlTemplate> ProblemRowTemplate = new(() => (ControlTemplate)System.Windows.Markup.XamlReader.Parse(
        """
        <ControlTemplate TargetType="Button" xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
          <Border x:Name="b" Background="Transparent" CornerRadius="10" Padding="10,8,12,8"
                  xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"><ContentPresenter/></Border>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="b" Property="Background" Value="{DynamicResource HoverWash}"/></Trigger>
            <Trigger Property="IsKeyboardFocused" Value="True"><Setter TargetName="b" Property="Background" Value="{DynamicResource HoverWash}"/></Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
        """));

    private bool _checkingProject;
    private string _checkDetail = "";

    private async void CheckProject_Click(object sender, RoutedEventArgs e) => await CheckProjectAsync(_vm.ActiveDocument?.FullPath, auto: false);

    // ───── Check by itself on save ─────
    // A .razor has no language server, and the C# one doesn't always see the other projects: a type that doesn't exist
    // (a missing using, a reference) is only reported by the compiler. When saving a .razor or .cs (or when the AI changes them)
    // its project is built in the background and its errors show underlined and in «Errors».

    private DispatcherTimer? _autoCheckTimer;
    private readonly Dictionary<string, string> _autoCheckPending = new(StringComparer.OrdinalIgnoreCase); // proyecto → archivo

    private void InitAutoCheck()
    {
        _vm.FilesSaved += files => Dispatcher.BeginInvoke(() => QueueAutoCheck(files));
    }

    private void QueueAutoCheck(IReadOnlyList<string> files)
    {
        if (!_vm.Settings.Current.CheckOnSave) return;
        foreach (var f in files)
        {
            if (System.IO.Path.GetExtension(f).ToLowerInvariant() is not (".razor" or ".cs" or ".cshtml")) continue;
            if (_vm.RootOf(f) is not { } root || !Services.ProjectTrust.IsTrusted(root)) continue; // building runs the project's code
            string? target;
            try { target = ProjectCheck.Target(f, root); } catch { continue; }
            if (target is null || System.IO.Path.GetExtension(target).ToLowerInvariant() is ".cpp" or ".c" or ".cc" or ".cxx") continue;
            _autoCheckPending[target] = f;
        }
        if (_autoCheckPending.Count == 0) return;
        _autoCheckTimer ??= new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(1.5) };
        _autoCheckTimer.Tick -= AutoCheckTick;
        _autoCheckTimer.Tick += AutoCheckTick;
        _autoCheckTimer.Stop();
        _autoCheckTimer.Start();
    }

    private async void AutoCheckTick(object? sender, EventArgs e)
    {
        _autoCheckTimer?.Stop();
        if (_checkingProject) { _autoCheckTimer?.Start(); return; } // there's one already: afterwards
        var (target, file) = _autoCheckPending.First() is var kv ? (kv.Key, kv.Value) : default;
        _autoCheckPending.Remove(target);
        // While that project is running (dotnet watch) or being debugged, no: both would build at once in the
        // same obj folder and locked-file errors that aren't yours would show up.
        var projectDir = System.IO.Path.GetDirectoryName(target) ?? "";
        bool Same(string folder) => projectDir.StartsWith(folder, StringComparison.OrdinalIgnoreCase) || folder.StartsWith(projectDir, StringComparison.OrdinalIgnoreCase);
        if (_running.Values.Any(r => TerminalAlive(r.Session) && Same(r.Target.Folder)) || IsDebugging && _debugTarget is { } dt && Same(dt.Folder))
        {
            _checkDetail = Loc.T("No build on save while the project is running or being debugged.");
            _checkFailed = false;
            RefreshProblemsTab();
            if (_autoCheckPending.Count > 0) _autoCheckTimer?.Start();
            return;
        }
        await CheckProjectAsync(file, auto: true, target);
        if (_autoCheckPending.Count > 0) _autoCheckTimer?.Start();
    }

    private async Task CheckProjectAsync(string? active, bool auto, string? knownTarget = null)
    {
        if (_checkingProject) return;
        _checkingProject = true;
        _checkDetail = "";
        _checkFailed = false;
        RefreshProblemsTab();
        if (auto) SetCheckStatus(Loc.T("Building to look for errors…"));
        try
        {
            var root = active == null ? _vm.Root : _vm.RootOf(active);
            var target = knownTarget ?? (root == null ? null : await Task.Run(() => ProjectCheck.Target(active, root)));
            if (target == null)
            {
                _checkDetail = Loc.T("Open a file from the .NET project or a C/C++ file and check again.");
                _checkFailed = true;
                return;
            }
            bool Dirty() => _vm.Documents.Any(d => !d.IsDiff && d.IsDirty && _vm.RootOf(d.FullPath) == root);
            // By itself, on save: what was saved is built (whatever you type afterwards clears that file's squiggles).
            if (!auto && Dirty()) { _checkDetail = Loc.T("Save the project's changes before checking."); _checkFailed = true; return; }
            _checkTarget = target;
            RefreshProblemsTab();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(auto ? 3 : 2));
            var revisions = _vm.Documents.Where(d => !d.IsDiff && d.Document != null && _vm.RootOf(d.FullPath) == root)
                .Select(d => (Text: d.Document!, Version: d.Document!.Version)).ToArray();
            var result = await Task.Run(() => ProjectCheck.RunAsync(target, timeout.Token));
            if (!auto && (Dirty() || revisions.Any(r => r.Version.CompareAge(r.Text.Version) != 0))) { _checkDetail = Loc.T("The code changed during the check. Save and check again."); _checkFailed = true; return; }
            _vm.Lsp.SetBuildResults(target, result.Items);
            _checkAt = DateTime.Now;
            // Failed without errors to show (doesn't restore packages, SDK missing…): say what happened.
            if (result.Exit != 0 && !result.Items.Any(i => i.Item.Severity == 1)) { _checkDetail = Loc.F("Couldn't build: {0}", result.Detail.Trim()); _checkFailed = true; }
        }
        catch (OperationCanceledException) { _checkDetail = Loc.T("The check took too long and was stopped."); _checkFailed = true; }
        catch (Exception ex) { _checkDetail = ex.Message; _checkFailed = true; }
        finally
        {
            _checkingProject = false;
            RefreshProblemsTab();
            if (auto) SetCheckStatus(null);
        }
    }

    /// <summary>A discreet text in the bottom bar while it builds by itself (null: removed).</summary>
    private void SetCheckStatus(string? text)
    {
        if (_checkStatus is null)
        {
            if (text is null || EditorStatusItems is not { } right) return;
            _checkStatus = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
            _checkStatus.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
            right.Children.Insert(0, _checkStatus);
        }
        _checkStatus.Text = text ?? "";
        _checkStatus.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private TextBlock? _checkStatus;

    /// <summary>The status bar's «✗ 2» and Ctrl+Shift+M: the bottom panel's «Errors» tab, in view.</summary>
    private void ShowProblemsTab()
    {
        _problemsClosedByUser = false;
        EnsureProblemsTab();
        RefreshProblemsTab();
        Activate(_problemsTab!);
        ShowPanel();
    }
}
