using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Boo.Workspace;

/// <summary>
/// Go back to where you were (Ctrl+Alt+← / Ctrl+Alt+→, the ← → buttons at the top or the mouse's side buttons), as in
/// Visual Studio and VS Code. Recorded every time you switch file and on every big jump within the same one (F12, a
/// search, an error). Right click on ← or → shows the latest places to jump straight to one.
/// </summary>
public partial class WorkspaceWindow
{
    private sealed record NavPlace(string Path, int Line, int Column);

    private const int NavMax = 30;
    private readonly List<NavPlace> _navBack = [];
    private readonly List<NavPlace> _navForward = [];
    private readonly Dictionary<string, (int Line, int Column)> _caretByDoc = new(StringComparer.OrdinalIgnoreCase);
    private string? _navCurrentPath;
    private bool _navigating;

    private void InitNavHistory()
    {
        Editor.TextArea.Caret.PositionChanged += (_, _) =>
        {
            if (_vm.ActiveDocument is { IsDiff: false } d && ReferenceEquals(Editor.Document, d.Document))
                _caretByDoc[d.FullPath] = (Editor.TextArea.Caret.Line, Editor.TextArea.Caret.Column);
        };
        _navCurrentPath = _vm.ActiveDocument is { IsDiff: false } first ? first.FullPath : null;
        _vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(WorkspaceViewModel.ActiveDocument)) OnNavDocumentChanged(); };
        // The mouse's side buttons (back / forward).
        PreviewMouseDown += (_, e) =>
        {
            if (e.ChangedButton is MouseButton.XButton1 or MouseButton.XButton2 && !InTerminal())
            {
                NavGo(e.ChangedButton == MouseButton.XButton1, 1);
                e.Handled = true;
            }
        };
        NavBackButton.ContextMenuOpening += (_, e) => { if (!FillNavMenu(NavBackButton, back: true)) e.Handled = true; };
        NavForwardButton.ContextMenuOpening += (_, e) => { if (!FillNavMenu(NavForwardButton, back: false)) e.Handled = true; };
        UpdateNavButtons();
    }

    private void OnNavDocumentChanged()
    {
        var now = _vm.ActiveDocument is { IsDiff: false } d ? d.FullPath : null;
        if (now is null) return; // a diff or nothing: doesn't count as a place
        var prev = _navCurrentPath;
        _navCurrentPath = now;
        if (_navigating || prev is null || string.Equals(prev, now, StringComparison.OrdinalIgnoreCase)) { UpdateNavButtons(); return; }
        Remember(PlaceOf(prev));
    }

    /// <summary>A jump within the same file (F12, search, an error): if it's far, where you came from is recorded.</summary>
    private void NoteJump(string path, int line)
    {
        if (_navigating || _vm.ActiveDocument is not { IsDiff: false } d || !string.Equals(d.FullPath, path, StringComparison.OrdinalIgnoreCase)) return;
        int here = Editor.TextArea.Caret.Line;
        if (Math.Abs(here - line) < 6) return;
        Remember(new NavPlace(d.FullPath, here, Editor.TextArea.Caret.Column));
    }

    private void Remember(NavPlace place)
    {
        if (_navBack.Count > 0 && _navBack[^1] is var last && string.Equals(last.Path, place.Path, StringComparison.OrdinalIgnoreCase) && Math.Abs(last.Line - place.Line) < 6)
            _navBack[^1] = place;
        else _navBack.Add(place);
        if (_navBack.Count > NavMax) _navBack.RemoveAt(0);
        _navForward.Clear(); // going to a new place clears «forward», as in a browser
        UpdateNavButtons();
    }

    private NavPlace PlaceOf(string path) =>
        _caretByDoc.TryGetValue(path, out var c) ? new NavPlace(path, c.Line, c.Column) : new NavPlace(path, 1, 1);

    private NavPlace? CurrentPlace() =>
        _vm.ActiveDocument is { IsDiff: false } d ? new NavPlace(d.FullPath, Editor.TextArea.Caret.Line, Editor.TextArea.Caret.Column) : null;

    /// <summary>Back (or forward) <paramref name="steps"/> places.</summary>
    private void NavGo(bool back, int steps)
    {
        var from = back ? _navBack : _navForward;
        var to = back ? _navForward : _navBack;
        from.RemoveAll(p => !File.Exists(p.Path)); // files deleted since then
        if (from.Count == 0 || steps < 1) { UpdateNavButtons(); return; }
        steps = Math.Min(steps, from.Count);
        if (CurrentPlace() is { } cur) to.Add(cur);
        // The skipped places move to the other side (so you can go back to them).
        for (int i = 0; i < steps - 1; i++) { to.Add(from[^1]); from.RemoveAt(from.Count - 1); }
        var target = from[^1];
        from.RemoveAt(from.Count - 1);
        _navigating = true;
        try
        {
            OpenSearchHit(new SearchHitRow
            {
                Path = target.Path, Line = target.Line, Column = Math.Max(0, target.Column - 1), Length = 0, Before = "", Match = "", After = "",
            });
        }
        catch (Exception ex) { Services.BooLog.Error("go back", ex); }
        Dispatcher.BeginInvoke(() =>
        {
            _navigating = false;
            if (_vm.ActiveDocument is { IsDiff: false } d) _navCurrentPath = d.FullPath;
            UpdateNavButtons();
        }, DispatcherPriority.ContextIdle);
    }

    private void NavBack_Click(object sender, RoutedEventArgs e) => NavGo(back: true, 1);
    private void NavForward_Click(object sender, RoutedEventArgs e) => NavGo(back: false, 1);

    private void UpdateNavButtons()
    {
        if (NavBackButton is null) return;
        NavBackButton.IsEnabled = _navBack.Count > 0;
        NavForwardButton.IsEnabled = _navForward.Count > 0;
        NavBackButton.Opacity = NavBackButton.IsEnabled ? 1 : 0.35;
        NavForwardButton.Opacity = NavForwardButton.IsEnabled ? 1 : 0.35;
        NavBackButton.ToolTip = _navBack.Count > 0
            ? Loc.F("Back to {0} (Ctrl+Alt+←) · right-click: recent places", Describe(_navBack[^1]))
            : Loc.T("Go back to where you were (Ctrl+Alt+←)");
        NavForwardButton.ToolTip = _navForward.Count > 0
            ? Loc.F("Go to {0} (Ctrl+Alt+→)", Describe(_navForward[^1]))
            : Loc.T("Go forward (Ctrl+Alt+→)");
    }

    private static string Describe(NavPlace p) => $"{Path.GetFileName(p.Path)}:{p.Line}";

    /// <summary>Right click: the latest places (most recent on top) to jump straight to.</summary>
    private bool FillNavMenu(Button button, bool back)
    {
        var list = back ? _navBack : _navForward;
        if (list.Count == 0) return false;
        var menu = button.ContextMenu ??= new ContextMenu();
        menu.Items.Clear();
        for (int i = list.Count - 1, step = 1; i >= 0 && step <= 10; i--, step++)
        {
            var p = list[i];
            var rel = _vm.RootOf(p.Path) is { } root ? Path.GetRelativePath(root, Path.GetDirectoryName(p.Path)!) : Path.GetDirectoryName(p.Path);
            int steps = step;
            var item = new MenuItem
            {
                Header = $"{Path.GetFileName(p.Path)}   ·   {Loc.F("line {0}", p.Line)}" + (rel is null or "." ? "" : $"   ·   {rel}"),
            };
            item.Click += (_, _) => NavGo(back, steps);
            menu.Items.Add(item);
        }
        return true;
    }

#if DEBUG
    internal string DevNav(string what)
    {
        switch (what)
        {
            case "back": NavGo(true, 1); break;
            case "forward": NavGo(false, 1); break;
        }
        return $"back [{string.Join(" ← ", _navBack.AsEnumerable().Reverse().Select(Describe))}] · forward [{string.Join(", ", _navForward.AsEnumerable().Reverse().Select(Describe))}] · now {(CurrentPlace() is { } c ? Describe(c) : "-")}";
    }
#endif
}
