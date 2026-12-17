using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Boo.Workspace;

public enum SplitSide { Right, Bottom }

/// <summary>
/// Up to four editors at once, like in VS Code: each with its tabs. The split button (at the end of each tab
/// bar) moves the active tab to a new editor on the right (with Shift, below). Dragging a tab: onto the
/// centre of an editor moves it there; onto its right or bottom edge, splits it to that side. Before dropping, where it will land
/// is highlighted. Each file is in a single editor; an editor left without tabs closes.
/// The slots: 0 the main one (top left), 1 top right, 2 bottom left, 3 bottom right.
/// </summary>
public partial class WorkspaceWindow
{
    private const string DocFormat = "BooSight.EditorDocument";
    private const string NodeFormat = "BooSight.FileNode";

    private readonly EditorPane?[] _cells = new EditorPane?[4];
    private IEnumerable<EditorPane> Panes => _cells.OfType<EditorPane>();
    private readonly GridSplitter _vSplit = new() { Width = 8, Background = Brushes.Transparent, HorizontalAlignment = HorizontalAlignment.Stretch, ResizeDirection = GridResizeDirection.Columns, ResizeBehavior = GridResizeBehavior.PreviousAndNext, Focusable = false, Cursor = Cursors.SizeWE };
    private readonly GridSplitter _hSplit = new() { Height = 8, Background = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Stretch, HorizontalAlignment = HorizontalAlignment.Stretch, ResizeDirection = GridResizeDirection.Rows, ResizeBehavior = GridResizeBehavior.PreviousAndNext, Focusable = false, Cursor = Cursors.SizeNS };
    private Point _dragStart;
    private object? _dragItem;
    private enum Edge { Center, Right, Bottom }
    private (int Group, Edge Edge)? _target;
    private EditorDocument? _lastMainDoc;

