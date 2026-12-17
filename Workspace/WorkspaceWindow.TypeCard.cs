using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Boo.Workspace.Lsp;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;

namespace Boo.Workspace;

/// <summary>
/// A model's card: hovering over a type (or a variable or property of that type, like
/// «SelectedShipment») shows what properties it has, with their type and comment; clicking one goes to it and
/// «Go to definition» to the type. Works in .cs and .razor, with or without a language server.
/// </summary>
public partial class WorkspaceWindow
{
    private Popup? _typePopup;
    private DispatcherTimer? _typePopupCloser;

    private static bool IsCSharpLike(string path) => Path.GetExtension(path).ToLowerInvariant() is ".cs" or ".razor" or ".cshtml";

    /// <summary>The type of what's at that position (null if it isn't a project type). Label: «name: Type» if it's a variable.</summary>
    private async Task<(TypeCardInfo Info, string? Label)?> TypeCardAtAsync(TextDocument doc, int offset, string path)
    {
        if (!IsCSharpLike(path)) return null;
        var (start, word) = WordAt(doc, offset);
        if (word.Length == 0 || char.IsDigit(word[0])) return null;
        var text = doc.Text;
        var roots = _vm.AllRoots.ToList();
        // What's before the dot: «Order.Customer.Name» → [Order, Customer] (to know what type «Name» is).
        var chain = new List<string>();
        int p = start;
        while (chain.Count < 4 && p > 1 && text[p - 1] == '.' && WordBefore(text, p - 1) is { Length: > 0 } prev)
        {
            chain.Insert(0, prev);
            p = p - 1 - prev.Length;
            if (p > 0 && text[p - 1] == '?') p--; // «a?.b»
        }
        return await Task.Run<(TypeCardInfo, string?)?>(() =>
        {
            try
            {
                if (chain.Count == 0)
                {
                    if (char.IsUpper(word[0]) && CSharpTypes.Find(roots, word, path) is { } direct) return (direct, null);
                    if (CSharpTypes.DeclaredTypeOf(text, word) is { } declared
                        && CSharpTypes.Find(roots, CSharpTypes.ElementName(declared), path) is { } viaVar)
                        return (viaVar, $"{word}: {declared}");
                    return null;
                }
                // With a chain: the type of the first part and, property by property, those of the following ones.
                // («TiendaCafe.Models.Product» isn't a property chain: if that fails, the type by its name.)
                var viaChain = Chain();
                if (viaChain is null && char.IsUpper(word[0]) && CSharpTypes.Find(roots, word, path) is { } named) return (named, null);
                return viaChain;
            }
            catch (Exception ex) { Services.BooLog.Error("type card", ex); return null; }

            (TypeCardInfo, string?)? Chain()
            {
                string? type = CSharpTypes.DeclaredTypeOf(text, chain[0]) ?? (char.IsUpper(chain[0][0]) ? chain[0] : null);
                foreach (var part in chain.Skip(1).Append(word))
                {
                    if (type is null || CSharpTypes.Find(roots, CSharpTypes.ElementName(type), path) is not { } owner) return null;
                    type = owner.Members.FirstOrDefault(m => m.Name == part)?.Type;
                }
                if (type is null || CSharpTypes.Find(roots, CSharpTypes.ElementName(type), path) is not { } last) return null;
                return (last, $"{word}: {type}");
            }
        });
    }

    private static string WordBefore(string text, int end)
    {
        int s = end;
        while (s > 0 && (char.IsLetterOrDigit(text[s - 1]) || text[s - 1] == '_')) s--;
        return text[s..end];
    }

    private void ShowTypeCard(TextEditor ed, TypeCardInfo t, string? label, string? problem)
    {
        CloseTypeCard();
        var root = new StackPanel { MinWidth = 300 };

        if (problem is not null)
        {
            var pb = new TextBlock { Text = problem, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10), FontSize = 12.5 };
            pb.SetResourceReference(TextBlock.ForegroundProperty, "Err");
            root.Children.Add(pb);
        }
        if (label is not null)
        {
            var lb = new TextBlock { Text = label, FontSize = 12.5, Margin = new Thickness(0, 0, 0, 6), TextTrimming = TextTrimming.CharacterEllipsis };
            lb.SetResourceReference(TextBlock.FontFamilyProperty, "Mono");
            lb.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
            root.Children.Add(lb);
        }
        var title = new TextBlock { FontSize = 15, TextWrapping = TextWrapping.Wrap };
        var kind = new Run(KindName(t.Kind) + " ") { FontSize = 12.5 };
        kind.SetResourceReference(TextElement.ForegroundProperty, "TextFaint");
        title.Inlines.Add(kind);
        title.Inlines.Add(new Run(t.Name) { FontWeight = FontWeights.Bold });
        if (t.Base is { } b)
        {
            var br = new Run("  : " + b) { FontSize = 12.5 };
            br.SetResourceReference(TextElement.ForegroundProperty, "TextDim");
            title.Inlines.Add(br);
        }
        title.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        root.Children.Add(title);
        if (t.Summary is { } s)
        {
            var sb = new TextBlock { Text = s, TextWrapping = TextWrapping.Wrap, FontSize = 13, Margin = new Thickness(0, 3, 0, 2) };
            sb.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
            root.Children.Add(sb);
        }

