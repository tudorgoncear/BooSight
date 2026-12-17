using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Boo.Models;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Rendering;

namespace Boo.Workspace;

/// <summary>
/// «Blame of the why»: git blame says who changed a line; this says WHY. A yellow dot shows in the editor margin
/// on lines that come from a decision explained in BooSight. Hovering the dot or the line shows
/// what was decided, when, by whom, why and what was ruled out; one click opens the whole explanation.
///
/// How the lines are found: first the explanation's code snippet is searched for in the file (even if it
/// moved, since it's searched by content); if it doesn't appear, the lines the AI gave («path:12-24») are used.
/// </summary>
public sealed class WhyMarks
{
    private const int MaxChars = 600_000;

    private readonly TextEditor _editor;
    private readonly Func<IEnumerable<Explanation>> _source;
    private readonly Action<Explanation> _open;
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private readonly Margin _margin;
    private readonly ToolTip _tip = new() { Placement = PlacementMode.Mouse };

    private string? _fullPath;
    private string? _relPath;
    private string? _project;

    /// <summary>Per line (1…n), the explanations covering it, most recent first.</summary>
    private Dictionary<int, List<Explanation>> _byLine = [];
    /// <summary>First line of each block: the dot goes there; on the rest, only the thin bar.</summary>
    private HashSet<int> _starts = [];

    public WhyMarks(TextEditor editor, Func<IEnumerable<Explanation>> source, Action<Explanation> open)
    {
        _editor = editor;
        _source = source;
        _open = open;
        _margin = new Margin(this) { Margin = new Thickness(2, 0, 2, 0) };
        // Goes before the change marks: why dot | numbers | green bar | code.
        editor.TextArea.LeftMargins.Insert(0, _margin);

        _debounce.Tick += (_, _) => { _debounce.Stop(); Recompute(); };
        editor.TextChanged += (_, _) => { if (_fullPath is not null) { _debounce.Stop(); _debounce.Start(); } };
        editor.TextArea.TextView.MouseHover += OnTextHover;
        editor.TextArea.TextView.MouseHoverStopped += (_, _) => _tip.IsOpen = false;
    }

    /// <summary>The open file (null = none or a diff). project: the name the AI registers it under.</summary>
    public void SetDocument(string? fullPath, string? relPath, string? project)
    {
        _fullPath = fullPath;
        _relPath = relPath;
        _project = project;
        Recompute();
    }

    /// <summary>An explanation arrived or changed: recalculate (if it's about this file).</summary>
    public void Refresh() { if (_fullPath is not null) { _debounce.Stop(); _debounce.Start(); } }

    /// <summary>The decisions explained on that line of the open file (the palette: «Why is this line like this?»).</summary>
    public IReadOnlyList<Explanation> At(int line) => _byLine.TryGetValue(line, out var list) ? list : [];

    private void Recompute()
    {
        _byLine = [];
        _starts = [];
        var text = _editor.Document?.Text;
        if (_fullPath is not null && text is not null && text.Length <= MaxChars)
        {
            var lines = text.Split('\n');
            foreach (var e in _source().OrderByDescending(x => x.CreatedAt))
            {
                if (!IsAbout(e)) continue;
                var range = FindSnippet(e.CodeSnippet, lines) ?? FromLines(e, lines.Length);
                if (range is not { } r) continue;
                _starts.Add(r.From);
                for (int n = r.From; n <= r.To; n++)
                {
                    if (!_byLine.TryGetValue(n, out var list)) _byLine[n] = list = [];
                    list.Add(e);
                }
            }
        }
        _margin.InvalidateVisual();
    }

    // ───────────── Is this explanation about this file? ─────────────

