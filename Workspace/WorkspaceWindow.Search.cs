using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ICSharpCode.AvalonEdit.Search;

namespace Boo.Workspace;

/// <summary>
/// Search. Ctrl+F: in the open file (with the «3 of 17» counter, F3 / Shift+F3 and options for case,
/// whole word and regular expression). Ctrl+Shift+F: in everything the window sees (<see cref="ProjectSearch"/>).
/// </summary>
public partial class WorkspaceWindow
{
    private SearchPanel _find = null!;
    private ProjectSearch _projectSearch = null!;
    private TextBlock? _findCount;
    private bool _bottomSearch; // the bottom panel shows «Search» (otherwise, the terminal)

    private void InitSearch()
    {
        _find = SearchPanel.Install(Editor.TextArea);
        _find.Localization = new SpanishSearch();
        _find.SetResourceReference(SearchPanel.MarkerBrushProperty, "SearchMark");
        _find.SearchOptionsChanged += (_, _) => UpdateFindCount();
        Editor.TextChanged += (_, _) => { if (!_find.IsClosed) UpdateFindCount(); };
        Editor.TextArea.Caret.PositionChanged += (_, _) => { if (!_find.IsClosed) UpdateFindCount(); };

        _projectSearch = new ProjectSearch((FrameworkElement)Content,
            roots: () => [_vm.Root, .. _vm.ExtraFolders],
            // What's in the editor wins over what's saved: unsaved content is searched too.
            unsaved: () => _vm.Documents.Where(d => !d.IsDiff && d.Document is not null)
                .GroupBy(d => d.FullPath, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Document!.Text, StringComparer.OrdinalIgnoreCase),
            open: OpenSearchHit,
            close: HideTerminal);
        SearchHost.Content = _projectSearch.View;
        _projectSearch.QueryChanged += UpdateSearchTab;
        InitFindMarks(); // Ctrl+F's results, marked on the scroll bar
    }

    /// <summary>The «Search» tab only exists when something has been searched or the search panel is open.</summary>
    private void UpdateSearchTab() =>
        SearchTab.Visibility = _projectSearch.HasQuery || (_bottomSearch && TerminalPanel.Visibility == Visibility.Visible)
            ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>The bottom panel with the terminal or with «Search». Terminals stay alive even when not visible.</summary>
    private void ShowBottom(bool search)
    {
        _bottomSearch = search;
        TerminalHost.Visibility = search ? Visibility.Collapsed : Visibility.Visible;
        SearchHost.Visibility = search ? Visibility.Visible : Visibility.Collapsed;
        SearchTab.Tag = search ? "open" : null;
        UpdateSearchTab();
        if (!search) return;
        TerminalPanel.Visibility = Visibility.Visible;
        TerminalTab.Tag = null;
        TerminalTabsBar.Visibility = Visibility.Collapsed;
        TerminalActions.Visibility = Visibility.Collapsed;
    }

    private void SearchTab_Click(object sender, RoutedEventArgs e)
    {
        if (_bottomSearch && TerminalPanel.Visibility == Visibility.Visible) HideTerminal();
        else OpenProjectSearch();
    }