        var list = new StackPanel();
        void Fill(string filter)
        {
            list.Children.Clear();
            foreach (var m in t.Members.Where(m => filter.Length == 0 || m.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) || m.Type.Contains(filter, StringComparison.OrdinalIgnoreCase)))
                list.Children.Add(MemberRow(t, m));
            if (list.Children.Count == 0)
            {
                var empty = new TextBlock { Text = t.Members.Count == 0 ? Loc.T("It has no properties of its own.") : Loc.T("None match."), FontSize = 12.5, Margin = new Thickness(8, 6, 8, 6) };
                empty.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
                list.Children.Add(empty);
            }
        }
        if (t.Members.Count > 10)
        {
            var filterBox = new TextBox { Margin = new Thickness(0, 10, 0, 0), FontSize = 12.5 };
            System.Windows.Automation.AutomationProperties.SetName(filterBox, Loc.T("Filter properties"));
            filterBox.TextChanged += (_, _) => Fill(filterBox.Text.Trim());
            var hint = new TextBlock { Text = Loc.F("Filter {0} properties…", t.Members.Count), IsHitTestVisible = false, Margin = new Thickness(10, 10, 0, 0), FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
            hint.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
            filterBox.TextChanged += (_, _) => hint.Visibility = filterBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            var g = new Grid();
            g.Children.Add(filterBox);
            g.Children.Add(hint);
            root.Children.Add(g);
        }
        Fill("");
        var scroll = new ScrollViewer { Content = list, MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(-6, 8, -6, 0) };
        root.Children.Add(scroll);

        var foot = new DockPanel { Margin = new Thickness(0, 10, 0, 0), LastChildFill = false };
        var count = new TextBlock
        {
            Text = t.Members.Count == 1 ? Loc.T("1 property") : Loc.F("{0} properties", t.Members.Count),
            FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
        };
        count.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
        DockPanel.SetDock(count, Dock.Left);
        foot.Children.Add(count);
        var go = new Button
        {
            Content = Loc.F("Go to {0} (F12)", t.Name), Style = (Style)FindResource("GhostButton"),
            Padding = new Thickness(10, 3, 10, 3), MinHeight = 0, FontSize = 12.5, Cursor = Cursors.Hand,
        };
        go.SetResourceReference(Control.ForegroundProperty, "AccentText");
        go.Click += (_, _) => { CloseTypeCard(); Navigate(t.Path, new LspRange(t.Line, 0, t.Line, 0)); };
        DockPanel.SetDock(go, Dock.Right);
        foot.Children.Add(go);
        root.Children.Add(foot);

        var border = new Border
        {
            Child = root, Padding = new Thickness(14, 12, 14, 10), CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1), MaxWidth = 560, Margin = new Thickness(0, 0, 12, 12),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 14, ShadowDepth = 3, Opacity = 0.35 },
        };
        border.SetResourceReference(Border.BackgroundProperty, "Panel");
        border.SetResourceReference(TextElement.FontFamilyProperty, "UiFont"); // otherwise it inherits the code font
        border.SetResourceReference(Border.BorderBrushProperty, "LineStrong");
        TextOptions.SetTextFormattingMode(border, TextFormattingMode.Ideal);

        _typePopup = new Popup
        {
            Child = border, AllowsTransparency = true, StaysOpen = true, PlacementTarget = ed.TextArea.TextView,
            Placement = PlacementMode.MousePoint, HorizontalOffset = 4, VerticalOffset = 10, PopupAnimation = PopupAnimation.Fade,
        };
        border.MouseLeave += (_, _) => ScheduleTypeCardClose(ed);
        border.MouseEnter += (_, _) => _typePopupCloser?.Stop();
        _typePopup.IsOpen = true;
    }

    private Button MemberRow(TypeCardInfo t, TypeMember m)
    {
        var name = new TextBlock { FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis };
        name.SetResourceReference(TextBlock.FontFamilyProperty, "Mono");
        var n = new Run(m.Name);
        n.SetResourceReference(TextElement.ForegroundProperty, "Text");
        name.Inlines.Add(n);
        if (m.Type.Length > 0)
        {
            var ty = new Run((t.Kind == "enum" ? " " : ": ") + m.Type);
            ty.SetResourceReference(TextElement.ForegroundProperty, "AccentText");
            name.Inlines.Add(ty);
        }
        if (m.From is { } from)
        {
            var fr = new Run("   " + Loc.F("from {0}", from)) { FontSize = 11.5 };
            fr.SetResourceReference(TextElement.ForegroundProperty, "TextFaint");
            name.Inlines.Add(fr);
        }
        var panel = new StackPanel();
        panel.Children.Add(name);
        if (m.Summary is { } s)
        {
            var sum = new TextBlock { Text = s, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 0) };
            sum.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
            panel.Children.Add(sum);
        }
        var row = new Button
        {
            Content = panel, Style = (Style)FindResource("GhostButton"), HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(6, 4, 6, 4), MinHeight = 0, Cursor = Cursors.Hand,
            ToolTip = Loc.T("Go to this property"),
        };
        System.Windows.Automation.AutomationProperties.SetName(row, m.Type.Length > 0 ? $"{m.Name}: {m.Type}" : m.Name);
        var path = m.From is null ? t.Path : null;
        row.Click += (_, _) =>
        {
            CloseTypeCard();
            if (path is not null) Navigate(path, new LspRange(m.Line, 0, m.Line, 0));
            else if (CSharpTypes.Where(_vm.AllRoots, m.From!).FirstOrDefault() is { Path: not null } b)
            {
                // Inherited: it's in the base's file.
                var found = CSharpTypes.Find(_vm.AllRoots, m.From!, b.Path);
                var line = found?.Members.FirstOrDefault(x => x.Name == m.Name)?.Line ?? b.Line;
                Navigate(found?.Path ?? b.Path, new LspRange(line, 0, line, 0));
            }
        };
        return row;
    }

    private static string KindName(string kind) => kind switch
    {
        "class" => Loc.T("class"),
        "record" => "record",
        "struct" => "struct",
        "interface" => Loc.T("interface"),
        "enum" => "enum",
        _ => kind,
    };

    /// <summary>The mouse left: it closes unless it comes back to the card right away (you can move from the text to the card).</summary>
    private void ScheduleTypeCardClose(TextEditor ed)
    {
        if (_typePopup is null) return;
        _typePopupCloser ??= new DispatcherTimer(DispatcherPriority.Input, Dispatcher) { Interval = TimeSpan.FromMilliseconds(450) };
        _typePopupCloser.Stop();
        _typePopupCloser.Tick -= CloserTick;
        _typePopupCloser.Tick += CloserTick;
        _typePopupCloser.Start();
    }

    private void CloserTick(object? sender, EventArgs e)
    {
        _typePopupCloser?.Stop();
        if (_typePopup?.Child is FrameworkElement c && (c.IsMouseOver || c.IsKeyboardFocusWithin)) return;
        CloseTypeCard();
    }

    private void CloseTypeCard()
    {
        _typePopupCloser?.Stop();
        if (_typePopup is not null) _typePopup.IsOpen = false;
        _typePopup = null;
    }

    /// <summary>F12 with no answer from the server: if it's a project type (or a variable of that type), go to it.</summary>
    private async Task<bool> GoToTypeAsync(TextEditor ed, string path, int offset, bool viaVariable)
    {
        if (!IsCSharpLike(path) || ed.Document is not { } doc) return false;
        var (_, word) = WordAt(doc, offset);
        if (word.Length == 0) return false;
        var roots = _vm.AllRoots.ToList();
        var text = doc.Text;
        var hits = await Task.Run(() =>
        {
            var direct = CSharpTypes.Where(roots, word);
            if (direct.Count > 0 || !viaVariable) return direct;
            return CSharpTypes.DeclaredTypeOf(text, word) is { } declared ? CSharpTypes.Where(roots, CSharpTypes.ElementName(declared)) : [];
        });
        if (hits.Count == 0) return false;
        if (hits.Count == 1) Navigate(hits[0].Path, new LspRange(hits[0].Line, 0, hits[0].Line, 0));
        else ShowLocations(Loc.F("Which of these is “{0}”?", word), [.. hits.Select(h => new LspLocation(h.Path, new LspRange(h.Line, 0, h.Line, 0)))]);
        return true;
    }
}