    private bool IsAbout(Explanation e)
    {
        bool sameProject = _project is null || string.Equals(e.Project, _project, StringComparison.OrdinalIgnoreCase);
        foreach (var f in e.Files.Concat(e.Lines.Select(l => SplitLines(l).Path)))
        {
            var p = Norm(f);
            if (p.Length == 0) continue;
            // Absolute path: valid even if the project has a different name.
            if (Path.IsPathRooted(f) && string.Equals(p, Norm(_fullPath!), StringComparison.OrdinalIgnoreCase)) return true;
            if (sameProject && SamePath(p)) return true;
        }
        return false;
    }

    /// <summary>«Services/X.cs» matches the relative path or the end of the full path.</summary>
    private bool SamePath(string p)
    {
        var rel = Norm(_relPath ?? "");
        var full = Norm(_fullPath!);
        if (string.Equals(p, rel, StringComparison.OrdinalIgnoreCase)) return true;
        if (rel.EndsWith("/" + p, StringComparison.OrdinalIgnoreCase) || p.EndsWith("/" + rel, StringComparison.OrdinalIgnoreCase)) return true;
        return full.EndsWith("/" + p, StringComparison.OrdinalIgnoreCase);
    }

    private static string Norm(string p) => p.Trim().Replace('\\', '/').TrimStart('.', '/');

    // ───────────── Which lines? ─────────────

    private static readonly Regex LinesRx = new(@"^(?<path>.*?)(?::|#L)(?<a>[0-9]{1,7})(?:\s*[-–]\s*L?(?<b>[0-9]{1,7}))?$", RegexOptions.Compiled);

    private static (string Path, int From, int To) SplitLines(string s)
    {
        var m = LinesRx.Match(s.Trim());
        if (!m.Success) return (s, 0, 0);
        // The AI writes this: weird numbers (huge, from another script) are ignored instead of crashing the editor.
        if (!int.TryParse(m.Groups["a"].Value, out var a)) return (s, 0, 0);
        int b = m.Groups["b"].Success && int.TryParse(m.Groups["b"].Value, out var bb) ? bb : a;
        return (m.Groups["path"].Value, Math.Min(a, b), Math.Max(a, b));
    }

    /// <summary>The lines the AI gave for this file (they may have moved by now: that's why this comes after the snippet).</summary>
    private (int From, int To)? FromLines(Explanation e, int count)
    {
        foreach (var l in e.Lines)
        {
            var (path, from, to) = SplitLines(l);
            if (from <= 0 || !(SamePath(Norm(path)) || (Path.IsPathRooted(path) && string.Equals(Norm(path), Norm(_fullPath!), StringComparison.OrdinalIgnoreCase))))
                continue;
            if (from > count) continue;
            return (from, Math.Min(to, count));
        }
        return null;
    }

    /// <summary>
    /// Finds the explanation's snippet in the file, by content. AIs often summarise the snippet (they drop
    /// lines, change whitespace), so it isn't required to be whole or contiguous: its substantive lines are searched
    /// (ignoring whitespace) and the file region, not much longer than the snippet, where most of them appear wins.
    /// At least 40% must appear.
    /// </summary>
    internal static (int From, int To)? FindSnippet(string? snippet, string[] file)
    {
        if (string.IsNullOrWhiteSpace(snippet)) return null;
        var snip = snippet.Replace("\r", "").Split('\n');
        var where = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (int i = 0; i < file.Length; i++)
        {
            var k = Key(file[i]);
            if (k is null) continue;
            if (!where.TryGetValue(k, out var list)) where[k] = list = [];
            list.Add(i);
        }

        var hits = new List<(int Line, int Part)>();
        int meaningful = 0;
        for (int j = 0; j < snip.Length; j++)
        {
            var k = Key(snip[j]);
            if (k is null) continue;
            meaningful++;
            if (!where.TryGetValue(k, out var at) || at.Count > 20) continue; // very repeated lines say nothing
            foreach (var i in at) hits.Add((i, j));
        }
        if (meaningful == 0 || hits.Count == 0) return null;
        hits.Sort((x, y) => x.Line.CompareTo(y.Line));

        int span = Math.Max(snip.Length * 3, 15);
        int need = meaningful == 1 ? 1 : Math.Max(2, (int)Math.Ceiling(meaningful * 0.4));
        var count = new Dictionary<int, int>();
        int best = 0, bestFrom = 0, bestTo = 0;
        for (int l = 0, r = 0; r < hits.Count; r++)
        {
            count[hits[r].Part] = count.GetValueOrDefault(hits[r].Part) + 1;
            while (hits[r].Line - hits[l].Line > span)
            {
                if (--count[hits[l].Part] == 0) count.Remove(hits[l].Part);
                l++;
            }
            if (count.Count > best) { best = count.Count; bestFrom = hits[l].Line; bestTo = hits[r].Line; }
        }
        if (best < need) return null;
        return (bestFrom + 1, bestTo + 1);
    }