    private void InitSplit()
    {
        var host = EditorSplitHost;
        for (int i = 0; i < 3; i++)
        {
            host.ColumnDefinitions.Add(new ColumnDefinition());
            host.RowDefinitions.Add(new RowDefinition());
        }
        host.Children.Add(_vSplit);
        host.Children.Add(_hSplit);

        // The main one's tabs don't show files that are in another editor.
        var tabs = new ListCollectionView(_vm.Documents) { IsLiveFiltering = true, Filter = o => o is EditorDocument { IsInPane: false } };
        tabs.LiveFilteringProperties.Add(nameof(EditorDocument.IsInPane));
        TabList.ItemsSource = tabs;

        TabList.PreviewMouseLeftButtonDown += (_, e) =>
        {
            _dragStart = e.GetPosition(this);
            _dragItem = FindUp<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is EditorDocument { IsDiff: false } d ? d : null;
        };
        TabList.PreviewMouseMove += Drag_PreviewMouseMove;
        FileTree.PreviewMouseLeftButtonDown += (_, e) =>
        {
            _dragStart = e.GetPosition(this);
            _dragItem = FindUp<TreeViewItem>(e.OriginalSource as DependencyObject)?.DataContext is FileNode { IsDirectory: false, IsPending: false, IsEditing: false } n ? n : null;
        };
        FileTree.PreviewMouseMove += Drag_PreviewMouseMove;

        host.PreviewDragEnter += Split_DragOver;
        host.PreviewDragOver += Split_DragOver;
        host.PreviewDragLeave += (_, e) =>
        {
            var p = e.GetPosition(host);
            if (p.X <= 0 || p.Y <= 0 || p.X >= host.ActualWidth || p.Y >= host.ActualHeight) EndDragLook();
        };
        host.PreviewDrop += Split_Drop;

        // Tabs that close or get renamed: the editors follow them.
        _vm.Documents.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Replace && e.OldItems?[0] is EditorDocument oldDoc && e.NewItems?[0] is EditorDocument newDoc)
                foreach (var p in Panes.Where(p => p.Docs.Contains(oldDoc)).ToList()) p.Replace(oldDoc, newDoc);
            foreach (var p in Panes.ToList())
            {
                foreach (var d in p.Docs.Where(d => !_vm.Documents.Contains(d)).ToList()) p.Remove(d);
                if (p.Document is null) p.FillChips();
            }
        };
        // If something asks to show in the main one a file that's in another editor (opening it from the tree, Ctrl+Tab…), go to that one.
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(WorkspaceViewModel.ActiveDocument)) return;
            if (_vm.ActiveDocument is { IsInPane: true } inPane)
            {
                var pane = Panes.FirstOrDefault(p => p.Docs.Contains(inPane));
                var back = _lastMainDoc is { IsInPane: false } l && _vm.Documents.Contains(l) ? l : _vm.RecentDocuments.FirstOrDefault(d => !d.IsInPane);
                Dispatcher.BeginInvoke(() =>
                {
                    _vm.ActiveDocument = back;
                    if (pane is not null) { pane.Activate(inPane); pane.Editor.Focus(); }
                });
            }
            else
            {
                _lastMainDoc = _vm.ActiveDocument;
                Dispatcher.BeginInvoke(FreshMainHighlighting, System.Windows.Threading.DispatcherPriority.Loaded);
            }
        };
        MainFrame.IsKeyboardFocusWithinChanged += (_, e) => { if ((bool)e.NewValue) { _activeGroup = 0; UpdateFrames(); } };
        LayoutGroups();
    }

    /// <summary>
    /// With an editor at the top right, the top row is split like the editors: the main one's tabs above
    /// it and the right one's above its own (at the same height, with no gaps).
    /// </summary>
    private void FitMainTabs()
    {
        // With several editors, the main one's tabs move down into its frame (like the others'): they no longer mix
        // at the top with another editor's. With just one, they go back to the top row.
        bool split = Panes.Any();
        var cols = TabsRowGrid.ColumnDefinitions;
        cols[0].Width = new GridLength(1, GridUnitType.Star);
        cols[1].Width = new GridLength(0);
        TopRightTabs.Child = null;
        if (split && MainTabsRow.Parent != MainPaneHeader)
        {
            TabsRowGrid.Children.Remove(MainTabsRow);
            MainPaneHeader.Child = MainTabsRow;
            MainPaneHeader.Padding = new Thickness(6, 5, 4, 5);
            MainPaneHeader.BorderThickness = new Thickness(0, 0, 0, 1);
            MainPaneHeader.SetResourceReference(Border.BorderBrushProperty, "Line");
            MainPaneHeader.Visibility = Visibility.Visible;
        }
        else if (!split && MainTabsRow.Parent == MainPaneHeader)
        {
            MainPaneHeader.Child = null;
            MainPaneHeader.Visibility = Visibility.Collapsed;
            Grid.SetColumn(MainTabsRow, 0);
            TabsRowGrid.Children.Insert(0, MainTabsRow);
        }
    }

    // ───── Each editor's frames ─────

    private readonly Dictionary<EditorPane, Border> _frames = [];
    private int _activeGroup;

    private FrameworkElement FrameOf(int group) => group == 0 ? MainFrame : _frames[_cells[group]!];

    /// <summary>
    /// With two or more editors, each in its rounded frame; the one with focus (where you type) with the
    /// accent-coloured border. With just one, no frame (as always).
    /// </summary>
    private void UpdateFrames()
    {
        bool split = Panes.Any();
        if (_activeGroup > 0 && _cells[_activeGroup] is null) _activeGroup = 0;
        void Look(Border f, bool active)
        {
            f.CornerRadius = new CornerRadius(split ? 12 : 0);
            f.BorderThickness = new Thickness(split ? (active ? 1.6 : 1) : 0);
            f.Padding = new Thickness(split ? 3 : 0);
            f.SetResourceReference(Border.BorderBrushProperty, active ? "AccentHoverLine" : "Line");
            f.SetResourceReference(Border.BackgroundProperty, "CodeBg");
        }
        Look(MainFrame, _activeGroup == 0);
        foreach (var (pane, frame) in _frames) Look(frame, GroupOf(pane) == _activeGroup);
    }

    /// <summary>The editors button menu: split right or down, close this one, back to a single one.</summary>
    private void ShowSplitMenu(int group, Button anchor)
    {
        bool room = _cells.Skip(1).Any(c => c is null);
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        MenuItem Item(string text, string? hint, bool enabled, Action run)
        {
            var mi = new MenuItem { Header = text, IsEnabled = enabled, InputGestureText = hint ?? "" };
            mi.Click += (_, _) => run();
            return mi;
        }
        string where = DocsOf(group).Count >= 2 ? Loc.T("the active tab moves to the new one") : Loc.T("the new one starts empty");
        menu.Items.Add(Item(Loc.T("Split right"), where, room, () => SplitFrom(group, false)));
        menu.Items.Add(Item(Loc.T("Split down"), where, room, () => SplitFrom(group, true)));
        // The terminal goes in a new editor (the second, third or fourth), never in the main one.
        menu.Items.Add(new Separator());
        menu.Items.Add(Item(Loc.T("Terminal on the right"), Loc.T("the one from the bottom panel, with whatever it's running"), room, () => TerminalToSplit(group, false)));
        menu.Items.Add(Item(Loc.T("Terminal below"), null, room, () => TerminalToSplit(group, true)));
        if (!room) menu.Items.Add(new MenuItem { Header = Loc.T("There are already four editors: close one to split again"), IsEnabled = false });
        if (group > 0 || Panes.Any())
        {
            menu.Items.Add(new Separator());
            if (group > 0 && _cells[group] is { } pane)
                menu.Items.Add(Item(Loc.T("Close this editor"), Loc.T("its files go back to the main one"), true, () => ClosePane(pane)));
            menu.Items.Add(Item(Loc.T("Back to a single editor"), null, true, () => { foreach (var p in Panes.ToList()) ClosePane(p); }));
        }
        menu.IsOpen = true;
    }

    /// <summary>
    /// Fresh syntax colours for the file just placed in the main editor. The document and the colours
    /// arrive through two different bindings: going from a .sh to a .cs, the .cs was coloured for a moment with the .sh's rules
    /// and AvalonEdit kept parts of that first pass (half-uncoloured lines). It's recoloured from scratch.
    /// </summary>
    private void FreshMainHighlighting()
    {
        var h = Editor.SyntaxHighlighting;
        if (h is null) return;
        Editor.SetCurrentValue(ICSharpCode.AvalonEdit.TextEditor.SyntaxHighlightingProperty, null);
        Editor.SetCurrentValue(ICSharpCode.AvalonEdit.TextEditor.SyntaxHighlightingProperty, h);
    }

    // ───────────── The slots ─────────────

    /// <summary>Lays out the editors by which slots exist. Without the top-right one, the main one takes the full width, etc.</summary>
    private void LayoutGroups()
    {
        // Only bottom right: it moves up to top right (two in columns).
        if (_cells[3] is { } only && _cells[1] is null && _cells[2] is null) { _cells[1] = only; _cells[3] = null; }
        bool tr = _cells[1] is not null, bl = _cells[2] is not null, br = _cells[3] is not null;
        bool cols = tr || br, rows = bl || br;
        var host = EditorSplitHost;
        host.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
        host.ColumnDefinitions[1].Width = new GridLength(cols ? 8 : 0);
        host.ColumnDefinitions[2].Width = cols ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        host.RowDefinitions[0].Height = new GridLength(1, GridUnitType.Star);
        host.RowDefinitions[1].Height = new GridLength(rows ? 8 : 0);
        host.RowDefinitions[2].Height = rows ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        host.ColumnDefinitions[0].MinWidth = host.ColumnDefinitions[2].MinWidth = cols ? 180 : 0;
        host.RowDefinitions[0].MinHeight = host.RowDefinitions[2].MinHeight = rows ? 110 : 0;

        static void Put(UIElement el, int row, int col, int rowSpan = 1, int colSpan = 1)
        {
            Grid.SetRow(el, row); Grid.SetColumn(el, col); Grid.SetRowSpan(el, rowSpan); Grid.SetColumnSpan(el, colSpan);
        }
        Put(MainFrame, 0, 0, bl ? 1 : 3, tr ? 1 : 3);
        if (_cells[1] is not null) Put(FrameOf(1), 0, 2, br ? 1 : 3);
        if (_cells[2] is not null) Put(FrameOf(2), 2, 0, 1, br || tr ? 1 : 3);
        if (_cells[3] is not null) Put(FrameOf(3), 2, 2);

        _vSplit.Visibility = cols ? Visibility.Visible : Visibility.Collapsed;
        if (tr) Put(_vSplit, 0, 1, 3); else Put(_vSplit, 2, 1);
        _hSplit.Visibility = rows ? Visibility.Visible : Visibility.Collapsed;
        if (bl && br) Put(_hSplit, 1, 0, 1, 3);
        else if (bl) Put(_hSplit, 1, 0, 1, tr ? 1 : 3);
        else Put(_hSplit, 1, 2);
        Put(SplitDropHint, 0, 0, 3, 3);

        foreach (var p in Panes) p.DropHeader();
        FitMainTabs();
        UpdateFrames();

        // With four editors, no more splitting.
        bool room = _cells.Skip(1).Any(c => c is null);
        foreach (var b in Panes.Select(p => p.SplitBtn).Append(MainSplitButton))
        {
            b.ToolTip = room ? Loc.T("Editors: split right or down (up to four), close") : Loc.T("Editors: there are already four; you can close one from here");
        }
    }

    private EditorPane NewPane(int cell)
    {
        var pane = new EditorPane { OpenDocuments = () => _vm.RecentDocuments.Where(d => !d.IsInPane) };
        pane.CloseRequested += ClosePane;
        pane.MenuRequested += (p, b) => ShowSplitMenu(GroupOf(p), b);
        pane.SplitRequested += (p, down) => SplitFrom(GroupOf(p), down);
        pane.CloseTabRequested += (_, d) => _vm.CloseDocumentCommand.Execute(d);
        pane.BringRequested += (p, d) => MoveTo(d, GroupOf(p));
        pane.Emptied += p => Dispatcher.BeginInvoke(() => { if (p.Docs.Count == 0 && GroupOf(p) > 0) RemovePane(p); });
        pane.TabPressed += (_, d, e) => { _dragStart = e.GetPosition(this); _dragItem = d; };
        pane.Header.PreviewMouseMove += Drag_PreviewMouseMove;
        pane.CopyLook(Editor);
        var assist = Attach(pane.Editor, () => pane.Document is { IsDiff: false } d ? d.FullPath : null);
        // Autocompletion in the side editors too
        var completion = new Completion.CompletionController(pane.Editor, _vm.Lsp, _vm.Words);
        pane.DocumentShown += p => completion.SetDocument(p.Document is { IsDiff: false } d ? d.FullPath : null,
                                                           p.Document is { IsDiff: false } dd ? Completion.Languages.Detect(dd.FullPath) : null);
        assist.Busy = () => completion.IsOpen;
        _cells[cell] = pane;
        var frame = new Border { Child = pane, ClipToBounds = false };
        frame.IsKeyboardFocusWithinChanged += (_, e) => { if ((bool)e.NewValue && GroupOf(pane) > 0) { _activeGroup = GroupOf(pane); UpdateFrames(); } };
        _frames[pane] = frame;
        EditorSplitHost.Children.Add(frame);
        return pane;
    }

    private int GroupOf(EditorPane p) => Array.IndexOf(_cells, p);

    /// <summary>An editor's files: the main one's are its tabs (those not in another).</summary>
    private List<EditorDocument> DocsOf(int group) =>
        group == 0 ? _vm.Documents.Where(d => !d.IsInPane && !d.IsDiff).ToList() : _cells[group]?.Docs.ToList() ?? [];

    private EditorDocument? ActiveOf(int group) => group == 0 ? _vm.ActiveDocument : _cells[group]?.Document;

    /// <summary>Where a new editor goes when splitting <paramref name="from"/> right or down (or the first free slot).</summary>
    private int FreeCellFor(int from, bool down)
    {
        int want = (from, down) switch
        {
            (0, false) => 1, (0, true) => 2,
            (1, _) => 3,
            (2, _) => 3,
            _ => -1,
        };
        if (want > 0 && _cells[want] is null) return want;
        foreach (var c in new[] { 1, 2, 3 }) if (_cells[c] is null) return c;
        return -1;
    }

    /// <summary>
    /// The split button: the active tab moves to a new editor on the right (or below). If it's the editor's only one,
    /// the new one starts empty (with the open files at hand to bring one in).
    /// </summary>
    private void SplitFrom(int group, bool down)
    {
        int cell = FreeCellFor(group, down);
        if (cell < 0) return; // there are already four (the split buttons are disabled)
        var docs = DocsOf(group);
        var active = ActiveOf(group);
        var pane = NewPane(cell);
        LayoutGroups();
        if (active is not null && !active.IsDiff && docs.Count >= 2) MoveTo(active, cell);
        else pane.Editor.Focus();
    }

    /// <summary>Moves a file to an editor (0 = the main one). It leaves wherever it was.</summary>
    private void MoveTo(EditorDocument doc, int group)
    {
        if (doc.IsDiff) return;
        var from = Panes.FirstOrDefault(p => p.Docs.Contains(doc));
        if (group == 0)
        {
            from?.Remove(doc);
            doc.IsInPane = false;
            _vm.ActiveDocument = doc;
            Editor.Focus();
            return;
        }
        if (_cells[group] is not { } to) return;
        if (to.Terminal is not null) return; // files don't go in a terminal's slot
        if (from == to) { to.Activate(doc); to.Editor.Focus(); return; }
        bool wasMainActive = from is null && _vm.ActiveDocument == doc;
        from?.Remove(doc);
        to.Add(doc);
        if (wasMainActive) _vm.ActiveDocument = _vm.RecentDocuments.FirstOrDefault(d => !d.IsInPane && !d.IsDiff);
        Dispatcher.BeginInvoke(() => to.Editor.Focus(), System.Windows.Threading.DispatcherPriority.Input);
    }

    /// <summary>Splits editor <paramref name="group"/> to one side with that file inside.</summary>
    private void SplitWith(EditorDocument doc, int group, bool down)
    {
        int cell = FreeCellFor(group, down);
        if (cell < 0) { MoveTo(doc, group); return; }
        NewPane(cell);
        LayoutGroups();
        MoveTo(doc, cell);
    }

    /// <summary>An editor's ×: its files go back to the main one's tabs.</summary>
    private void ClosePane(EditorPane pane)
    {
        var docs = pane.Docs.ToList();
        var active = pane.Document;
        foreach (var d in docs) d.IsInPane = false;
        pane.Docs.Clear();
        RemovePane(pane);
        if (active is not null) _vm.ActiveDocument = active;
        if (_vm.ActiveDocument is { IsDiff: false }) Editor.Focus(); else TabList.Focus();
        if (docs.Count > 0) Hint(Editor, docs.Count == 1 ? Loc.T("Its file goes back to the main editor") : Loc.F("Its {0} files go back to the main editor", docs.Count));
    }

    private void RemovePane(EditorPane pane)
    {
        int i = GroupOf(pane);
        if (i <= 0) return;
        if (_paneTerminals.ContainsKey(pane)) ReturnTerminal(pane, show: false); // its terminal goes back down (it isn't closed)
        // The editor that's leaving must stop listening to documents and errors.
        pane.Detach();
        _assists.Remove(pane.Editor);
        foreach (var d in pane.Docs) d.IsInPane = false;
        _cells[i] = null;
        if (_frames.Remove(pane, out var frame)) { frame.Child = null; EditorSplitHost.Children.Remove(frame); }
        // If bottom right is left without the top one, it moves up (so there's no odd gap).
        if (i == 1 && _cells[3] is { } br && _cells[1] is null) { _cells[1] = br; _cells[3] = null; }
        if (i == 2 && _cells[3] is { } br2 && _cells[2] is null && _cells[1] is null) { _cells[1] = br2; _cells[3] = null; }
        LayoutGroups();
    }

    /// <summary>«Open to the right / below» (right click on a main tab).</summary>
    private void OpenSplit(EditorDocument doc, SplitSide side) => SplitWith(doc, 0, side == SplitSide.Bottom);

    /// <summary>The main one's split button (at the end of its tabs).</summary>
    private void MainSplit_Click(object sender, RoutedEventArgs e) => ShowSplitMenu(0, MainSplitButton);

    // ───────────── Drag and drop ─────────────

    private void Drag_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragItem is null || e.LeftButton != MouseButtonState.Pressed) return;
        var p = e.GetPosition(this);
        if (Math.Abs(p.X - _dragStart.X) < 12 && Math.Abs(p.Y - _dragStart.Y) < 12) return;
        var item = _dragItem;
        _dragItem = null;
        var data = new DataObject(item is EditorDocument ? DocFormat : NodeFormat, item);
        try { DragDrop.DoDragDrop((DependencyObject)sender, data, DragDropEffects.Move); }
        finally { EndDragLook(); }
    }

    private static bool IsOurs(IDataObject d) => d.GetDataPresent(DocFormat) || d.GetDataPresent(NodeFormat);

    private Rect RectOf(int group)
    {
        FrameworkElement el = FrameOf(group);
        return new Rect(el.TranslatePoint(new Point(0, 0), EditorSplitHost), new Size(el.ActualWidth, el.ActualHeight));
    }

    /// <summary>Under the mouse: which editor and whether it's its centre or its right / bottom edge (which splits it, if there's room).</summary>
    private (int Group, Edge Edge)? TargetAt(Point p)
    {
        foreach (var g in new[] { 0, 1, 2, 3 })
        {
            if (g > 0 && _cells[g] is null) continue;
            var r = RectOf(g);
            if (!r.Contains(p)) continue;
            double x = (p.X - r.X) / r.Width, y = (p.Y - r.Y) / r.Height;
            if (x > .72 && FreeCellFor(g, false) > 0) return (g, Edge.Right);
            if (y > .70 && FreeCellFor(g, true) > 0) return (g, Edge.Bottom);
            return (g, Edge.Center);
        }
        return null;
    }

    private void Split_DragOver(object sender, DragEventArgs e)
    {
        if (!IsOurs(e.Data)) return;
        e.Effects = DragDropEffects.Move;
        e.Handled = true;
        var t = TargetAt(e.GetPosition(EditorSplitHost));
        if (t != _target) ShowTarget(t);
    }

    /// <summary>Highlights where it will land (like Windows' snap): the whole editor, or its right or bottom half.</summary>
    private void ShowTarget((int Group, Edge Edge)? t)
    {
        _target = t;
        if (t is not { } target) { SplitDropHint.Visibility = Visibility.Collapsed; return; }
        var r = RectOf(target.Group);
        switch (target.Edge)
        {
            case Edge.Right: r = new Rect(r.X + r.Width / 2, r.Y, r.Width / 2, r.Height); SplitDropText.Text = Loc.T("Split: right"); break;
            case Edge.Bottom: r = new Rect(r.X, r.Y + r.Height / 2, r.Width, r.Height / 2); SplitDropText.Text = Loc.T("Split: down"); break;
            default: SplitDropText.Text = Loc.T("To this editor"); break;
        }
        r.Inflate(-3, -3);
        double w = EditorSplitHost.ActualWidth, h = EditorSplitHost.ActualHeight;
        var to = new Thickness(r.Left, r.Top, Math.Max(0, w - r.Right), Math.Max(0, h - r.Bottom));
        bool appearing = SplitDropHint.Visibility != Visibility.Visible;
        SplitDropHint.Visibility = Visibility.Visible;
        if (appearing) { SplitDropHint.BeginAnimation(MarginProperty, null); SplitDropHint.Margin = to; }
        else SplitDropHint.BeginAnimation(MarginProperty, new ThicknessAnimation(to, TimeSpan.FromMilliseconds(140)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
    }

    private void EndDragLook()
    {
        _target = null;
        SplitDropHint.BeginAnimation(MarginProperty, null);
        SplitDropHint.Visibility = Visibility.Collapsed;
    }

    private void Split_Drop(object sender, DragEventArgs e)
    {
        if (!IsOurs(e.Data)) return;
        e.Handled = true;
        var t = TargetAt(e.GetPosition(EditorSplitHost));
        EndDragLook();
        if (t is not { } target) return;
        EditorDocument? doc = e.Data.GetData(DocFormat) as EditorDocument;
        if (doc is null && e.Data.GetData(NodeFormat) is FileNode node)
        {
            _vm.OpenFileCommand.Execute(node);
            doc = _vm.Documents.FirstOrDefault(d => !d.IsDiff && string.Equals(d.FullPath, node.FullPath, StringComparison.OrdinalIgnoreCase));
        }
        if (doc is null) return;
        if (target.Edge == Edge.Center) MoveTo(doc, target.Group);
        else SplitWith(doc, target.Group, target.Edge == Edge.Bottom);
    }

    // ───────────── Keyboard and look ─────────────

    /// <summary>In a side editor: Ctrl+S saves its file and Ctrl+W closes its tab.</summary>
    private bool HandleSplitKeys(KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control || InTerminal()) return false; // in a terminal, Ctrl+W and Ctrl+S are its own
        var pane = Panes.FirstOrDefault(p => p.IsKeyboardFocusWithin);
        if (pane is null) return false;
        if (e.Key == Key.S) { if (pane.Document is { } d) _vm.TrySave(d); return true; }
        if (e.Key == Key.W) { if (pane.Document is { } d) _vm.CloseDocumentCommand.Execute(d); else ClosePane(pane); return true; }
        return false;
    }

    private void ApplySplitEditorSettings()
    {
        foreach (var p in Panes) p.CopyLook(Editor);
    }

    private static T? FindUp<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d is not null && d is not T)
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return d as T;
    }

