using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Boo.Workspace;

/// <summary>A palette action. <paramref name="Id"/> is what's stored in custom shortcuts («boo.terminal»).</summary>
public sealed record PaletteCommand(
    string Id, string Title, string Group, Action Run,
    string? Shortcut = null, string Keywords = "", Func<bool>? IsAvailable = null, string? Detail = null);

/// <summary>
/// Command palette (Ctrl+K): type what you want to do and Enter. Searches ignoring accents and word
/// order («appr» → Approve the permission), and by initials («nc» → New conversation). What you used last
/// comes first. If what you type looks like a file, project files show up too.
/// </summary>
public sealed class CommandPalette
{
    private const int MaxRows = 12;
    private readonly Popup _popup;
    private readonly TextBox _box;
    private readonly StackPanel _rows;
    private readonly TextBlock _hint;
    private readonly FrameworkElement _host;
    private readonly Func<IEnumerable<PaletteCommand>> _commands;
    private readonly Func<string, IEnumerable<PaletteCommand>>? _more;
    private readonly Services.SettingsStore _settings;
    private List<PaletteCommand> _shown = [];
    private int _index;

    public CommandPalette(FrameworkElement host, Services.SettingsStore settings,
        Func<IEnumerable<PaletteCommand>> commands, Func<string, IEnumerable<PaletteCommand>>? more = null)
    {
        _host = host;
        _settings = settings;
        _commands = commands;
        _more = more;

        _box = new TextBox { FontSize = 15, Padding = new Thickness(14, 10, 14, 10), BorderThickness = new Thickness(0) };
        _box.SetResourceReference(Control.BackgroundProperty, "Panel");
        _box.SetResourceReference(Control.ForegroundProperty, "Text");
        _box.SetResourceReference(TextBoxBase.CaretBrushProperty, "Accent");
        System.Windows.Automation.AutomationProperties.SetName(_box, Loc.T("What do you want to do"));
        _box.TextChanged += (_, _) => Refresh();
        _box.PreviewKeyDown += OnKey;

        _hint = new TextBlock { FontSize = 12, Margin = new Thickness(16, 2, 16, 10), TextTrimming = TextTrimming.CharacterEllipsis,
            Text = Loc.T("↑↓ to choose · Enter to do it · Esc to close") };
        _hint.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");

        _rows = new StackPanel { Margin = new Thickness(6, 0, 6, 6) };
        var line = new Border { Height = 1, Margin = new Thickness(0, 0, 0, 6) };
        line.SetResourceReference(Border.BackgroundProperty, "Line");

        var panel = new DockPanel();
        // What can be typed, while the box is empty (before, only the cursor showed)
        var placeholder = new TextBlock { Text = Loc.T("Search for a command or a file…"), FontSize = 15, IsHitTestVisible = false,
            Margin = new Thickness(17, 11, 14, 10), VerticalAlignment = VerticalAlignment.Top };
        placeholder.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
        _box.TextChanged += (_, _) => placeholder.Visibility = _box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var boxHost = new Grid();
        boxHost.Children.Add(_box);
        boxHost.Children.Add(placeholder);
        DockPanel.SetDock(boxHost, Dock.Top);
        DockPanel.SetDock(line, Dock.Top);
        DockPanel.SetDock(_hint, Dock.Bottom);
        panel.Children.Add(boxHost);
        panel.Children.Add(line);
        panel.Children.Add(_hint);
        panel.Children.Add(_rows);

        var card = new Border { Width = 640, CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1), Child = panel,
            Margin = new Thickness(24), ClipToBounds = false };
        card.SetResourceReference(Border.BackgroundProperty, "Panel");
        card.SetResourceReference(Border.BorderBrushProperty, "LineStrong");
        card.SetResourceReference(UIElement.EffectProperty, "FloatShadow");