    /// <summary>The line without whitespace or diff marks; null if it has no substance («{», «});», empty…).</summary>
    private static string? Key(string line)
    {
        var t = line.Trim();
        if (t.StartsWith("+ ") || t.StartsWith("- ")) t = t[2..];
        t = Regex.Replace(t, @"\s+", "");
        if (t.Length < 6 || t.All(c => !char.IsLetterOrDigit(c))) return null;
        return t;
    }

    // ───────────── What shows on hover ─────────────

    private void OnTextHover(object sender, MouseEventArgs e)
    {
        if (_byLine.Count == 0) return;
        var view = _editor.TextArea.TextView;
        var pos = view.GetPositionFloor(e.GetPosition(view) + view.ScrollOffset);
        if (pos is null || !_byLine.TryGetValue(pos.Value.Line, out var list)) return;
        Show(list);
        e.Handled = true;
    }

    private void Show(List<Explanation> list)
    {
        var panel = new StackPanel();
        foreach (var e in list.Take(3))
        {
            if (panel.Children.Count > 0)
                panel.Children.Add(new Border { Height = 1, Margin = new Thickness(0, 10, 0, 10), Background = Res("Line", Color.FromRgb(0x33, 0x33, 0x33)) });
            panel.Children.Add(Card(e));
        }
        if (list.Count > 3) panel.Children.Add(Dim(Loc.F("…and {0} more decisions on this line.", list.Count - 3), 12, new Thickness(0, 8, 0, 0)));
        panel.Children.Add(Dim(Loc.T("Click the yellow dot in the margin to open the whole explanation."), 11.5, new Thickness(0, 10, 0, 0)));
        _tip.Content = panel;
        _tip.IsOpen = true;
    }

    private static UIElement Card(Explanation e)
    {
        var s = new StackPanel();
        var title = new TextBlock { Text = e.Title, FontWeight = FontWeights.Bold, FontSize = 14, TextWrapping = TextWrapping.Wrap };
        title.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        s.Children.Add(title);
        s.Children.Add(Dim($"{e.Agent} · {When(e.CreatedAt)}", 11.5, new Thickness(0, 2, 0, 6)));
        if (!string.IsNullOrWhiteSpace(e.Decision)) s.Children.Add(Labeled(Loc.T("Decided"), e.Decision, 220));
        if (!string.IsNullOrWhiteSpace(e.Reasoning)) s.Children.Add(Labeled(Loc.T("Why"), e.Reasoning, 320));
        if (!string.IsNullOrWhiteSpace(e.Alternatives)) s.Children.Add(Labeled(Loc.T("Ruled out"), e.Alternatives!, 200));
        return s;
    }

