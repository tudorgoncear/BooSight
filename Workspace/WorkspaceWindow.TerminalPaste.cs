using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace Boo.Workspace;

/// <summary>
/// Pasting into BooSight's terminals. The terminal control pasted several lines in reverse order (the last thing
/// you copied ran first). Now BooSight pastes itself: line by line, in order, and each one runs when
/// the previous one has finished being typed. The last line stays typed without running if it didn't end with a line break,
/// as in any terminal.
/// </summary>
public partial class WorkspaceWindow
{
    private static bool IsPasteKey(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;
        return (key == Key.V && (mods == ModifierKeys.Control || mods == (ModifierKeys.Control | ModifierKeys.Shift)))
               || (key == Key.Insert && mods == ModifierKeys.Shift);
    }

    /// <summary>Ctrl+V (or Ctrl+Shift+V, Shift+Insert) in a terminal: BooSight pastes it, in order.</summary>
    private bool HandleTerminalPaste(KeyEventArgs e)
    {
        if (!IsPasteKey(e) || !InTerminal()) return false;
        if (FocusedTerminal() is not { } term || term.ConPTYTerm is null) return false;
        string text;
        try { if (!Clipboard.ContainsText()) return false; text = Clipboard.GetText(); }
        catch (System.Runtime.InteropServices.COMException) { return false; }
        PasteToTerminal(term, text);
        return true;
    }

    private void PasteToTerminal(EasyWindowsTerminalControl.EasyTerminalControl term, string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        bool endsWithNewLine = lines.Length > 1 && lines[^1].Length == 0;
        if (endsWithNewLine) lines = lines[..^1];
        // One line: typed and done. Several: each with its Enter, with a short pause between them so the
        // terminal receives it whole before the next one (that way they appear and run in the copied order).
        int i = 0;
        void Next()
        {
            if (i >= lines.Length || term.ConPTYTerm is not { } pty) return;
            var line = lines[i++];
            bool last = i == lines.Length;
            try { pty.WriteToTerm(line + (last && !endsWithNewLine ? "" : "\r")); }
            catch (Exception ex) { Services.BooLog.Error("paste in the terminal", ex); return; }
            if (!last)
            {
                var t = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(120) };
                t.Tick += (_, _) => { t.Stop(); Next(); };
                t.Start();
            }
        }
        Next();
    }

    /// <summary>
    /// Tab and Shift+Tab in a terminal. The terminal is a Windows window inside BooSight, and WPF used Tab
    /// to move focus to the next control before it arrived: it didn't autocomplete. Now BooSight sends it
    /// (Tab = «	», Shift+Tab = the «back» sequence, which PowerShell uses to go to the previous suggestion).
    /// Ctrl+Tab is still switching tabs.
    /// </summary>
    /// <summary>
    /// The real thing: Windows delivers keys to the terminal's window, but WPF looks at them first (for Tab, moving
    /// focus) and they don't always go through OnPreviewKeyDown. Here the key message is caught before anyone else: if it's
    /// Tab or Shift+Tab and it's going to a terminal of this window, it's sent to the terminal and goes no further.
    /// </summary>
    private void InitTerminalTab()
    {
        System.Windows.Interop.ThreadMessageEventHandler hook = TerminalTabMessage;
        System.Windows.Interop.ComponentDispatcher.ThreadPreprocessMessage += hook;
        Closed += (_, _) => System.Windows.Interop.ComponentDispatcher.ThreadPreprocessMessage -= hook;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool IsChild(IntPtr parent, IntPtr child);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern short GetKeyState(int key);

    private void TerminalTabMessage(ref System.Windows.Interop.MSG msg, ref bool handled)
    {
        const int WM_KEYDOWN = 0x0100, VK_TAB = 0x09, VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12;
        if (handled || msg.message != WM_KEYDOWN || (int)msg.wParam != VK_TAB) return;
        if (GetKeyState(VK_CONTROL) < 0 || GetKeyState(VK_MENU) < 0) return; // Ctrl+Tab: switch tab
        // The terminal the key goes to: the bottom one or one placed next to the editors.
        var hwnd = msg.hwnd;
        if (AllTerminalControls().FirstOrDefault(t => IsTerminalWindow(t, hwnd)) is not { ConPTYTerm: { } pty }) return;
        try { pty.WriteToTerm(GetKeyState(VK_SHIFT) < 0 ? "\u001b[Z" : "\t"); }
        catch (Exception ex) { Services.BooLog.Error("tab in the terminal", ex); }
        handled = true;
    }

    /// <summary>Does that message go to the terminal's window (or one of its children)?</summary>
    private static bool IsTerminalWindow(System.Windows.FrameworkElement term, IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        foreach (var host in Descendants<System.Windows.Interop.HwndHost>(term))
            if (host.Handle != IntPtr.Zero && (host.Handle == hwnd || IsChild(host.Handle, hwnd))) return true;
        return false;
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        int n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < n; i++)
        {
            var c = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (c is T t) yield return t;
            foreach (var d in Descendants<T>(c)) yield return d;
        }
    }

    private bool HandleTerminalTab(KeyEventArgs e)
    {
        if (e.Key != Key.Tab || !InTerminal()) return false;
        var mods = Keyboard.Modifiers;
        if (mods != ModifierKeys.None && mods != ModifierKeys.Shift) return false;
        if (FocusedTerminal()?.ConPTYTerm is not { } pty) return false;
        try { pty.WriteToTerm(mods == ModifierKeys.Shift ? "[Z" : "	"); }
        catch (Exception ex) { Services.BooLog.Error("tab in the terminal", ex); }
        return true;
    }

