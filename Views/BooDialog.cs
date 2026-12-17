using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Boo.Controls;
using Boo.Services;

namespace Boo.Views;

/// <summary>What kind of notice it is: decides the drawing on the left and the colour of the main button.</summary>
public enum DialogTone { Info, Question, Warning, Danger, Error, Success, Update }

/// <summary>Primary: the yellow button (Enter). Danger: the main one, in red (delete, lose something). Secondary: the one beside it. Quiet: on the left, discreet.</summary>
public enum DialogButtonKind { Primary, Secondary, Danger, Quiet }

public sealed record DialogButton(string Text, int Result, DialogButtonKind Kind = DialogButtonKind.Secondary);

/// <summary>Save before closing?</summary>
public enum SaveAnswer { Save, DontSave, Cancel }

/// <summary>
/// BooSight's notices and questions, with its own look (instead of Windows' little window): Boo or an icon depending on the type,
/// a title saying what's happening, the text, whatever is needed below (a list, the release notes…), the technical details folded
/// and buttons saying what they do («Save», «Don't save»), never «Yes/No». Enter = the main button; Esc = cancel.
/// </summary>
public sealed class BooDialog : Window
{
    private int _result;
    private readonly int _cancelResult;
    private readonly Func<int, Task<bool>>? _onButton;
    private bool _busy;
    private readonly BooLoader? _loader;
    private readonly string? _busyText;
    private DockPanel? _footer;
    private readonly Border _card;

