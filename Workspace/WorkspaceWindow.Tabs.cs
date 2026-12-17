using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Boo.Workspace;

/// <summary>
/// The tab bar: the wheel scrolls it (no bar to drag), the active one is always visible, middle click closes,
/// double click pins the preview, right-click menu, Ctrl+Tab by recent use, Ctrl+PgUp/PgDn and Ctrl+1…9.
/// Also, each tab remembers where the cursor was.
/// </summary>
public partial class WorkspaceWindow
{
    private EditorDocument? _shownDoc;

    private void InitTabs()
    {
        // Views receive focus (without a box) so Alt+←/→ keep working from them.
        ToolsPanel.Focusable = BrowserPanel.Focusable = true;
        ToolsPanel.FocusVisualStyle = BrowserPanel.FocusVisualStyle = null;
        // Each tab's cursor and scroll: when coming back to it, at the same spot.
        Editor.TextArea.Caret.PositionChanged += (_, _) =>
        {
            if (_shownDoc is { } d && d.Document == Editor.Document) d.CaretOffset = Editor.CaretOffset;
        };
        Editor.TextArea.TextView.ScrollOffsetChanged += (_, _) =>
        {
            if (_shownDoc is { } d && d.Document == Editor.Document) d.ScrollY = Editor.VerticalOffset;
        };
        // Double click in the tree: the file stays open (single click opens it in passing, as a preview).
        FileTree.MouseDoubleClick += (_, e) =>
        {
            if ((e.OriginalSource as FrameworkElement)?.DataContext is FileNode { IsDirectory: false } node)
            {
                _vm.OpenFileCommand.Execute(node);
                e.Handled = true;
            }
        };
    }

