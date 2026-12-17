using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

namespace Boo.Workspace;

/// <summary>
/// Git without leaving the editor: at the bottom, the branch and how many files changed (click: commit); a panel to choose
/// which files go in the commit, write the message and, if you want, push; and «who changed this line?»
/// (git blame of the cursor's line). The green and red margin marks already compare with the last commit.
/// </summary>
public partial class WorkspaceWindow
{
    private Button? _gitButton;
    private TextBlock? _gitText;
    private TextBlock? _gitCounts;
    private DispatcherTimer? _gitTimer;
    private string? _gitExe;
    private bool _gitBusy;
    private List<(string Code, string Path, string? Old)> _gitChanges = [];
    /// <summary>The repository root (may be above the project, or be a worktree or submodule).</summary>
    private string? _gitTop;

    private bool IsGitRepo => _gitExe is not null && _gitTop is not null;

    private async void InitGit()
    {
        if (_vm.IsGeneralChat) return;
        // Restricted mode: the project's .git/config can make git run commands (core.fsmonitor, filters).
        if (!Services.ProjectTrust.IsTrusted(_vm.Root)) return;
        // In the background: on a slow or network drive, git could freeze the window when opening the project.
        _gitExe = await Task.Run(() => Ai.ProcessRunner.FindOnPath("git"));
        if (_gitExe is null) return;
        var top = await Task.Run(() => Git("rev-parse", "--show-toplevel"));
        if (top.Exit == 0 && top.Output.Trim() is { Length: > 0 } t) _gitTop = Path.GetFullPath(t);
        if (IsGitRepo) StartGitUi();
    }

    /// <summary>
    /// Without a repository there's no branch map or commits: instead of just saying so, offer to create it (git init) right here.
    /// </summary>
    private async void OfferCreateRepo()
    {
        if (_vm.IsGeneralChat) return;
        _gitExe ??= await Task.Run(() => Ai.ProcessRunner.FindOnPath("git"));
        if (_gitExe is null) { Hint(Editor, Loc.T("Git isn't installed on this PC.")); return; }
        if (!Views.BooDialog.Confirm(this, Loc.T("This project isn't a git repository"),
                Loc.T("Create one? You'll be able to save versions with commits, see the branch map and go back whenever you want. Nothing is uploaded to the internet."),
                Loc.T("Create repository"))) return;
        var init = await Task.Run(() => Git("init"));
        if (init.Exit != 0) { Hint(Editor, Loc.F("Couldn't create the repository: {0}", init.Error.Trim())); return; }
        var top = await Task.Run(() => Git("rev-parse", "--show-toplevel"));
        if (top.Exit == 0 && top.Output.Trim() is { Length: > 0 } t) _gitTop = Path.GetFullPath(t);
        if (!IsGitRepo) return;
        StartGitUi();
        Hint(Editor, Loc.T("Repository created. Make your first commit whenever you like."));
    }