    private BooDialog(Window? owner, DialogTone tone, string title, string? message, IReadOnlyList<DialogButton> buttons,
        UIElement? extra, string? details, int cancelResult, double width, Func<int, Task<bool>>? onButton = null, string? busyText = null)
    {
        _cancelResult = _result = cancelResult;
        _onButton = onButton;
        DevText = (message ?? "") + " [" + string.Join(" / ", buttons.Select(b => b.Text)) + "]";
        // Normal window without a title bar (not transparent): that way Windows draws the rounded corners, border and
        // shadow with real antialiasing, and the text uses ClearType. (A transparent window paints everything «by hand» and
        // looks pixelated.)
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Height;
        Width = width;
        System.Windows.Shell.WindowChrome.SetWindowChrome(this, new System.Windows.Shell.WindowChrome
        {
            CaptionHeight = 0, ResizeBorderThickness = new Thickness(0), GlassFrameThickness = new Thickness(0, 0, 0, 1),
            CornerRadius = new CornerRadius(0), UseAeroCaptionButtons = false,
        });
        SetResourceReference(BackgroundProperty, "Panel");
        ShowInTaskbar = owner is null;
        Title = title;
        if (owner is not null) { Owner = owner; WindowStartupLocation = WindowStartupLocation.CenterOwner; }
        else { WindowStartupLocation = WindowStartupLocation.CenterScreen; Topmost = true; }
        SetResourceReference(FontFamilyProperty, "UiFont");
        SetResourceReference(ForegroundProperty, "Text");
        FontSize = 14;
        UseLayoutRounding = true;
        SourceInitialized += (_, _) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            int round = 2; // DWMWCP_ROUND: Windows 11 rounded corners (on Windows 10 they stay square)
            DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int));
            Themes.ThemeManager.ApplyChrome(this); // the border colour, the theme's
        };

        // ── Header: the drawing, the title and the text; the ✕ at the top right ──
        var art = Art(tone);
        var titleText = new TextBlock { Text = title, FontSize = 19, FontWeight = FontWeights.Medium, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 28, 0) };
        titleText.SetResourceReference(TextBlock.FontFamilyProperty, "Display");
        titleText.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(titleText);
        if (!string.IsNullOrWhiteSpace(message))
        {
            var body = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, FontSize = 14, LineHeight = 21, Margin = new Thickness(0, 6, 0, 0) };
            body.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
            text.Children.Add(body);
        }
        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(text, 1);
        head.Children.Add(art);
        head.Children.Add(text);

        var content = new StackPanel();
        content.Children.Add(head);
        if (extra is not null)
        {
            var holder = new ContentControl { Content = extra, Margin = new Thickness(0, 16, 0, 0), Focusable = false };
            content.Children.Add(holder);
        }
        if (!string.IsNullOrWhiteSpace(details)) content.Children.Add(Details(details));

        // ── Buttons: the main one on the right; the quiet one, on the left ──
        var footer = _footer = new DockPanel { Margin = new Thickness(0, 22, 0, 0), LastChildFill = false };
        Button? first = null;
        bool destructive = buttons.Any(b => b.Kind == DialogButtonKind.Danger);
        foreach (var b in buttons.Where(b => b.Kind == DialogButtonKind.Quiet))
        {
            var btn = MakeButton(b);
            DockPanel.SetDock(btn, Dock.Left);
            footer.Children.Add(btn);
        }
        // Right to left: the main one against the edge.
        foreach (var b in buttons.Where(b => b.Kind != DialogButtonKind.Quiet).Reverse())
        {
            var btn = MakeButton(b);
            btn.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(btn, Dock.Right);
            footer.Children.Add(btn);
            if (destructive ? b.Result == cancelResult : b.Kind == DialogButtonKind.Primary)
            {
                btn.IsDefault = true;
                first ??= btn;
            }
        }
        if (onButton is not null)
        {
            _busyText = busyText;
            _loader = new BooLoader();
            footer.Children.Add(_loader);
        }
        content.Children.Add(footer);

        var close = new Button { Content = "✕", Style = (Style)FindResource("IconButton"), Width = 28, Height = 28, FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 12, 12, 0),
            ToolTip = Loc.T("Close (Esc)"), IsTabStop = false };
        close.Click += (_, _) => { if (_busy) return; _result = _cancelResult; Close(); };
        System.Windows.Automation.AutomationProperties.SetName(close, Loc.T("Close"));

        var grid = new Grid();
        grid.Children.Add(new Border { Padding = new Thickness(24, 22, 24, 20), Child = content });
        grid.Children.Add(close);

        _card = new Border { Child = grid, Background = Brushes.Transparent };
        // Dragged from anywhere that isn't a control.
        _card.MouseLeftButtonDown += (_, e) => { if (e.OriginalSource is Border or Grid or StackPanel or TextBlock) try { DragMove(); } catch (InvalidOperationException) { } };
        Content = _card;

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { if (!_busy) { _result = _cancelResult; Close(); } e.Handled = true; }
        };
        Loaded += (_, _) => (first ?? footer.Children.OfType<Button>().LastOrDefault())?.Focus();
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private Button MakeButton(DialogButton b)
    {
        var btn = new Button { Content = b.Text, MinWidth = b.Kind == DialogButtonKind.Quiet ? 0 : 96, Padding = new Thickness(16, 7, 16, 7) };
        btn.Style = b.Kind switch
        {
            DialogButtonKind.Primary => (Style)FindResource("AccentButton"),
            DialogButtonKind.Danger => DangerStyle.Value,
            DialogButtonKind.Quiet => (Style)FindResource("GhostButton"),
            _ => (Style)FindResource(typeof(Button)),
        };
        btn.Click += async (_, _) =>
        {
            // With onButton (a form): validate or send before closing; if it returns false, it stays open.
            if (_onButton is not null && b.Result != _cancelResult)
            {
                var all = _footer?.Children.OfType<Button>().ToList() ?? [];
                foreach (var x in all) x.IsEnabled = false;
                var label = btn.Content;
                if (b.Kind is DialogButtonKind.Primary or DialogButtonKind.Danger) btn.Content = _busyText ?? Loc.T("One moment…");
                bool close;
                _busy = true; // while sending, Esc or ✕ don't close it (otherwise the result was lost and resent)
                _loader!.IsBusy = true;
                try { close = await _onButton(b.Result); }
                finally
                {
                    _loader.IsBusy = false;
                    _busy = false;
                    foreach (var x in all) x.IsEnabled = true;
                    btn.Content = label;
                }
                if (!close) return;
            }
            _result = b.Result;
            Close();
        };
        return btn;
    }

    /// <summary>The main button in red: for things that can't be undone.</summary>
    private static readonly Lazy<Style> DangerStyle = new(() =>
    {
        var s = new Style(typeof(Button), (Style)Application.Current.FindResource("AccentButton"));
        s.Setters.Add(new Setter(BackgroundProperty, new DynamicResourceExtension("Err")));
        s.Setters.Add(new Setter(BorderBrushProperty, new DynamicResourceExtension("Err")));
        s.Setters.Add(new Setter(ForegroundProperty, Brushes.White));
        var hover = new Trigger { Property = IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(BackgroundProperty, new DynamicResourceExtension("Err")));
        hover.Setters.Add(new Setter(BorderBrushProperty, new DynamicResourceExtension("Err")));
        hover.Setters.Add(new Setter(OpacityProperty, 0.88));
        s.Triggers.Add(hover);
        return s;
    });

    /// <summary>On the left: Boo with the right face, or an icon for notices, dangers and errors.</summary>
    private static FrameworkElement Art(DialogTone tone)
    {
        if (tone is DialogTone.Info or DialogTone.Question or DialogTone.Success or DialogTone.Update)
        {
            var ghost = new GhostView
            {
                Width = 52, Height = 57, Margin = new Thickness(0, 0, 18, 0), VerticalAlignment = VerticalAlignment.Top,
                Mood = tone switch { DialogTone.Question => GhostMood.Thinking, DialogTone.Info => GhostMood.Listening, _ => GhostMood.Excited },
            };
            return ghost;
        }
        var (glyph, fg, bg) = tone switch
        {
            DialogTone.Warning => ("!", "AccentText", "Panel2"),
            DialogTone.Danger => ("!", "Err", "ErrSoft"),
            _ => ("×", "Err", "ErrSoft"),
        };
        var mark = new TextBlock { Text = glyph, FontSize = 24, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        mark.SetResourceReference(TextBlock.FontFamilyProperty, "Display");
        mark.SetResourceReference(TextBlock.ForegroundProperty, fg);
        var badge = new Border { Width = 46, Height = 46, CornerRadius = new CornerRadius(14), Margin = new Thickness(0, 0, 18, 0), VerticalAlignment = VerticalAlignment.Top, Child = mark };
        badge.SetResourceReference(Border.BackgroundProperty, bg);
        return badge;
    }

    /// <summary>The technical part, folded: expands and can be copied.</summary>
    private static UIElement Details(string details)
    {
        var box = new TextBox
        {
            Text = details, IsReadOnly = true, TextWrapping = TextWrapping.NoWrap, FontSize = 12, MaxHeight = 200,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(10, 8, 10, 8), BorderThickness = new Thickness(1), Visibility = Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 0),
        };
        box.SetResourceReference(FontFamilyProperty, "Mono");
        box.SetResourceReference(BackgroundProperty, "Rail");
        box.SetResourceReference(ForegroundProperty, "TextDim");
        box.SetResourceReference(BorderBrushProperty, "Line");
        var toggle = new Button { Content = "▸ " + Loc.T("Show technical details"), Style = (Style)Application.Current.FindResource("GhostButton"),
            Padding = new Thickness(6, 3, 6, 3), MinHeight = 0, FontSize = 12.5, HorizontalAlignment = HorizontalAlignment.Left };
        var copy = new Button { Content = Loc.T("Copy"), Style = (Style)Application.Current.FindResource("GhostButton"),
            Padding = new Thickness(8, 3, 8, 3), MinHeight = 0, FontSize = 12.5, Visibility = Visibility.Collapsed };
        toggle.Click += (_, _) =>
        {
            bool open = box.Visibility != Visibility.Visible;
            box.Visibility = copy.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            toggle.Content = (open ? "▾ " : "▸ ") + Loc.T("Show technical details");
        };
        copy.Click += (_, _) => { try { Clipboard.SetText(details); copy.Content = Loc.T("Copied"); } catch { } };
        var row = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        DockPanel.SetDock(copy, Dock.Right);
        row.Children.Add(copy);
        row.Children.Add(toggle);
        return new StackPanel { Children = { row, box } };
    }

    // ───────────── Using it ─────────────

    /// <summary>The window asking: the one passed in, or BooSight's active one (null before there is any).</summary>
    private static Window? OwnerOf(Window? owner)
    {
        if (owner is { IsVisible: true }) return owner;
        var app = Application.Current;
        if (app is null) return null;
        return app.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive && w.IsVisible && w is not BooDialog)
            ?? (app.MainWindow is { IsVisible: true } m ? m : null);
    }

    /// <summary>The general one: returns the Result of the clicked button (or <paramref name="cancelResult"/> with Esc or ✕).</summary>
    /// <summary>The message and the buttons (for Services/DevHook, which reads open dialogs without capturing the screen).</summary>
    internal string DevText { get; private set; } = "";

    public static int Show(Window? owner, DialogTone tone, string title, string? message, IReadOnlyList<DialogButton> buttons,
        UIElement? extra = null, string? details = null, int cancelResult = -1, double width = 470, Func<int, Task<bool>>? onButton = null, string? busyText = null, Func<Window, bool>? confirmCancel = null)
    {
        var app = Application.Current;
        if (app is not null && !app.Dispatcher.CheckAccess())
            return app.Dispatcher.Invoke(() => Show(owner, tone, title, message, buttons, extra, details, cancelResult, width, onButton, busyText, confirmCancel));
        var dialog = new BooDialog(OwnerOf(owner), tone, title, message, buttons, extra, details, cancelResult, width, onButton, busyText);
        dialog.Closing += (_, e) =>
        {
            if (dialog._busy || (dialog._result == cancelResult && confirmCancel is not null && !confirmCancel(dialog)))
                e.Cancel = true;
        };
        dialog.ShowDialog();
        return dialog._result;
    }

    /// <summary>A notice with a single button.</summary>
    public static void Info(Window? owner, string title, string? message, UIElement? extra = null, DialogTone tone = DialogTone.Info, string? ok = null, double width = 470) =>
        Show(owner, tone, title, message, [new(ok ?? Loc.T("Got it"), 0, DialogButtonKind.Primary)], extra, width: width);

    /// <summary>Are you sure? <paramref name="confirm"/> says what will happen («Delete», «Restore»…). <paramref name="danger"/>: in red.</summary>
    public static bool Confirm(Window? owner, string title, string? message, string confirm, string? cancel = null, bool danger = false,
        UIElement? extra = null, DialogTone? tone = null, double width = 470) =>
        Show(owner, tone ?? (danger ? DialogTone.Danger : DialogTone.Question), title, message,
            [new(cancel ?? Loc.T("Cancel"), 0), new(confirm, 1, danger ? DialogButtonKind.Danger : DialogButtonKind.Primary)], extra, cancelResult: 0, width: width) == 1;

    /// <summary>Save before closing? Save (main), Don't save (quiet, on the left) or Cancel.</summary>
    public static SaveAnswer AskSave(Window? owner, string title, string? message, UIElement? extra = null) =>
        (SaveAnswer)Show(owner, DialogTone.Warning, title, message,
            [new(Loc.T("Don't save"), (int)SaveAnswer.DontSave, DialogButtonKind.Quiet), new(Loc.T("Cancel"), (int)SaveAnswer.Cancel),
             new(Loc.T("Save"), (int)SaveAnswer.Save, DialogButtonKind.Primary)], extra, cancelResult: (int)SaveAnswer.Cancel);

    /// <summary>Something failed: what happened, what to do, and the technical part folded.</summary>
    public static void Error(Window? owner, string title, string message, string? details = null) =>
        Show(owner, DialogTone.Error, title, message, [new(Loc.T("Got it"), 0, DialogButtonKind.Primary)], details: details);

    // ───────────── Pieces for what goes under the text ─────────────

    /// <summary>A bulleted list (files, changes…), with an optional title above and its mark (✓, –, •).</summary>
    public static UIElement Bullets(IEnumerable<string> items, string? heading = null, string mark = "•", string markBrush = "TextFaint", int max = 12)
    {
        var panel = new StackPanel();
        if (heading is not null)
        {
            var h = new TextBlock { Text = heading, FontSize = 12.5, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 6) };
            h.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
            panel.Children.Add(h);
        }
        var list = items.ToList();
        foreach (var item in list.Take(max))
        {
            var m = new TextBlock { Text = mark, Width = 18, FontWeight = FontWeights.Bold };
            m.SetResourceReference(TextBlock.ForegroundProperty, markBrush);
            var t = new TextBlock { Text = item, TextWrapping = TextWrapping.Wrap, FontSize = 13.5 };
            t.SetResourceReference(TextBlock.ForegroundProperty, "Text");
            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            DockPanel.SetDock(m, Dock.Left);
            row.Children.Add(m);
            row.Children.Add(t);
            panel.Children.Add(row);
        }
        if (list.Count > max)
        {
            var more = new TextBlock { Text = Loc.F("and {0} more", list.Count - max), FontSize = 12.5, Margin = new Thickness(18, 2, 0, 0) };
            more.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
            panel.Children.Add(more);
        }
        return panel;
    }

    /// <summary>A soft box with whatever goes inside (to separate the list from the text).</summary>
    public static Border Well(UIElement child, double maxHeight = 260)
    {
        var b = new Border
        {
            CornerRadius = new CornerRadius(12), Padding = new Thickness(14, 12, 14, 12), BorderThickness = new Thickness(1),
            Child = new ScrollViewer { Content = child, MaxHeight = maxHeight, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false },
        };
        b.SetResourceReference(Border.BackgroundProperty, "Bg");
        b.SetResourceReference(Border.BorderBrushProperty, "Line");
        return b;
    }

    /// <summary>Several pieces one below the other.</summary>
    public static UIElement Stack(params UIElement?[] parts)
    {
        var p = new StackPanel();
        bool firstPart = true;
        foreach (var part in parts)
        {
            if (part is null) continue;
            if (!firstPart && part is FrameworkElement fe && fe.Margin == default) fe.Margin = new Thickness(0, 12, 0, 0);
            p.Children.Add(part);
            firstPart = false;
        }
        return p;
    }

    /// <summary>A loose text (small note under a list).</summary>
    public static TextBlock Note(string text)
    {
        var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12.5 };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
        return t;
    }

    /// <summary>
    /// What a new version brings: «1.6.0 → 1.7.0» and, for each version between the two, its title and its points.
    /// Without notes (offline), a sentence saying where to see them.
    /// </summary>
    public static UIElement ReleaseNotes(string from, string to, IReadOnlyList<ReleaseNote> notes)
    {
        Border Chip(string text, bool accent)
        {
            var t = new TextBlock { Text = text, FontSize = 13, FontWeight = FontWeights.Bold };
            t.SetResourceReference(TextBlock.ForegroundProperty, accent ? "OnAccent" : "TextDim");
            var c = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(9, 2, 9, 3), Child = t, BorderThickness = new Thickness(1) };
            c.SetResourceReference(Border.BackgroundProperty, accent ? "Accent" : "Panel2");
            c.SetResourceReference(Border.BorderBrushProperty, accent ? "Accent" : "Line");
            return c;
        }
        var arrow = new TextBlock { Text = "→", Margin = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        arrow.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
        var versions = new StackPanel { Orientation = Orientation.Horizontal, Children = { Chip(from, false), arrow, Chip(to, true) } };

        if (notes.Count == 0)
            return Stack(versions, Note(Loc.T("I couldn't fetch the list of changes. You'll see it on Home after updating.")));

        var list = new StackPanel();
        bool firstNote = true;
        foreach (var n in notes)
        {
            var title = new TextBlock { Text = n.Title, FontSize = 15, FontWeight = FontWeights.Medium, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, firstNote ? 0 : 16, 0, 2) };
            title.SetResourceReference(TextBlock.FontFamilyProperty, "Display");
            title.SetResourceReference(TextBlock.ForegroundProperty, "Text");
            var meta = new TextBlock { Text = $"{n.Version} · {n.Date}", FontSize = 12, Margin = new Thickness(0, 0, 0, 6) };
            meta.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
            list.Children.Add(title);
            list.Children.Add(meta);
            list.Children.Add(Bullets(n.Points, mark: "•", markBrush: "AccentText", max: 20));
            firstNote = false;
        }
        return Stack(versions, Well(list, 330));
    }
}