    private static TextBlock Labeled(string label, string text, int max)
    {
        var tb = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), FontSize = 12.5 };
        var l = new System.Windows.Documents.Run(label + ": ") { FontWeight = FontWeights.Bold };
        l.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "AccentText");
        tb.Inlines.Add(l);
        tb.Inlines.Add(new System.Windows.Documents.Run(Short(text, max)));
        tb.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        return tb;
    }

    private static TextBlock Dim(string text, double size, Thickness margin)
    {
        var tb = new TextBlock { Text = text, FontSize = size, Margin = margin, TextWrapping = TextWrapping.Wrap };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
        return tb;
    }

    private static string Short(string s, int max)
    {
        s = Regex.Replace(s.Trim(), @"\s+", " ");
        return s.Length <= max ? s : s[..max].TrimEnd() + Loc.T("…");
    }

    private static string When(DateTimeOffset t)
    {
        var d = DateTimeOffset.Now - t;
        if (d.TotalMinutes < 1) return Loc.T("just now");
        if (d.TotalHours < 1) return Loc.F("{0} min ago", (int)d.TotalMinutes);
        if (d.TotalDays < 1) return Loc.F("{0} h ago", (int)d.TotalHours);
        if (d.TotalDays < 2) return "ayer";
        if (d.TotalDays < 30) return Loc.F("{0} days ago", (int)d.TotalDays);
        return t.LocalDateTime.ToString(Loc.T("MMM d, yyyy"), Loc.Culture);
    }

    private static Brush Res(string key, Color fallback) =>
        Application.Current?.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);

    /// <summary>The margin: yellow dot at the start of an explained block and a thin yellow bar on the rest.</summary>
    private sealed class Margin : AbstractMargin
    {
        private readonly WhyMarks _owner;
        private int _hoverLine = -1;

        public Margin(WhyMarks owner)
        {
            _owner = owner;
            Cursor = Cursors.Arrow;
            ToolTipService.SetIsEnabled(this, false);
        }

        protected override Size MeasureOverride(Size availableSize) => new(12, 0);

        protected override void OnRender(DrawingContext dc)
        {
            var view = TextView;
            // Transparent background: that way the margin receives the mouse along its whole height.
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
            if (view is null || !view.VisualLinesValid || _owner._byLine.Count == 0) return;
            var accent = Res("Accent", Color.FromRgb(0xF2, 0xD5, 0x41));
            var line = new SolidColorBrush(Color.FromArgb(0x70, 0xF2, 0xD5, 0x41));
            foreach (var vl in view.VisualLines)
            {
                int n = vl.FirstDocumentLine.LineNumber;
                if (!_owner._byLine.ContainsKey(n)) continue;
                double top = vl.VisualTop - view.ScrollOffset.Y;
                if (_owner._starts.Contains(n))
                {
                    double r = n == _hoverLine ? 4.5 : 3.6;
                    dc.DrawEllipse(accent, null, new Point(6, top + vl.Height / 2), r, r);
                }
                else dc.DrawRectangle(line, null, new Rect(5, top, 2, vl.Height));
            }
        }

        private int LineAt(Point p)
        {
            var view = TextView;
            if (view is null) return -1;
            var vl = view.GetVisualLineFromVisualTop(p.Y + view.ScrollOffset.Y);
            return vl?.FirstDocumentLine.LineNumber ?? -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int n = LineAt(e.GetPosition(this));
            Cursor = _owner._byLine.ContainsKey(n) ? Cursors.Hand : Cursors.Arrow;
            if (n == _hoverLine) return;
            _hoverLine = n;
            InvalidateVisual();
            if (_owner._byLine.TryGetValue(n, out var list)) _owner.Show(list);
            else _owner._tip.IsOpen = false;
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            _hoverLine = -1;
            _owner._tip.IsOpen = false;
            InvalidateVisual();
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            int n = LineAt(e.GetPosition(this));
            if (!_owner._byLine.TryGetValue(n, out var list)) return;
            _owner._tip.IsOpen = false;
            _owner._open(list[0]);
            e.Handled = true;
        }

        protected override void OnTextViewChanged(TextView? oldTextView, TextView? newTextView)
        {
            if (oldTextView is not null) oldTextView.VisualLinesChanged -= Redraw;
            base.OnTextViewChanged(oldTextView, newTextView);
            if (newTextView is not null) newTextView.VisualLinesChanged += Redraw;
        }

        private void Redraw(object? sender, EventArgs e) => InvalidateVisual();
    }
}
