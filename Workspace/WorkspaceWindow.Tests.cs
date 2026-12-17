using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Boo.Services;

namespace Boo.Workspace;

/// <summary>
/// Run the project's tests («Tests» button in «Run», or the palette): each set in its terminal, and when
/// done a notice with how many pass and fail («✓ 11 · ✗ 1»), with a button to see the terminal.
/// </summary>
public partial class WorkspaceWindow
{
    private List<RunTarget> _testTargets = [];
    private const string TestsEndMark = "BOOSIGHT-TESTS-END";

    private int _testSearch;
    private async Task RefreshTestTargetsAsync()
    {
        var roots = _vm.AllRoots.ToArray();
        var version = ++_testSearch;
        try
        {
            var results = await Task.Run(() => RunTargets.FindAcross(roots, RunTargets.FindTests));
            if (version != _testSearch) return;
            _testTargets = results;
        }
        catch (Exception ex) { BooLog.Error("find tests", ex); _testTargets = []; }
        TestsButton.Visibility = _testTargets.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        TestsButton.ToolTip = _testTargets.Count == 1
            ? Loc.F("Run the tests of {0} ({1})", _testTargets[0].Name, _testTargets[0].Framework)
            : Loc.F("Run tests ({0} suites)", _testTargets.Count);
        FillRunList();
    }

    private void Tests_Click(object sender, RoutedEventArgs e)
    {
        if (_testTargets.Count == 0) return;
        if (_testTargets.Count == 1) { RunTests([_testTargets[0]]); return; }
        // Several: all, or one of them.
        var menu = new ContextMenu { PlacementTarget = TestsButton };
        var all = new MenuItem { Header = Loc.F("All ({0})@@pl", _testTargets.Count) };
        all.Click += (_, _) => RunTests(_testTargets);
        menu.Items.Add(all);
        menu.Items.Add(new Separator());
        foreach (var t in _testTargets)
        {
            var item = new MenuItem { Header = $"{t.Name}  ·  {t.Framework}", ToolTip = t.Command };
            item.Click += (_, _) => RunTests([t]);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private void RunTests(IEnumerable<RunTarget> targets)
    {
        foreach (var t in targets.Where(t => t.Command is not null))
        {
            // At the end it writes a marker with the exit code: that way we know it finished and whether it went well.
            // If the command doesn't even start (not installed, PowerShell error), $LASTEXITCODE stays empty: counts as a failure.
            var cmd = $"{t.Command}; $boo=$?; Write-Host ''; Write-Host \"{TestsEndMark} $(if ($boo) {{0}} elseif ($LASTEXITCODE) {{$LASTEXITCODE}} else {{1}})\"";
            OpenTerminal(t.Folder, cmd, Habits.ShellFor("powershell"));
            var session = _terminals[^1];
            session.Title = Loc.F("Tests · {0}", t.Name);
            if (session.Control is EasyWindowsTerminalControl.EasyTerminalControl term) term.LogConPTYOutput = true;
            WatchTests(t, session);
        }
    }

    private void WatchTests(RunTarget target, TerminalSession session)
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(1.5) };
        var started = DateTime.Now;
        timer.Tick += (_, _) =>
        {
            if (!TerminalAlive(session) || DateTime.Now - started > TimeSpan.FromHours(1)) { timer.Stop(); return; }
            string text;
            try { text = (session.Control as EasyWindowsTerminalControl.EasyTerminalControl)?.ConPTYTerm?.GetConsoleText() ?? ""; }
            catch { return; }
            var end = Regex.Matches(text, TestsEndMark + @" (-?\d+)?");
            if (end.Count == 0) return;
            timer.Stop();
            int exit = int.TryParse(end[^1].Groups[1].Value, out var code) ? code : 1;
            ReportTests(target, session, RunTargets.Summarize(text[..end[^1].Index]), exit);
        };
        timer.Start();
    }

    private void ReportTests(RunTarget target, TerminalSession session, RunTargets.TestSummary? summary, int exit)
    {
        bool ok = summary is not null ? summary.Failed == 0 && exit == 0 : exit == 0;
        string message;
        if (summary is { Total: > 0 } s)
        {
            var unit = s.Packages ? Loc.T("packages") : Loc.T("tests");
            message = s.Failed == 0
                ? Loc.F("✓ {0} tests: all {1} {2} pass{3}.", target.Name, s.Passed, unit, s.Skipped > 0 ? Loc.F(" ({0} skipped)", s.Skipped) : "")
                : Loc.F("✗ {0} tests: {1} of {2} {3} fail.", target.Name, s.Failed, s.Total, unit);
        }
        else message = ok
            ? Loc.F("✓ {0} tests: all good.", target.Name)
            : Loc.F("✗ {0} tests failed (or couldn't run; code {1}).", target.Name, exit);
        session.Title = (ok ? "✓ " : "✗ ") + Loc.F("Tests · {0}", target.Name);
        Troubles.Report(new Trouble("tests-" + target.Id, message)
        {
            IsInfo = ok,
            AltLabel = Loc.T("Show terminal"),
            Alt = () => ShowTerminalSession(session),
        });
    }

#if DEBUG
    internal IEnumerable<string> DevTests() => _testTargets.Select(t => $"{t.Name} [{t.Language} · {t.Framework}] → {t.Command}").DefaultIfEmpty("(none)");
    internal void DevRunTests() => RunTests(_testTargets);
    internal string DevSummary(string text) => RunTargets.Summarize(text.Replace("\\n", "\n"))?.ToString() ?? "null";
#endif
}