    private void StartGitUi()
    {
        if (_gitButton is not null) return;
        if (EditorStatusItems is { } right)
        {
            _gitText = new TextBlock { FontSize = 12.5, MaxWidth = 128, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            _gitCounts = new TextBlock { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
            var label = new DockPanel();
            DockPanel.SetDock(_gitCounts, Dock.Right);
            label.Children.Add(_gitCounts);
            label.Children.Add(_gitText);
            _gitText.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
            _gitButton = new Button
            {
                Content = label, Style = (Style)FindResource("GhostButton"), MinHeight = 0, Padding = new Thickness(10, 2, 10, 2),
                Margin = new Thickness(0, 0, 10, 0), Cursor = Cursors.Hand, ToolTip = Loc.T("Git branch and changed files · click: see the branch map, switch branch or commit"),
            };
            _gitButton.Click += (_, _) => ShowGitGraph();
            right.Children.Insert(0, _gitButton);
        }
        _gitTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(5) };
        _gitTimer.Tick += async (_, _) => { if (IsActive) await RefreshGitAsync(); };
        _gitTimer.Start();
        Activated += async (_, _) => await RefreshGitAsync();
        Closed += (_, _) => _gitTimer.Stop();
        _ = RefreshGitAsync();
    }

    private (int Exit, string Output, string Error) Git(params string[] args) => GitTimed(args is ["push" or "pull" or "fetch" or "clone", ..] ? 15 * 60_000 : 60_000, args);

    /// <summary>
    /// With a timeout: normally a minute; push, pull and fetch, 15 (a slow network or Git's sign-in window
    /// waiting for you aren't cut halfway). When it runs over, git and everything it launched (credentials, https) are stopped.
    /// </summary>
    private (int Exit, string Output, string Error) GitTimed(int timeoutMs, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(_gitExe!)
            {
                WorkingDirectory = _gitTop ?? _vm.Root, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            // Paths with accents as is (no «\303\261»); and no signatures or odd prefixes in the output that's read.
            // core.fsmonitor=false: a repository's config can't make the background refresh run a program.
            foreach (var a in (string[])["-c", "core.quotePath=false", "-c", "log.showSignature=false", "-c", "core.fsmonitor=false", .. args]) psi.ArgumentList.Add(a);
            psi.Environment["GIT_TERMINAL_PROMPT"] = "0"; // so a push without credentials fails instead of waiting forever
            psi.Environment["GIT_OPTIONAL_LOCKS"] = "0"; // the refresh doesn't lock git's index for the terminal
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEndAsync();
            var error = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(entireProcessTree: true); } catch { } return (-1, "", Loc.T("git took too long.")); }
            return (p.ExitCode, output.Result, error.Result);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return (-1, "", ex.Message); }
    }

    /// <summary>«⎇ main · 3»: the branch and how many files have uncommitted changes.</summary>
    private async Task RefreshGitAsync()
    {
        if (!IsGitRepo || _gitBusy || _gitText is null) return;
        _gitBusy = true;
        try
        {
            var (exit, output, _) = await Task.Run(() => Git("status", "--porcelain=v1", "-b", "-uall"));
            if (exit != 0) { _gitButton!.Visibility = Visibility.Collapsed; return; }
            var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var head = lines.FirstOrDefault(l => l.StartsWith("## ")) ?? "";
            var branch = head.Length > 3 ? head[3..].Split("...")[0].Trim() : "?";
            if (branch.StartsWith("No commits yet on ")) branch = branch["No commits yet on ".Length..];
            var ahead = System.Text.RegularExpressions.Regex.Match(head, @"ahead (\d+)") is { Success: true } a ? int.Parse(a.Groups[1].Value) : 0;
            _gitChanges = lines.Where(l => !l.StartsWith("## ") && l.Length > 3).Select(l =>
            {
                var parts = l[3..].Split(" -> ");
                return (Code: l[..2], Path: Unquote(parts[^1].Trim()), Old: parts.Length > 1 ? Unquote(parts[0].Trim()) : (string?)null);
            }).ToList();
            _gitText.Text = "⎇ " + branch;
            _gitText.ToolTip = branch;
            _gitCounts!.Text = (_gitChanges.Count > 0 ? $"  ●{_gitChanges.Count}" : "") + (ahead > 0 ? $"  ↑{ahead}" : "");
            _gitButton!.Visibility = Visibility.Visible;
            System.Windows.Automation.AutomationProperties.SetName(_gitButton, Loc.F("Git: branch {0}, {1} changed files, {2} commits not pushed", branch, _gitChanges.Count, ahead));
        }
        finally { _gitBusy = false; }
    }

    private static string Unquote(string p) => p.Length > 1 && p[0] == '"' && p[^1] == '"' ? p[1..^1].Replace("\\\"", "\"") : p;

    // ───────────── Commit ─────────────

    private Popup? _commitPopup;

    private async void ShowCommit()
    {
        if (!IsGitRepo) { OfferCreateRepo(); return; }
        // Whatever you have unsaved goes in the commit: save first.
        if (!_vm.TrySaveAll()) { Hint(Editor, Loc.T("Commit cancelled. There are unsaved changes.")); return; }
        await RefreshGitAsync();
        if (_gitChanges.Count == 0) { Hint(Editor, Loc.T("Nothing to commit.")); return; }

        var list = new StackPanel();
        var checks = new List<(CheckBox Box, string Path)>();
        foreach (var (code, path, old) in _gitChanges.OrderBy(c => c.Path, StringComparer.OrdinalIgnoreCase))
        {
            var state = code.Contains('?') ? Loc.T("new") : code.Contains('D') ? Loc.T("deleted") : code.Contains('A') ? Loc.T("added") : code.Contains('R') ? Loc.T("moved") : Loc.T("changed");
            var label = new TextBlock { Text = $"{path}", TextTrimming = TextTrimming.CharacterEllipsis };
            label.SetResourceReference(TextBlock.FontFamilyProperty, "Mono");
            var stateText = new TextBlock { Text = state, FontSize = 11.5, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            stateText.SetResourceReference(TextBlock.ForegroundProperty, code.Contains('D') ? "Err" : code.Contains('?') ? "Ok" : "TextFaint");
            var row = new DockPanel { Children = { stateText, label } };
            DockPanel.SetDock(stateText, Dock.Right);
            var box = new CheckBox { IsChecked = true, Content = row, Margin = new Thickness(2, 3, 2, 3), HorizontalContentAlignment = HorizontalAlignment.Stretch };
            System.Windows.Automation.AutomationProperties.SetName(box, $"{path}, {state}");
            box.SetResourceReference(Control.ForegroundProperty, "Text");
            checks.Add((box, path));
            if (old is not null) { checks.Add((box, old)); label.Text = $"{old} → {path}"; } // moved: both paths go
            list.Children.Add(box);
        }
        var message = new TextBox { MinHeight = 64, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Padding = new Thickness(8, 6, 8, 6), FontSize = 13 };
        System.Windows.Automation.AutomationProperties.SetName(message, Loc.T("Commit message"));
        var placeholder = new TextBlock { Text = Loc.T("Commit message (what you changed and why)"), FontSize = 13, Margin = new Thickness(11, 7, 0, 0), IsHitTestVisible = false };
        placeholder.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
        message.TextChanged += (_, _) => placeholder.Visibility = message.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var status = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 8, 2, 0) };
        status.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");

        var commit = new Button { Content = Loc.T("Commit"), Padding = new Thickness(16, 6, 16, 6), Margin = new Thickness(0, 0, 8, 0), IsDefault = true };
        if (TryFindResource("AccentButton") is Style primary) commit.Style = primary;
        var push = new Button { Content = Loc.T("Commit and push"), Style = (Style)FindResource("GhostButton"), Padding = new Thickness(14, 6, 14, 6) };
        var all = new CheckBox { Content = Loc.T("All"), IsChecked = true, Margin = new Thickness(2, 0, 0, 6), FontWeight = FontWeights.SemiBold };
        all.SetResourceReference(Control.ForegroundProperty, "TextDim");
        all.Click += (_, _) => { foreach (var c in checks) c.Box.IsChecked = all.IsChecked; };

        async Task Do(bool andPush)
        {
            var files = checks.Where(c => c.Box.IsChecked == true).Select(c => c.Path).Distinct().ToList();
            var msg = message.Text.Trim();
            if (files.Count == 0) { status.Text = Loc.T("Pick at least one file."); return; }
            if (msg.Length == 0) { status.Text = Loc.T("Write a commit message."); message.Focus(); return; }
            commit.IsEnabled = push.IsEnabled = false;
            status.Text = Loc.T("Committing…");
            var result = await Task.Run(() =>
            {
                var add = Git(["add", "-A", "--", .. files]);
                if (add.Exit != 0) return (false, Loc.F("git add failed: {0}", GitError(add)));
                // Mid-rebase, commit doesn't finish it (it would create a loose one): carry on from the git map.
                var gitDir = Git("rev-parse", "--git-dir").Output.Trim();
                if (gitDir.Length > 0 && !Path.IsPathRooted(gitDir)) gitDir = Path.Combine(_gitTop ?? _vm.Root, gitDir);
                if (Directory.Exists(Path.Combine(gitDir, "rebase-merge")) || Directory.Exists(Path.Combine(gitDir, "rebase-apply")))
                    return (false, Loc.T("You're in the middle of a rebase: mark the conflicts as resolved and press \"Continue\" in the git map."));
                // Finishing a merge, cherry-pick or revert, git doesn't allow committing only some files: everything staged goes.
                var merging = Git("rev-parse", "-q", "--verify", "MERGE_HEAD").Exit == 0
                              || Git("rev-parse", "-q", "--verify", "CHERRY_PICK_HEAD").Exit == 0
                              || Git("rev-parse", "-q", "--verify", "REVERT_HEAD").Exit == 0;
                var c = merging ? Git("commit", "-m", msg) : Git(["commit", "-m", msg, "--", .. files]);
                if (c.Exit != 0) return (false, Loc.F("git commit failed: {0}", GitError(c)));
                if (!andPush) return (true, Loc.F("Committed: {0}", First(c.Output)));
                var p = PushSmart();
                return p.Exit == 0
                    ? (true, Loc.T("Committed and pushed."))
                    : (false, Loc.F("Committed, but the push failed: {0}", GitError(p)));
            });
            status.Text = result.Item2;
            status.SetResourceReference(TextBlock.ForegroundProperty, result.Item1 ? "Ok" : "Err");
            await RefreshGitAsync();
            if (result.Item1)
            {
                await Task.Delay(1200);
                if (_commitPopup is not null) _commitPopup.IsOpen = false;
            }
            else commit.IsEnabled = push.IsEnabled = true;
        }
        commit.Click += async (_, _) => await Do(false);
        push.Click += async (_, _) => await Do(true);

        var title = new TextBlock { Text = Loc.F("Commit on {0}", (_gitText?.Text ?? "").Split("  ")[0].TrimStart('⎇', ' ')), FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 0, 0, 10) };
        title.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        var content = new StackPanel
        {
            Children =
            {
                title,
                all,
                new ScrollViewer { Content = list, MaxHeight = 260, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 0, 0, 10) },
                new Grid { Children = { message, placeholder } },
                status,
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0), Children = { commit, push } },
            },
        };
        var border = new Border { CornerRadius = new CornerRadius(14), Padding = new Thickness(16), Width = 560, BorderThickness = new Thickness(1), Child = content };
        border.SetResourceReference(Border.BackgroundProperty, "Panel");
        border.SetResourceReference(Border.BorderBrushProperty, "LineStrong");
        border.Effect = TryFindResource("FloatShadow") as System.Windows.Media.Effects.Effect;
        _commitPopup = new Popup
        {
            Child = new Border { Padding = new Thickness(16), Child = border }, StaysOpen = false, AllowsTransparency = true,
            PlacementTarget = EditorSplitHost, Placement = PlacementMode.Center, PopupAnimation = PopupAnimation.Fade,
        };
        _commitPopup.KeyDown += (_, e) => { if (e.Key == Key.Escape) { _commitPopup.IsOpen = false; e.Handled = true; } }; // Esc cierra
        _commitPopup.IsOpen = true;
        Dispatcher.BeginInvoke(() => message.Focus(), DispatcherPriority.Input);
    }

    private static string First(string s) => s.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";

    /// <summary>
    /// The line that explains a git failure: the «error:», «fatal:», «! [rejected]» or «CONFLICT» one (which may go to the
    /// normal output), not the first («From https://…», «hint: …»).
    /// </summary>
    private static string GitError((int Exit, string Output, string Error) r)
    {
        var lines = (r.Error + "\n" + r.Output).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).ToList();
        return lines.FirstOrDefault(l => l.StartsWith("error:") || l.StartsWith("fatal:") || l.StartsWith("!") || l.StartsWith("CONFLICT") || l.Contains("[rejected]"))
            ?? lines.FirstOrDefault(l => !l.StartsWith("hint:") && !l.StartsWith("From ") && !l.StartsWith("To ") && !l.StartsWith("remote:"))
            ?? lines.FirstOrDefault() ?? Loc.T("git failed.");
    }

    /// <summary>
    /// Push without surprises: if the branch already tracks a server one, a normal push. If it's new, it's pushed to the right remote
    /// (remote.pushDefault, the only one there is, or «origin») and linked; never to another remote because of some failure.
    /// </summary>
    private (int Exit, string Output, string Error) PushSmart()
    {
        if (Git("rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{u}").Exit == 0) return Git("push");
        var branch = Git("branch", "--show-current").Output.Trim();
        if (branch.Length == 0) return (1, "", Loc.T("You're on a detached commit: create a branch to be able to push it."));
        var remotes = Git("remote").Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var pushDefault = Git("config", "remote.pushDefault").Output.Trim();
        var remote = pushDefault.Length > 0 ? pushDefault : remotes.Length == 1 ? remotes[0] : remotes.Contains("origin") ? "origin" : null;
        if (remote is null)
            return (1, "", remotes.Length == 0
                ? Loc.T("This repository has no server (remote) configured.")
                : Loc.F("There are several servers ({0}) and I don't know which to push the new branch to; pick one with “git config remote.pushDefault <name>”.", string.Join(", ", remotes)));
        return Git("push", "-u", remote, branch);
    }

    // ───────────── Who changed this line? ─────────────

    private async Task BlameLineAsync()
    {
        var (ed, _, path) = CodeTarget();
        if (path is null || ed.Document is null || !IsGitRepo) return;
        int line = ed.TextArea.Caret.Line;
        var rel = Path.GetRelativePath(_gitTop!, path);
        var (exit, output, error) = await Task.Run(() => Git("blame", "-L", $"{line},{line}", "--porcelain", "--", rel));
        if (exit != 0) { Hint(ed, Loc.F("git blame: {0}", GitError((exit, "", error)))); return; }
        string Field(string name) => output.Split('\n').FirstOrDefault(l => l.StartsWith(name + " "))?[(name.Length + 1)..].Trim() ?? "";
        var hash = output.Split(' ')[0];
        if (hash.Trim('0').Length == 0) { Hint(ed, Loc.T("This line isn't in any commit yet (it's your uncommitted change).")); return; }
        var when = long.TryParse(Field("author-time"), out var t) ? DateTimeOffset.FromUnixTimeSeconds(t).LocalDateTime : (DateTime?)null;
        Hint(ed, Loc.F("{0}, {1}: “{2}” ({3})", Field("author"), when?.ToString("d MMM yyyy") ?? "", Field("summary"), hash[..Math.Min(7, hash.Length)]));
    }

    private IEnumerable<PaletteCommand> GitCommands()
    {
        if (!IsGitRepo) yield break;
        var group = Loc.T("Git");
        yield return new("boo.git.graph", Loc.T("Git: branches and history (repository map)"), group, ShowGitGraph, Sc("boo.git.graph"),
            Loc.T("git branches branch history log graph merge switch branch checkout map"));
        yield return new("boo.git.commit", Loc.T("Git: commit…"), group, ShowCommit, Sc("boo.git.commit"), Loc.T("git commit save version push"));
        yield return new("boo.git.blame", Loc.T("Git: who changed this line?"), group, () => _ = BlameLineAsync(), Sc("boo.git.blame"),
            Loc.T("git blame author who when line"), () => HasCode);
        yield return new("boo.git.push", Loc.T("Git: push"), group, () => { ShowGitGraph(); _ = PushAsync(); }, Sc("boo.git.push"), Loc.T("git push upload"));
        yield return new("boo.git.pull", Loc.T("Git: pull"), group, () => { ShowGitGraph(); _ = PullAsync(); }, Sc("boo.git.pull"), Loc.T("git pull update"));
    }

#if DEBUG
    internal string DevGit() => $"{_gitText?.Text} · {string.Join(", ", _gitChanges.Select(c => c.Code + " " + c.Path))}";
    internal void DevCommitPopup() => ShowCommit();
    internal Task DevBlame() => BlameLineAsync();
#endif
}