#if DEBUG
    // split right|down [group]: like that editor's split button (0 = the main one)
    internal void DevSplit(string arg)
    {
        var p = arg.Split(' ');
        if (p[0] == "terminal") { TerminalToSplit(p.Length > 1 ? int.Parse(p[1]) : 0, false); return; }
        if (p[0] == "terminal-back") { foreach (var pane in _paneTerminals.Keys.ToList()) ReturnTerminal(pane, show: true); return; }
        SplitFrom(p.Length > 1 ? int.Parse(p[1]) : 0, p[0] == "down");
    }
    // split-zone <group> center|right|down: what lights up when dragging
    internal void DevSplitHint(string arg)
    {
        var p = arg.Split(' ');
        ShowTarget((int.Parse(p[0]), p[1] switch { "right" => Edge.Right, "down" => Edge.Bottom, _ => Edge.Center }));
    }
    // mover <archivo> <grupo>
    internal void DevMove(string arg)
    {
        var p = arg.Split(' ');
        if (_vm.Documents.FirstOrDefault(d => d.FileName.Equals(p[0], StringComparison.OrdinalIgnoreCase)) is { } doc) MoveTo(doc, int.Parse(p[1]));
    }
    // colors <line>: which colours the main editor computes for that line
    internal IEnumerable<string> DevColors(string arg)
    {
        int n = int.TryParse(arg, out var x) ? x : 1;
        yield return $"def={Editor.SyntaxHighlighting?.Name} doc={_vm.ActiveDocument?.FileName} transformers={string.Join(",", Editor.TextArea.TextView.LineTransformers.Select(t => t.GetType().Name))} generators={string.Join(",", Editor.TextArea.TextView.ElementGenerators.Select(t => t.GetType().Name))}";
        if (Editor.TextArea.TextView.GetService(typeof(ICSharpCode.AvalonEdit.Highlighting.IHighlighter)) is ICSharpCode.AvalonEdit.Highlighting.IHighlighter h && n <= Editor.Document.LineCount)
        {
            var hl = h.HighlightLine(n);
            foreach (var sec in hl.Sections)
                yield return $"  {sec.Offset - hl.DocumentLine.Offset}+{sec.Length} «{Editor.Document.GetText(sec.Offset, sec.Length)}» {sec.Color?.Name} {sec.Color?.Foreground}";
        }
        else yield return "no highlighter";
        yield return $"selection: {Editor.SelectionStart}+{Editor.SelectionLength} selFg={Editor.TextArea.SelectionForeground}";
        var tv = Editor.TextArea.TextView;
        tv.EnsureVisualLines();
        if (tv.GetVisualLine(n) is { } vl)
            foreach (var el in vl.Elements)
                yield return $"  el {el.RelativeTextOffset}+{el.DocumentLength} {el.GetType().Name} fg={el.TextRunProperties.ForegroundBrush}";
        else yield return "line not visible";
    }
    internal void DevSplitClose() { EndDragLook(); foreach (var p in Panes.ToList()) ClosePane(p); }
    internal string DevPanes() =>
        $"main: {_vm.ActiveDocument?.FileName} [{string.Join(",", TabList.Items.OfType<EditorDocument>().Select(d => d.FileName))}]" +
        string.Concat(Enumerable.Range(1, 3).Where(i => _cells[i] is not null).Select(i => $" · {i}: {_cells[i]!.Document?.FileName ?? "empty"} [{string.Join(",", _cells[i]!.Docs.Select(d => d.FileName))}]"));
#endif
}
