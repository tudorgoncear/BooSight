using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace Boo.Workspace;

/// <summary>
/// A terminal next to the editors, in a split editor slot (like in VS Code: terminal in the editor area).
/// It's the same terminal as the bottom panel's, with whatever it had running: its tab's × sends it back down, and closing
/// that editor (or «Back to a single editor») does too. If there's no terminal, a new one opens.
/// </summary>
public partial class WorkspaceWindow
{
    private readonly Dictionary<EditorPane, TerminalSession> _paneTerminals = [];

    /// <summary>Moves a terminal to a new editor next to <paramref name="fromGroup"/> (to the right or below).</summary>
    private void TerminalToSplit(int fromGroup, bool down, TerminalSession? chosen = null)
    {
        int cell = FreeCellFor(fromGroup, down);
        if (cell < 0) { Hint(Editor, Loc.T("There are already four editors: close one to place the terminal.")); return; }
        // The one shown at the bottom; otherwise, any of yours; if there are none, a new one.
        var session = chosen ?? (_activeTerminal is { IsReadOnly: false } a && _terminals.Contains(a) ? a : _terminals.FirstOrDefault(t => !t.IsReadOnly));
        if (session is null)
        {
            OpenTerminal(_vm.Root, null, Services.Habits.ShellFor(_vm.Settings.Current.TerminalShell));
            session = _terminals.LastOrDefault(t => !t.IsReadOnly);
            if (session is null) return;
        }
        var pane = NewPane(cell);
        pane.TerminalReturnRequested += p => ReturnTerminal(p, show: true);
        LayoutGroups();

        TerminalHost.Children.Remove(session.Control);
        _terminals.Remove(session);
        _paneTerminals[pane] = session;
        pane.HostTerminal(session.Control, session == _gitConsoleTab ? Loc.T("Git console") : Loc.F("Terminal · {0}", session.Title));
        if (_activeTerminal == session) _activeTerminal = null;
        // Bottom: the next one, or it collapses if none are left.
        if (_terminals.Count == 0) HideTerminal();
        else if (_activeTerminal is null) Activate(_terminals[0]);
        _activeGroup = cell;
        UpdateFrames();
        Dispatcher.BeginInvoke(() => session.Control.Focus(), DispatcherPriority.Input);
    }

    /// <summary>That editor's terminal goes back to the bottom panel (still open). <paramref name="show"/>: and the editor closes.</summary>
    private void ReturnTerminal(EditorPane pane, bool show)
    {
        if (!_paneTerminals.Remove(pane, out var session)) return;
        var control = pane.ReleaseTerminal();
        if (control is not null)
        {
            control.Visibility = Visibility.Collapsed;
            TerminalHost.Children.Add(control);
            _terminals.Add(session);
            TerminalTabs.ItemsSource ??= _terminals;
            Activate(session);
            ShowPanel();
        }
        if (show && GroupOf(pane) > 0) RemovePane(pane);
    }

#if DEBUG
    internal string DevPaneTerminal(string text)
    {
        if (_paneTerminals.Values.FirstOrDefault()?.Control is not EasyWindowsTerminalControl.EasyTerminalControl t || t.ConPTYTerm is null) return "no terminal alongside";
        if (text.Length > 0) t.ConPTYTerm.WriteToTerm(text.Replace("\\n", "\r"));
        try { return string.Join(" | ", t.ConPTYTerm.GetConsoleText().Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).TakeLast(4)); }
        catch (Exception ex) { return ex.Message; }
    }
#endif

    /// <summary>Is it still open? (at the bottom or next to the editors)</summary>
    private bool TerminalAlive(TerminalSession s) => _terminals.Contains(s) || _paneTerminals.ContainsValue(s);

    /// <summary>Shows that terminal: at the bottom, activates it and opens the panel; next to the editors, gives it focus.</summary>
    private void ShowTerminalSession(TerminalSession s)
    {
        if (_terminals.Contains(s)) { Activate(s); ShowPanel(); return; }
        if (_paneTerminals.FirstOrDefault(kv => kv.Value == s).Key is { } pane) Dispatcher.BeginInvoke(() => s.Control.Focus(), DispatcherPriority.Input);
    }

    /// <summary>Closes a terminal wherever it is (if it's next to the editors, it goes back down first).</summary>
    private void CloseAnyTerminal(TerminalSession s)
    {
        if (_paneTerminals.FirstOrDefault(kv => kv.Value == s).Key is { } pane) ReturnTerminal(pane, show: true);
        if (_terminals.Contains(s)) CloseTerminal(s);
    }

    /// <summary>The terminal you're typing in: the bottom one or one placed next to the editors.</summary>
    private EasyWindowsTerminalControl.EasyTerminalControl? FocusedTerminal()
    {
        if (Keyboard.FocusedElement is not DependencyObject d) return null;
        foreach (var (pane, s) in _paneTerminals)
            if (pane.Terminal is { } t && IsInside(d, t)) return s.Control as EasyWindowsTerminalControl.EasyTerminalControl;
        return IsInside(d, TerminalHost) ? _activeTerminal?.Control as EasyWindowsTerminalControl.EasyTerminalControl : null;
    }

    /// <summary>All the real terminals (at the bottom and next to the editors).</summary>
    private IEnumerable<EasyWindowsTerminalControl.EasyTerminalControl> AllTerminalControls() =>
        _terminals.Select(t => t.Control).Concat(_paneTerminals.Values.Select(t => t.Control)).OfType<EasyWindowsTerminalControl.EasyTerminalControl>();
}