    /// <summary>
    /// Ctrl+F, Ctrl+Shift+F and F4. Returns true if the key was for search. Nothing is touched in the terminal:
    /// there Ctrl+F belongs to the terminal.
    /// </summary>
    private bool HandleSearchKeys(Key key, ModifierKeys mods, bool inTerminal)
    {
        if (inTerminal) return false;
        if (key == Key.F && mods == (ModifierKeys.Control | ModifierKeys.Shift)) { OpenProjectSearch(); return true; }
        if (key == Key.F && mods == ModifierKeys.Control) { OpenFind(); return true; }
        if (key == Key.F4 && _projectSearch.HasResults && mods is ModifierKeys.None or ModifierKeys.Shift)
        {
            _projectSearch.Step(mods == ModifierKeys.Shift ? -1 : +1);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Search in the open file. If the browser or Tools cover it (the AI opens the browser by itself when starting
    /// the app), go back to the file and search in it. Only with no file open is the project searched.
    /// </summary>
    public void OpenFind()
    {
        if (_vm.ActiveDocument is not { IsDiff: false } doc || Editor.Document is null)
        {
            OpenProjectSearch();
            return;
        }
        HideBrowser();
        HideTools();
        // In a .md preview the text is searched.
        if (IsMarkdown(doc) && MdPreviewPanel.Visibility == Visibility.Visible) ToggleMdPreview();
        if (Editor.SelectionLength > 0 && !Editor.SelectedText.Contains('\n')) _find.SearchPattern = Editor.SelectedText;
        _find.Open();
        _find.Reactivate();
        Dispatcher.BeginInvoke(UpdateFindCount, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void MenuFind_Click(object sender, RoutedEventArgs e) => OpenFind();
    private void MenuSearchProject_Click(object sender, RoutedEventArgs e) => OpenProjectSearch();

    public void OpenProjectSearch()
    {
        string? selected = Editor.Document is not null && Editor.SelectionLength > 0 && Editor.IsKeyboardFocusWithin ? Editor.SelectedText : null;
        ShowBottom(search: true);
        _projectSearch.Open(selected);
    }

    /// <summary>Opens a match's file with the match selected and in view.</summary>
    private void OpenSearchHit(SearchHitRow hit)
    {
        NoteJump(hit.Path, hit.Line); // so you can go back (Ctrl+Alt+←)
        // If the file is in a side editor, jump there (not to the main one, which would send it back to its editor
        // without moving the cursor to the line).
        if (Panes.FirstOrDefault(p => p.Terminal is null && p.Docs.Any(d => string.Equals(d.FullPath, hit.Path, StringComparison.OrdinalIgnoreCase))) is { } pane)
        {
            HideTools();
            pane.Activate(pane.Docs.First(d => string.Equals(d.FullPath, hit.Path, StringComparison.OrdinalIgnoreCase)));
            Dispatcher.BeginInvoke(() =>
            {
                var ed = pane.Editor;
                if (ed.Document is not { } pd || hit.Line > pd.LineCount) return;
                var pl = pd.GetLineByNumber(hit.Line);
                int ps = Math.Min(pl.Offset + hit.Column, pl.EndOffset);
                ed.Select(ps, Math.Min(hit.Length, pl.EndOffset - ps));
                ed.ScrollTo(hit.Line, hit.Column);
                ed.TextArea.Caret.BringCaretToView();
                ed.Focus();
            }, System.Windows.Threading.DispatcherPriority.Loaded);
            return;
        }
        HideTools();
        if (_browserOpen) BrowserButton_Click(this, new RoutedEventArgs());
        if (_vm.ActiveDocument?.FullPath is not { } current || !string.Equals(current, hit.Path, StringComparison.OrdinalIgnoreCase))
            _vm.OpenFilePreviewCommand.Execute(new FileNode(System.IO.Path.GetFileName(hit.Path), hit.Path, false)); // in passing: F4 doesn't fill the bar
        // The editor switches document when binding: select afterwards.
        Dispatcher.BeginInvoke(() =>
        {
            if (IsMarkdown(_vm.ActiveDocument) && MdPreviewPanel.Visibility == Visibility.Visible) ToggleMdPreview();
            if (Editor.Document is not { } d || hit.Line > d.LineCount) return;
            if (!string.Equals(_vm.ActiveDocument?.FullPath, hit.Path, StringComparison.OrdinalIgnoreCase)) return; // couldn't be opened
            var line = d.GetLineByNumber(hit.Line);
            int start = Math.Min(line.Offset + hit.Column, line.EndOffset);
            Editor.Select(start, Math.Min(hit.Length, line.EndOffset - start));
            Editor.ScrollTo(hit.Line, hit.Column);
            Editor.TextArea.Caret.BringCaretToView();
            Editor.Focus();
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>«3 of 17» in the file search box (or «No results»).</summary>
    private void UpdateFindCount()
    {
        _findCount ??= _find.Template?.FindName("CountText", _find) as TextBlock;
        if (_findCount is null || Editor.Document is null) return;
        var pattern = _find.SearchPattern;
        if (string.IsNullOrEmpty(pattern)) { _findCount.Text = ""; SetFindMarks([], -1); return; }
        try
        {
            var rx = _find.UseRegex ? pattern : Regex.Escape(pattern);
            if (_find.WholeWords) rx = $@"\b{rx}\b";
            var matches = Regex.Matches(Editor.Document.Text, rx,
                (_find.MatchCase ? RegexOptions.None : RegexOptions.IgnoreCase) | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(150));
            int total = matches.Count;
            if (total == 0) { _findCount.Text = Loc.T("No results"); SetFindMarks([], -1); return; }
            int at = Editor.SelectionLength > 0 ? Editor.SelectionStart : Editor.CaretOffset;
            int index = 0;
            for (int i = 0; i < total; i++) if (matches[i].Index <= at) index = i + 1;
            _findCount.Text = total > 9999 ? Loc.T("more than 9999") : Loc.F("{0} of {1}", Math.Max(1, index), total);
            SetFindMarks([.. matches.Select(m => m.Index)], Math.Max(1, index) - 1);
        }
        catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException) { _findCount.Text = Loc.T("Invalid expression"); SetFindMarks([], -1); }
    }

#if DEBUG
    // ── For Services/DevHook (development only): test searches without touching the screen ──

    internal void DevOpen(string path, int line)
    {
        Activate();
        var full = System.IO.Path.IsPathRooted(path) ? path : System.IO.Path.Combine(_vm.Root, path);
        OpenSearchHit(new SearchHitRow { Path = full, Line = Math.Max(1, line), Column = 0, Length = 0, Before = "", Match = "", After = "" });
    }

    internal void DevFind(string text)
    {
        Activate();
        OpenFind();
        if (text.Length > 0) _find.SearchPattern = text;
    }

    internal void DevSearchProject(string text)
    {
        Activate();
        ShowBottom(search: true);
        _projectSearch.Open(text);
    }

    internal void DevAgentError(string raw) => _vm.DevAgentError(raw);
    internal void DevPin() => _vm.TogglePinCommand.Execute(null);
    internal void DevSend(string text) { _vm.Input = text; _vm.SendCommand.Execute(null); }
    internal IEnumerable<string> DevChat(int n) => _vm.Chat.TakeLast(n).Select(m => m switch
    {
        ChatMessage c => $"[{c.Role}] {c.Text}",
        ActivityGroup g => "[activity] " + string.Join(" | ", g.Items),
        _ => "[" + m.GetType().Name + "]",
    });
    internal bool DevBusy => _vm.IsBusy;
    internal void DevMode(string m) => _vm.Mode = _vm.Permissions.First(p => p.Mode.ToString().Equals(m, StringComparison.OrdinalIgnoreCase));

    internal void DevClosePopups()
    {
        _palette.Close();
        if (!_find.IsClosed) _find.Close();
        LspOfferDismiss_Click(this, new RoutedEventArgs());
    }
#endif

    /// <summary>AvalonEdit's search box texts, in the interface language.</summary>
    private sealed class SpanishSearch : ICSharpCode.AvalonEdit.Search.Localization
    {
        public override string MatchCaseText => Loc.T("Match case");
        public override string MatchWholeWordsText => Loc.T("Whole words only");
        public override string UseRegexText => Loc.T("Regular expression");
        public override string FindNextText => Loc.T("Next (F3)");
        public override string FindPreviousText => Loc.T("Previous (Shift+F3)");
        public override string ErrorText => Loc.T("Error: ");
        public override string NoMatchesFoundText => Loc.T("Not found");
    }
}
