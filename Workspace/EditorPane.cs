using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using ICSharpCode.AvalonEdit;

namespace Boo.Workspace;

/// <summary>
/// One more editor (with 2, 3 or 4 at once), like VS Code's groups: its own tabs, the split button and its ×.
/// Each file is in a single editor. When empty, it says how to fill it.
/// </summary>
public sealed class EditorPane : DockPanel
{
    public TextEditor Editor { get; }
    /// <summary>Its tabs, in order.</summary>
    public List<EditorDocument> Docs { get; } = [];
    /// <summary>The visible one.</summary>
    public EditorDocument? Document { get; private set; }
    /// <summary>The tab bar (to drop another editor's tab onto it).</summary>
    public Border Header { get; }
    public Button SplitBtn { get; }

    /// <summary>The open files that can be brought here (the empty area's buttons).</summary>
    public Func<IEnumerable<EditorDocument>> OpenDocuments { get; init; } = () => [];
    public event Action<EditorPane>? CloseRequested;
    /// <summary>The editors button: the window provides the menu (split to one side, close this editor…).</summary>
    public event Action<EditorPane, Button>? MenuRequested;
    public event Action<EditorPane, bool>? SplitRequested;          // bool: below (with Shift)
    public event Action<EditorPane, EditorDocument>? CloseTabRequested;
    public event Action<EditorPane, EditorDocument>? BringRequested; // empty area button
    public event Action<EditorPane, EditorDocument, MouseButtonEventArgs>? TabPressed; // to drag it
    public event Action<EditorPane>? Emptied;
    /// <summary>Another file is shown (for this editor's autocompletion).</summary>
    public event Action<EditorPane>? DocumentShown;

    private readonly StackPanel _tabs = new() { Orientation = Orientation.Horizontal };
    private readonly Grid _body = new();

    /// <summary>A terminal placed in this slot (instead of files). Null if it's a normal editor.</summary>
    public FrameworkElement? Terminal { get; private set; }
    public string? TerminalTitle { get; private set; }
    /// <summary>The terminal tab's ×: goes back to the bottom panel (it stays open).</summary>
    public event Action<EditorPane>? TerminalReturnRequested;

    /// <summary>This editor is closing: stop listening to its documents (otherwise it would stay alive and keep redrawing).</summary>
    public void Detach()
    {
        foreach (var d in Docs) d.PropertyChanged -= OnDocChanged;
        Docs.Clear();
        Document = null;
        Editor.Document = null;
    }

    /// <summary>Places a terminal here (the same one that was at the bottom: it keeps whatever it had running).</summary>
    public void HostTerminal(FrameworkElement control, string title)
    {
        Terminal = control;
        TerminalTitle = title;
        control.Visibility = Visibility.Visible;
        _body.Children.Add(control);
        Refresh();
    }