#if DEBUG
    // terminal-paste <text>  («\n» separates lines): like Ctrl+V in the active terminal
    internal string DevTerminalPaste(string arg)
    {
        if (_activeTerminal?.Control is not EasyWindowsTerminalControl.EasyTerminalControl term) return "no terminal";
        PasteToTerminal(term, arg.Replace("\\n", "\n"));
        return "ok";
    }
    // complete <text>: writes it at the end of the open file and asks for suggestions (like Ctrl+Space)
    internal async Task<List<string>> DevComplete(string text)
    {
        if (_completion is null || Editor.Document is null) return ["no editor"];
        var doc = Editor.Document;
        doc.Insert(doc.TextLength, "\n" + text.Replace("\\n", "\n"));
        Editor.CaretOffset = doc.TextLength;
        Editor.Focus();
        var lines = await _completion.DevCompleteAsync(1500);
        var servers = string.Join(", ", Lsp.LanguageServers.All.Where(s => s.LanguageIds.Any(l => l is "csharp")).Select(s => $"{s.Name}: {(Lsp.LanguageServers.Locate(s) ?? "no instalado")}"));
        lines.Insert(0, servers + " · dotnet: " + (Ai.ProcessRunner.FindOnPath("dotnet") ?? "no"));
        return lines;
    }
    internal string DevTerminalPasteRaw(string arg)
    {
        if ((_activeTerminal?.Control as EasyWindowsTerminalControl.EasyTerminalControl)?.ConPTYTerm is not { } pty) return "no terminal";
        pty.WriteToTerm(arg.Replace("\\n", "\r"));
        return "ok";
    }
    internal string DevTerminalText(string which = "")
    {
        var session = int.TryParse(which, out var i) && i < _terminals.Count ? _terminals[i] : _activeTerminal;
        try { return (session?.Control as EasyWindowsTerminalControl.EasyTerminalControl)?.ConPTYTerm?.GetConsoleText() ?? "no terminal"; }
        catch (Exception ex) { return ex.Message; }
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool PostMessage(IntPtr h, int m, IntPtr w, IntPtr l);
    // terminal-tab: sends the Tab key to the terminal the way Windows does (WM_KEYDOWN message)
    internal string DevTerminalTab()
    {
        if (_activeTerminal?.Control is not EasyWindowsTerminalControl.EasyTerminalControl term) return "no terminal";
        var host = Descendants<System.Windows.Interop.HwndHost>(term).FirstOrDefault(h => h.Handle != IntPtr.Zero);
        if (host is null) return "no terminal window";
        PostMessage(host.Handle, 0x0100, 0x09, 0x000F0001);
        return "ok";
    }
    // broken-folding: puts another document's folding into the editor (what used to hang the window) to check it fixes itself
    internal string DevBreakFolding()
    {
        var tv = Editor.TextArea.TextView;
        tv.ElementGenerators.Insert(0, new ICSharpCode.AvalonEdit.Folding.FoldingElementGenerator { FoldingManager = new ICSharpCode.AvalonEdit.Folding.FoldingManager(new ICSharpCode.AvalonEdit.Document.TextDocument("x")) });
        tv.Redraw();
        return "broken";
    }
    internal string DevFoldingState() => string.Join(",", Editor.TextArea.TextView.ElementGenerators.Select(g => g.GetType().Name));
    internal void DevNewTerminal(string shell) { if (shell.Length == 0) NewTerminal(_vm.Root); else OpenTerminal(_vm.Root, null, Services.Habits.ShellFor(shell)); }
#endif
}