    /// <summary>On switching tab: the cursor goes back to its place and the tab is scrolled into view.</summary>
    private void OnTabShown(EditorDocument? doc)
    {
        _shownDoc = null;
        if (doc is null) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_vm.ActiveDocument != doc) return;
            if (!doc.IsDiff && Editor.Document is { } text && text == doc.Document)
            {
                if (doc.CaretOffset > 0 && doc.CaretOffset <= text.TextLength) Editor.CaretOffset = doc.CaretOffset;
                if (doc.ScrollY > 0) Editor.ScrollToVerticalOffset(doc.ScrollY);
                _shownDoc = doc;
            }
            if (TabList.ItemContainerGenerator.ContainerFromItem(doc) is FrameworkElement tab)
                tab.BringIntoView(new Rect(-40, 0, tab.ActualWidth + 80, tab.ActualHeight)); // and a bit of the neighbours
            UpdateTabOverflow();
        }, DispatcherPriority.Loaded);
    }

    // ───── Tools ← Code → Browser (Alt+← / Alt+→) ─────

    private enum View { Tools, Code, Browser }

    private View CurrentView => _browserOpen ? View.Browser : (_toolsOpen || _vm.ActiveDocument is null) ? View.Tools : View.Code;

    /// <summary>
    /// Move between the three centre views, in this order: Tools, the code and the browser.
    /// With no file open, the code is skipped.
    /// </summary>
    public void StepView(int step)
    {
        var order = _vm.ActiveDocument is null ? new[] { View.Tools, View.Browser } : new[] { View.Tools, View.Code, View.Browser };
        int i = Array.IndexOf(order, CurrentView);
        int next = Math.Clamp(i + step, 0, order.Length - 1);
        if (next == i) { System.Media.SystemSounds.Beep.Play(); return; }
        switch (order[next])
        {
            case View.Tools:
                _browserOpen = false;
                _toolsOpen = _vm.ActiveDocument is not null;
                UpdateToolsVisibility();
                Keyboard.Focus(ToolsPanel);
                break;
            case View.Code:
                _browserOpen = _toolsOpen = false;
                UpdateToolsVisibility();
                if (_vm.ActiveDocument is { IsDiff: false }) Editor.Focus();
                break;
            case View.Browser:
                OpenBrowser();
                Keyboard.Focus(BrowserPanel); // focus out of the page: that way Alt+← still reaches BooSight
                break;
        }
    }

    private bool InTerminal() => Keyboard.FocusedElement is DependencyObject d
        && (IsInside(d, TerminalHost) || _paneTerminals.Keys.Any(p => p.Terminal is { } t && IsInside(d, t)));

    // ───── Mouse ─────

    private ScrollViewer? TabScroll => FindChild<ScrollViewer>(TabList);

    /// <summary>The wheel moves the tabs sideways (with or without Shift), in pixels.</summary>
    private void Tabs_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (TabScroll is not { ScrollableWidth: > 0 } sv) return;
        sv.ScrollToHorizontalOffset(sv.HorizontalOffset - e.Delta * 0.6);
        e.Handled = true;
    }

    private EditorDocument? TabOf(object source) =>
        ItemsControl.ContainerFromElement(TabList, source as DependencyObject) is ListBoxItem item ? item.DataContext as EditorDocument : null;

    private void Tabs_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle && TabOf(e.OriginalSource) is not null) e.Handled = true; // no auto-scroll
    }

    /// <summary>Middle click: closes that tab (like in any editor or browser).</summary>
    private void Tabs_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle || TabOf(e.OriginalSource) is not { IsPinned: false } doc) return; // a pinned one isn't closed by accident
        _vm.CloseDocumentCommand.Execute(doc);
        e.Handled = true;
    }

    /// <summary>Double click on a preview tab: it stays open.</summary>
    private void Tabs_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (TabOf(e.OriginalSource) is { IsPreview: true } doc) doc.IsPreview = false;
    }

    private void Tabs_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && TabList.SelectedItem is EditorDocument doc)
        {
            _vm.CloseDocumentCommand.Execute(doc);
            e.Handled = true;
        }
    }

    private void Tabs_ScrollChanged(object sender, ScrollChangedEventArgs e) => UpdateTabOverflow();
    private void Tabs_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateTabOverflow();
        // When the width changes (narrower window, side panel, split editor) the active tab isn't left cut off
        if (e.WidthChanged && _vm.ActiveDocument is { } doc)
            Dispatcher.BeginInvoke(() =>
            {
                if (_vm.ActiveDocument == doc && TabList.ItemContainerGenerator.ContainerFromItem(doc) is FrameworkElement tab)
                    tab.BringIntoView(new Rect(-40, 0, tab.ActualWidth + 80, tab.ActualHeight));
                UpdateTabOverflow();
            }, DispatcherPriority.Loaded);
    }

    /// <summary>How many tabs don't fit: said in the number pill (click: the list of all).</summary>
    private void UpdateTabOverflow()
    {
        if (TabScroll is not { } sv) return;
        int hidden = 0;
        foreach (var d in _vm.Documents)
        {
            if (TabList.ItemContainerGenerator.ContainerFromItem(d) is not FrameworkElement c || !c.IsVisible) continue;
            var r = c.TransformToAncestor(sv).TransformBounds(new Rect(c.RenderSize));
            if (r.Right > sv.ViewportWidth + 1 || r.Left < -1) hidden++;
        }
        FileSearchButton.ToolTip = hidden > 0
            ? Loc.F("{0} open files; {1} {2} in the bar (mouse wheel to see them). Click: the list (Ctrl+Alt+↓)", _vm.Documents.Count, hidden, (hidden == 1 ? Loc.T("doesn't fit") : Loc.T("don't fit")))
            : Loc.T("Open files: search among them (Ctrl+Alt+↓)");
        FileSearchButton.Tag = hidden > 0 ? "overflow" : null;
    }

    // ───── Right-click menu ─────

    private void TabMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu || menu.DataContext is not EditorDocument doc) return;
        int i = _vm.Documents.IndexOf(doc);
        foreach (var item in menu.Items.OfType<MenuItem>().Where(m => m.Tag as string == "pin")) item.Header = doc.IsPinned ? Loc.T("Unpin") : Loc.T("Pin");
        foreach (var item in menu.Items.OfType<MenuItem>())
            item.IsEnabled = item.Tag switch
            {
                "others" => _vm.Documents.Count > 1,
                "right" => i >= 0 && i < _vm.Documents.Count - 1,
                "saved" => _vm.Documents.Any(d => !d.IsDirty),
                "keep" => doc.IsPreview,
                "pin" => true,
                "path" or "relpath" or "explorer" => true,
                _ => true,
            };
    }

    private void TabMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string action } item || item.DataContext is not EditorDocument doc) return;
        switch (action)
        {
            case "close": _vm.CloseDocumentCommand.Execute(doc); break;
            case "others": _vm.CloseOthersCommand.Execute(doc); break;
            case "right": _vm.CloseToRightCommand.Execute(doc); break;
            case "saved": _vm.CloseSavedCommand.Execute(null); break;
            case "all": _vm.CloseAllCommand.Execute(null); break;
            case "keep": doc.IsPreview = false; break;
            case "pin": _vm.TogglePinCommand.Execute(doc); break;
            case "reopen": _vm.ReopenClosedCommand.Execute(null); break;
            case "splitRight": OpenSplit(doc, SplitSide.Right); break;
            case "splitDown": OpenSplit(doc, SplitSide.Bottom); break;
            case "path": TryCopyText(doc.FullPath); break;
            case "relpath": TryCopyText(System.IO.Path.GetRelativePath(_vm.Root, doc.FullPath).Replace('\\', '/')); break;
            case "explorer":
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{doc.FullPath}\"") { UseShellExecute = true }); }
                catch (Exception ex) { Services.Troubles.Report(Services.Doctor.Failed(Loc.T("Couldn't open File Explorer"), ex)); }
                break;
        }
    }

    private static void TryCopyText(string text)
    {
        try { Clipboard.SetText(text); } catch (System.Runtime.InteropServices.COMException) { /* portapapeles ocupado */ }
    }

    // ───── Ctrl+Tab: by recent use (when Ctrl is released, that one becomes the last used) ─────

    private List<EditorDocument>? _switchList;
    private int _switchIndex;

    private bool HandleTabSwitch(KeyEventArgs e)
    {
        if (e.Key != Key.Tab || !Keyboard.Modifiers.HasFlag(ModifierKeys.Control) || InTerminal() || _vm.Documents.Count < 2) return false;
        if (_switchList is null)
        {
            _switchList = _vm.RecentDocuments.ToList();
            _switchIndex = 0;
            _vm.SuspendRecent = true;
        }
        int step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1;
        _switchIndex = ((_switchIndex + step) % _switchList.Count + _switchList.Count) % _switchList.Count;
        _vm.ActiveDocument = _switchList[_switchIndex];
        e.Handled = true;
        return true;
    }

    protected override void OnPreviewKeyUp(KeyEventArgs e)
    {
        if (_switchList is not null && e.Key is Key.LeftCtrl or Key.RightCtrl)
        {
            _vm.SuspendRecent = false;
            // The chosen one may be in a side editor: focus goes there (not to the main one).
            var chosen = _switchList.Count > 0 ? _switchList[Math.Clamp(_switchIndex, 0, _switchList.Count - 1)] : _vm.ActiveDocument;
            _switchList = null;
            _vm.TouchRecent(chosen);
            if (chosen is { IsInPane: true } && Panes.FirstOrDefault(p => p.Docs.Contains(chosen)) is { } pane) pane.Editor.Focus();
            else if (_vm.ActiveDocument is { IsDiff: false }) Editor.Focus();
        }
        base.OnPreviewKeyUp(e);
    }

    private static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T found) return found;
            if (FindChild<T>(child) is { } deeper) return deeper;
        }
        return null;
    }
}