    /// <summary>Takes it out of here (to return it to the bottom panel).</summary>
    public FrameworkElement? ReleaseTerminal()
    {
        var t = Terminal;
        if (t is not null) _body.Children.Remove(t);
        Terminal = null;
        TerminalTitle = null;
        Refresh();
        return t;
    }
    private readonly Border _empty = new();
    private readonly WrapPanel _chips = new() { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 14, 0, 0), MaxWidth = 420 };

    public EditorPane()
    {
        // ── Tabs, split and close ──
        // Tabs above their editor, separated by a line: that way it's clear which editor each one belongs to.
        Header = new Border { Padding = new Thickness(6, 5, 4, 5), Background = Brushes.Transparent, BorderThickness = new Thickness(0, 0, 0, 1) };
        Header.SetResourceReference(Border.BorderBrushProperty, "Line");
        SetDock(Header, Dock.Top);
        var bar = new DockPanel();
        var split = SplitBtn = SplitButton();
        split.Click += (_, _) => MenuRequested?.Invoke(this, split);
        SetDock(split, Dock.Right);
        bar.Children.Add(split);
        bar.Children.Add(new ScrollViewer
        {
            Content = _tabs, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            CanContentScroll = false, Focusable = false,
        });
        Header.Child = bar;
        Children.Add(Header);

        // ── The editor ──
        var body = _body;
        Editor = new TextEditor
        {
            ShowLineNumbers = true, Padding = new Thickness(0, 6, 0, 0),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        Editor.SetResourceReference(Control.BackgroundProperty, "CodeBg");
        Editor.SetResourceReference(Control.ForegroundProperty, "CodeInk");
        Editor.SetResourceReference(TextEditor.LineNumbersForegroundProperty, "TextFaint");
        if (Application.Current.TryFindResource("TextMenu") is ContextMenu menu) Editor.ContextMenu = menu;
        body.Children.Add(Editor);

        // ── Empty: how to fill it ──
        _empty.SetResourceReference(Border.BackgroundProperty, "CodeBg");
        _empty.CornerRadius = new CornerRadius(10);
        var hint = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(20) };
        var t1 = new TextBlock { Text = Loc.T("Drag a tab or a file from the tree here"), FontSize = 14, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap };
        t1.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
        var t2 = new TextBlock { Text = Loc.T("or bring one of your open files:"), FontSize = 12.5, Margin = new Thickness(0, 6, 0, 0), TextAlignment = TextAlignment.Center };
        t2.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
        hint.Children.Add(t1);
        hint.Children.Add(t2);
        hint.Children.Add(_chips);
        _empty.Child = hint;
        body.Children.Add(_empty);
        Children.Add(body);

        IsVisibleChanged += (_, _) => { if (IsVisible && Document is null && Terminal is null) FillChips(); };
        Refresh();
    }

    /// <summary>Moves the tab bar up to the top row (the top-right editor, next to the main one's tabs).</summary>
    public void LiftHeader(Decorator host)
    {
        if (host.Child == Header) return;
        if (Header.Parent == this) Children.Remove(Header);
        else if (Header.Parent is Decorator d) d.Child = null;
        Header.Padding = new Thickness(0);
        host.Child = Header;
    }

    /// <summary>The tab bar goes back above its editor.</summary>
    public void DropHeader()
    {
        if (Header.Parent == this) return;
        if (Header.Parent is Decorator d) d.Child = null;
        Header.Padding = new Thickness(6, 5, 4, 5);
        Children.Insert(0, Header);
    }

    // ───── The tabs ─────

    public void Add(EditorDocument doc, bool activate = true)
    {
        if (!Docs.Contains(doc)) { Docs.Add(doc); doc.PropertyChanged += OnDocChanged; }
        doc.IsPreview = false; // no preview here: opening another file doesn't replace it
        doc.IsInPane = true;
        if (activate || Document is null) Show(doc); else Refresh();
    }

    /// <summary>Removes it from here (doesn't close it: it goes to another editor or back to the main one).</summary>
    public void Remove(EditorDocument doc)
    {
        int i = Docs.IndexOf(doc);
        if (i < 0) return;
        Docs.RemoveAt(i);
        doc.PropertyChanged -= OnDocChanged;
        doc.IsInPane = false;
        if (Document == doc) Show(Docs.Count == 0 ? null : Docs[Math.Min(i, Docs.Count - 1)]);
        else Refresh();
        if (Docs.Count == 0) Emptied?.Invoke(this);
    }

    /// <summary>A renamed file: the tab stays in place with the new one.</summary>
    public void Replace(EditorDocument oldDoc, EditorDocument newDoc)
    {
        int i = Docs.IndexOf(oldDoc);
        if (i < 0) return;
        oldDoc.PropertyChanged -= OnDocChanged;
        Docs[i] = newDoc;
        newDoc.PropertyChanged += OnDocChanged;
        newDoc.IsPreview = false;
        newDoc.IsInPane = true;
        if (Document == oldDoc) Show(newDoc); else Refresh();
    }

    public void Activate(EditorDocument doc)
    {
        if (Docs.Contains(doc)) Show(doc);
    }

    private void Show(EditorDocument? doc)
    {
        Document = doc;
        Editor.Document = doc?.Document ?? new ICSharpCode.AvalonEdit.Document.TextDocument();
        Editor.SyntaxHighlighting = doc?.Highlighting;
        Refresh();
        DocumentShown?.Invoke(this);
    }

    private void OnDocChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(EditorDocument.IsDirty)) Refresh();
        if (e.PropertyName == nameof(EditorDocument.Highlighting) && sender == Document) Editor.SyntaxHighlighting = Document?.Highlighting;
    }

    private void Refresh()
    {
        bool term = Terminal is not null;
        Editor.Visibility = Document is null || term ? Visibility.Collapsed : Visibility.Visible;
        _empty.Visibility = Document is null && !term ? Visibility.Visible : Visibility.Collapsed;
        if (Document is null && !term) FillChips();
        _tabs.Children.Clear();
        if (term) { _tabs.Children.Add(TerminalTab()); return; }
        foreach (var d in Docs) _tabs.Children.Add(Tab(d));
    }

    /// <summary>The terminal tab: «>_ name» and its × (which sends it back down, without closing it).</summary>
    private Border TerminalTab()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var icon = new TextBlock { Text = ">_", FontSize = 12, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
        icon.SetResourceReference(TextBlock.FontFamilyProperty, "Mono");
        icon.SetResourceReference(TextBlock.ForegroundProperty, "AccentText");
        var name = new TextBlock { Text = TerminalTitle, FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        name.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        var x = IconButton("M0,0 L7,7 M7,0 L0,7", Loc.T("Move it to the bottom panel (it stays open)"), size: 20);
        x.Margin = new Thickness(5, 0, 0, 0);
        x.Click += (_, e) => { e.Handled = true; TerminalReturnRequested?.Invoke(this); };
        row.Children.Add(icon);
        row.Children.Add(name);
        row.Children.Add(x);
        var tab = new Border { Child = row, CornerRadius = new CornerRadius(13), Padding = new Thickness(12, 3, 4, 3) };
        tab.SetResourceReference(Border.BackgroundProperty, "Panel3");
        return tab;
    }

    /// <summary>A tab like the main ones: name, dot if it has changes and its ×. Middle click closes it.</summary>
    private Border Tab(EditorDocument d)
    {
        bool active = d == Document;
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var name = new TextBlock { Text = d.FileName, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal };
        name.SetResourceReference(TextBlock.ForegroundProperty, active ? "Text" : "TextDim");
        row.Children.Add(name);
        if (d.IsDirty)
        {
            var dot = new Ellipse { Width = 7, Height = 7, Margin = new Thickness(7, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            dot.SetResourceReference(Shape.FillProperty, "Accent");
            row.Children.Add(dot);
        }
        var x = IconButton("M0,0 L7,7 M7,0 L0,7", Loc.F("Close {0} (Ctrl+W)", d.FileName), size: 20);
        x.Margin = new Thickness(5, 0, 0, 0);
        x.Click += (_, e) => { e.Handled = true; CloseTabRequested?.Invoke(this, d); };
        row.Children.Add(x);
        var tab = new Border
        {
            Child = row, CornerRadius = new CornerRadius(13), Padding = new Thickness(12, 3, 4, 3), Margin = new Thickness(0, 0, 4, 0),
            Cursor = Cursors.Hand, ToolTip = d.RelPath, Background = Brushes.Transparent, Tag = d,
        };
        if (active) tab.SetResourceReference(Border.BackgroundProperty, "Panel3");
        tab.MouseEnter += (_, _) => { if (!active) tab.SetResourceReference(Border.BackgroundProperty, "HoverWash"); };
        tab.MouseLeave += (_, _) => { if (!active) tab.Background = Brushes.Transparent; };
        tab.PreviewMouseLeftButtonDown += (_, e) => TabPressed?.Invoke(this, d, e);
        tab.MouseLeftButtonUp += (_, _) => { Activate(d); Editor.Focus(); };
        tab.MouseDown += (_, e) => { if (e.ChangedButton == MouseButton.Middle && !d.IsPinned) { e.Handled = true; CloseTabRequested?.Invoke(this, d); } };
        // With keyboard and screen reader: reachable with Tab, Enter or Space opens it, and it says if it has changes.
        tab.Focusable = true;
        System.Windows.Automation.AutomationProperties.SetName(tab, d.IsDirty ? Loc.F("{0}, unsaved", d.FileName) : d.FileName);
        tab.KeyDown += (_, e) => { if (e.Key is Key.Enter or Key.Space) { e.Handled = true; Activate(d); Editor.Focus(); } };
        return tab;
    }

    /// <summary>In the empty area: one button per open file (most recent first).</summary>
    public void FillChips()
    {
        _chips.Children.Clear();
        foreach (var d in OpenDocuments().Where(d => !d.IsDiff).Take(6))
        {
            var b = new Button { Style = (Style)Application.Current.FindResource("GhostButton"), MinHeight = 0, Height = 28, Padding = new Thickness(11, 0, 11, 0), Margin = new Thickness(3), FontSize = 12.5, Content = d.FileName, ToolTip = d.RelPath };
            b.SetResourceReference(Control.BackgroundProperty, "Panel");
            b.Click += (_, _) => BringRequested?.Invoke(this, d);
            _chips.Children.Add(b);
        }
    }

    // ───── Buttons ─────

    private static Button IconButton(string data, string tip, double size = 26)
    {
        var b = new Button { Style = (Style)Application.Current.FindResource("IconButton"), Width = size, Height = size, ToolTip = tip, Cursor = Cursors.Hand };
        System.Windows.Automation.AutomationProperties.SetName(b, tip);
        var p = new Path { Data = Geometry.Parse(data), StrokeThickness = 1.6, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
        p.SetBinding(Shape.StrokeProperty, new System.Windows.Data.Binding("Foreground") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(Button), 1) });
        b.Content = p;
        return b;
    }

    /// <summary>The split button (lucide: columns-2), the same as in the main one.</summary>
    public static Button SplitButton()
    {
        var b = new Button
        {
            Style = (Style)Application.Current.FindResource("IconButton"), Width = 44, Height = 28, Cursor = Cursors.Hand, Margin = new Thickness(4, 0, 2, 0),
            ToolTip = Loc.T("Editors: split right or down, close this one"),
        };
        System.Windows.Automation.AutomationProperties.SetName(b, Loc.T("Editors: split or close"));
        var p = new Path
        {
            Data = Geometry.Parse("M5,3 L19,3 Q21,3 21,5 L21,19 Q21,21 19,21 L5,21 Q3,21 3,19 L3,5 Q3,3 5,3 Z M12,3 L12,21"),
            StrokeThickness = 2.1, StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
        };
        p.SetBinding(Shape.StrokeProperty, new System.Windows.Data.Binding("Foreground") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(Button), 1) });
        var chevron = new Path { Data = Geometry.Parse("M0,0 L4,4 L8,0"), StrokeThickness = 1.6, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Margin = new Thickness(5, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        chevron.SetBinding(Shape.StrokeProperty, new System.Windows.Data.Binding("Foreground") { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(Button), 1) });
        b.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { new Viewbox { Width = 15, Height = 15, Child = new Canvas { Width = 24, Height = 24, Children = { p } } }, chevron },
        };
        return b;
    }

    /// <summary>The same font, size, tab width and colours as the main editor.</summary>
    public void CopyLook(TextEditor main)
    {
        Editor.FontFamily = main.FontFamily;
        Editor.FontSize = main.FontSize;
        Editor.WordWrap = main.WordWrap;
        Editor.ShowLineNumbers = main.ShowLineNumbers;
        Editor.Options.IndentationSize = main.Options.IndentationSize;
        Editor.Options.ConvertTabsToSpaces = main.Options.ConvertTabsToSpaces;
        Editor.Options.ShowSpaces = main.Options.ShowSpaces;
        Editor.Options.ShowTabs = main.Options.ShowTabs;
        Editor.Options.WordWrapIndentation = main.Options.WordWrapIndentation;
        Editor.TextArea.SelectionBrush = main.TextArea.SelectionBrush;
        Editor.TextArea.Caret.CaretBrush = main.TextArea.Caret.CaretBrush;
        Editor.TextArea.TextView.CurrentLineBackground = main.TextArea.TextView.CurrentLineBackground;
        TextOptions.SetTextFormattingMode(Editor, TextOptions.GetTextFormattingMode(main));
    }
}