        _popup = new Popup
        {
            Child = card, StaysOpen = false, AllowsTransparency = true, PlacementTarget = host,
            Placement = PlacementMode.Relative, PopupAnimation = PopupAnimation.Fade,
        };
        _popup.Opened += (_, _) => { _box.Focus(); Keyboard.Focus(_box); };
    }

    public bool IsOpen => _popup.IsOpen;

    /// <summary>Opens the palette (with <paramref name="text"/> already typed, if given).</summary>
    public void Open(string text = "")
    {
        _popup.HorizontalOffset = Math.Max(0, (_host.ActualWidth - 640) / 2 - 24);
        _popup.VerticalOffset = 36;
        _box.Text = text;
        _box.CaretIndex = text.Length;
        Refresh();
        _popup.IsOpen = true;
    }

    public void Close() => _popup.IsOpen = false;

    private void OnKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down: Select(Math.Min(_shown.Count - 1, _index + 1)); e.Handled = true; break;
            case Key.Up: Select(Math.Max(0, _index - 1)); e.Handled = true; break;
            case Key.PageDown: Select(Math.Min(_shown.Count - 1, _index + 5)); e.Handled = true; break;
            case Key.PageUp: Select(Math.Max(0, _index - 5)); e.Handled = true; break;
            case Key.Enter: Run(_index); e.Handled = true; break;
            case Key.Escape: Close(); e.Handled = true; break;
            case Key.K when Keyboard.Modifiers == ModifierKeys.Control: Close(); e.Handled = true; break;
        }
    }

    private void Run(int i)
    {
        if (i < 0 || i >= _shown.Count) return;
        var cmd = _shown[i];
        Close();
        Remember(cmd.Id);
        // After closing: the command may open another window or move focus.
        _host.Dispatcher.BeginInvoke(() =>
        {
            try { cmd.Run(); }
            catch (Exception ex) { Services.BooLog.Error($"palette: {cmd.Id}", ex); Views.BooDialog.Error(null, Loc.F("“{0}” didn't work", cmd.Title), ex.Message, ex.ToString()); }
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    private void Remember(string id)
    {
        if (id.StartsWith("file:")) return;
        var s = _settings.Current.Copy();
        s.PaletteRecent = [id, .. _settings.Current.PaletteRecent.Where(x => x != id).Take(9)];
        _settings.Save(s);
    }

    // ─────────────────────────── Search ───────────────────────────

    private void Refresh()
    {
        var q = Norm(_box.Text.Trim());
        var available = _commands().Where(c => c.IsAvailable?.Invoke() ?? true).ToList();
        var recent = _settings.Current.PaletteRecent;

        IEnumerable<PaletteCommand> list;
        if (q.Length == 0)
        {
            // Without typing: what you used last, then the most used (not «Vim mode» just because it's first in the list)
            // and then everything else, by group.
            var first = recent.Concat(Everyday.Where(id => !recent.Contains(id))).ToList();
            list = first.Select(id => available.FirstOrDefault(c => c.Id == id)).OfType<PaletteCommand>()
                .Concat(available.Where(c => !first.Contains(c.Id)));
        }
        else
        {
            var scored = available
                .Select(c => (c, Score(q, c)))
                .Where(x => x.Item2 > 0)
                .Select(x => (x.c, Score: x.Item2 + (recent.IndexOf(x.c.Id) is var r and >= 0 ? 30 - r * 2 : 0)))
                .OrderByDescending(x => x.Score)
                .Select(x => x.c)
                .ToList();
            var files = _more?.Invoke(_box.Text.Trim()).ToList() ?? [];
            // Files go after commands that match well; if there are no commands, first.
            list = scored.Count == 0 ? files : scored.Take(8).Concat(files.Take(4)).Concat(scored.Skip(8));
        }
        _shown = list.Take(60).ToList();
        _index = 0;
        Draw();
    }

    /// <summary>The everyday ones, for someone who hasn't used the palette yet.</summary>
    private static readonly string[] Everyday =
    [
        "boo.findFile", "boo.searchProject", "boo.newChat", "boo.run", "boo.newTerminal", "boo.git.commit", "boo.git.graph",
        "boo.explanations", "boo.saveAll", "boo.goLine", "boo.browser", "boo.settings", "boo.keys",
    ];

    /// <summary>
    /// How similar it is. Every typed word must be present: at the start of a title word it scores more;
    /// in the keywords or the group, less; initials count too («nc» → New conversation).
    /// </summary>
    private static int Score(string q, PaletteCommand c)
    {
        var title = Norm(c.Title);
        var all = title + " " + Norm(c.Group) + " " + Norm(c.Keywords);
        int total = 0;
        foreach (var word in q.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            int s = 0;
            int at = title.IndexOf(word, StringComparison.Ordinal);
            if (at == 0) s = 100;
            else if (at > 0 && title[at - 1] is ' ' or ':' or '(' or '«') s = 80;
            else if (at > 0) s = 50;
            else if (all.Contains(word, StringComparison.Ordinal)) s = 35;
            else if (Initials(title).StartsWith(word, StringComparison.Ordinal)) s = 60;
            else if (word.Length >= 4 && IsSubsequence(word, title)) s = 15; // with fewer letters everything matches
            if (s == 0) return 0;
            total += s;
        }
        return total - Math.Min(20, title.Length / 6); // on a tie, the shorter title
    }

    private static string Initials(string s) =>
        new(s.Split(' ', ':', '(', '«', '/').Where(w => w.Length > 0).Select(w => w[0]).ToArray());

    private static bool IsSubsequence(string q, string s)
    {
        int i = 0;
        foreach (var ch in s) if (i < q.Length && ch == q[i]) i++;
        return i == q.Length;
    }

    /// <summary>Lowercase and without accents: «Configuración» and «configuracion» are the same.</summary>
    private static string Norm(string s)
    {
        var d = s.ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (var ch in d) if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) sb.Append(ch);
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    // ─────────────────────────── Draw ───────────────────────────

    private void Draw()
    {
        _rows.Children.Clear();
        if (_shown.Count == 0)
        {
            var none = new TextBlock { Text = Loc.T("Nothing matches. Try another word (“terminal”, “undo”, “vim”…)."), Margin = new Thickness(12, 10, 12, 10), TextWrapping = TextWrapping.Wrap };
            none.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
            _rows.Children.Add(none);
            return;
        }
        int first = Math.Max(0, Math.Min(_index - MaxRows / 2, _shown.Count - MaxRows));
        for (int i = first; i < Math.Min(_shown.Count, first + MaxRows); i++) _rows.Children.Add(Row(_shown[i], i));
    }

    private UIElement Row(PaletteCommand c, int i)
    {
        var dock = new DockPanel { LastChildFill = true };
        if (c.Shortcut is { Length: > 0 } sc)
        {
            var key = new Border { CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Padding = new Thickness(6, 1, 6, 2),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
            key.SetResourceReference(Border.BorderBrushProperty, "LineStrong");
            key.SetResourceReference(Border.BackgroundProperty, "Panel2");
            var kt = new TextBlock { Text = sc, FontSize = 11 };
            kt.SetResourceReference(TextBlock.FontFamilyProperty, "Mono");
            kt.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
            key.Child = kt;
            DockPanel.SetDock(key, Dock.Right);
            dock.Children.Add(key);
        }
        var group = new TextBlock { Text = c.Group, FontSize = 12, Width = 92, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        group.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
        DockPanel.SetDock(group, Dock.Left);
        dock.Children.Add(group);

        var text = new TextBlock { FontSize = 14, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        text.Inlines.Add(new System.Windows.Documents.Run(c.Title));
        if (c.Detail is { Length: > 0 } detail)
        {
            var d = new System.Windows.Documents.Run("   " + detail) { FontSize = 12 };
            d.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "TextFaint");
            text.Inlines.Add(d);
        }
        text.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        dock.Children.Add(text);

        var row = new Border { Padding = new Thickness(10, 7, 10, 7), CornerRadius = new CornerRadius(9), Child = dock, Cursor = Cursors.Hand, Tag = i };
        if (i == _index) row.SetResourceReference(Border.BackgroundProperty, "HoverWash");
        else row.Background = Brushes.Transparent;
        row.MouseLeftButtonUp += (_, _) => Run(i);
        row.MouseEnter += (_, _) => { if (_index != i) Select(i); };
        return row;
    }

    private void Select(int i)
    {
        if (_shown.Count == 0) return;
        _index = Math.Clamp(i, 0, _shown.Count - 1);
        Draw();
    }
}
