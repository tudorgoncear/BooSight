using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using DiffPlex.DiffBuilder;
using DiffPlex.DiffBuilder.Model;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Rendering;

namespace Boo.Workspace;

/// <summary>
/// Change marks in the editor, like in Visual Studio: added or changed lines with a green background and a green
/// bar in the margin; where lines were deleted, a red line (hovering shows the deleted lines).
/// The current text is compared with a «base» (how it was before the AI or at the last commit) and recalculated
/// as you type.
/// </summary>
public sealed class ChangeMarks
{
    private const int MaxChars = 400_000; // on huge files a diff on every keystroke isn't worth it

    private readonly TextEditor _editor;
    private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly Renderer _renderer;
    private readonly Margin _margin;
    private readonly ToolTip _tip = new() { Placement = System.Windows.Controls.Primitives.PlacementMode.Mouse };
    private string? _baseline;

    /// <summary>Lines (1…n) added or changed.</summary>
    private HashSet<int> _added = [];
    /// <summary>Before which line (1…n+1) something was deleted, and what.</summary>
    private Dictionary<int, string> _removed = [];

    public ChangeMarks(TextEditor editor)
    {
        _editor = editor;
        _renderer = new Renderer(this);
        _margin = new Margin(this);
        editor.TextArea.TextView.BackgroundRenderers.Add(_renderer);
        // The change bar goes at the end of the margins, right before the code.
        _margin.Margin = new Thickness(0, 0, 6, 0);
        editor.TextArea.LeftMargins.Add(_margin);

        _debounce.Tick += (_, _) => { _debounce.Stop(); Recompute(); };
        editor.TextChanged += (_, _) => { if (_baseline is not null) { _debounce.Stop(); _debounce.Start(); } };
        editor.TextArea.TextView.MouseHover += OnHover;
        editor.TextArea.TextView.MouseHoverStopped += (_, _) => _tip.IsOpen = false;
    }

    /// <summary>How the AI left the file (null = compare only with the base, as with git).</summary>
    private string? _aiAfter;
    /// <summary>What the AI did, in lines of <see cref="_aiAfter"/>: the ones it added and before which it deleted.</summary>
    private HashSet<int> _aiAdded = [];
    private Dictionary<int, string> _aiRemoved = [];
    private int _aiLineCount;

    /// <summary>
    /// What to compare with (null = no marks). With <paramref name="aiAfter"/> (how the AI left the file) only what
    /// the AI did and is still there is marked: what you type or delete isn't painted, and what you rewrite stops being marked.
    /// Without it (git), everything that differs from the base is marked.
    /// </summary>
    public void SetBaseline(string? baseline, string? aiAfter = null)
    {
        _baseline = baseline;
        _aiAfter = baseline is null ? null : aiAfter;
        _aiAdded = [];
        _aiRemoved = [];
        if (_baseline is not null && _aiAfter is not null && _baseline.Length <= MaxChars && _aiAfter.Length <= MaxChars)
        {
            // The AI's part is calculated once (it doesn't change as you type).
            (_aiAdded, _aiRemoved, _aiLineCount) = Changes(_baseline, _aiAfter);
        }
        Recompute();
    }

    /// <summary>Lines added in <paramref name="to"/> and what was deleted (before which line of <paramref name="to"/>).</summary>
    private static (HashSet<int> Added, Dictionary<int, string> Removed, int Lines) Changes(string from, string to)
    {
        var added = new HashSet<int>();
        var removed = new Dictionary<int, string>();
        var model = InlineDiffBuilder.Diff(from, to, ignoreWhiteSpace: false);
        int newLine = 0;
        var pending = new List<string>();
        foreach (var l in model.Lines)
        {
            switch (l.Type)
            {
                case ChangeType.Deleted:
                    pending.Add(l.Text ?? "");
                    break;
                case ChangeType.Inserted:
                    newLine++;
                    added.Add(newLine);
                    Flush(newLine);
                    break;
                default:
                    newLine++;
                    Flush(newLine);
                    break;
            }
        }
        Flush(newLine + 1);
        return (added, removed, newLine);

        void Flush(int beforeLine)
        {
            if (pending.Count == 0) return;
            // If the deleted part is replaced by new lines, the line goes above the first of them.
            removed[beforeLine] = string.Join("\n", pending);
            pending.Clear();
        }
    }

    private void Recompute()
    {
        _added = [];
        _removed = [];
        var text = _editor.Document?.Text;
        if (_baseline is not null && text is not null && text.Length <= MaxChars && _baseline.Length <= MaxChars)
        {
            if (_aiAfter is null)
                (_added, _removed, _) = Changes(_baseline, text);
            else if (_aiAdded.Count > 0 || _aiRemoved.Count > 0)
            {
                // Which lines of how the AI left it are still intact in the current text, and where they are.
                var map = new Dictionary<int, int>();
                int a = 0, c = 0;
                // Ignoring whitespace: reindenting or formatting doesn't take the AI's marks away.
                foreach (var l in InlineDiffBuilder.Diff(_aiAfter, text, ignoreWhiteSpace: true).Lines)
                {
                    switch (l.Type)
                    {
                        case ChangeType.Deleted: a++; break;  // you removed or rewrote it: no longer marked
                        case ChangeType.Inserted: c++; break; // you wrote it: it isn't the AI's
                        default: a++; c++; map[a] = c; break;
                    }
                }
                foreach (var n in _aiAdded)
                    if (map.TryGetValue(n, out var now)) _added.Add(now);
                foreach (var (n, removed) in _aiRemoved)
                {
                    if (map.TryGetValue(n, out var now)) _removed[now] = removed;
                    else if (n == _aiLineCount + 1) _removed[c + 1] = removed; // it deleted at the end of the file
                }
            }
        }
        _editor.TextArea.TextView.InvalidateLayer(KnownLayer.Background);
        _margin.InvalidateVisual();
    }

    private void OnHover(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_removed.Count == 0) return;
        var view = _editor.TextArea.TextView;
        var pos = view.GetPositionFloor(e.GetPosition(view) + view.ScrollOffset);
        if (pos is null) return;
        // The line is on the top edge of the row: hovering that line or the one above counts.
        int line = pos.Value.Line;
        string? removed = _removed.GetValueOrDefault(line) ?? _removed.GetValueOrDefault(line + 1);
        if (removed is null) return;

        var lines = removed.Split('\n');
        var shown = lines.Length > 20 ? string.Join("\n", lines.Take(20)) + Loc.F("\n… and {0} more lines", lines.Length - 20) : removed;
        var block = new TextBlock { Text = shown, FontSize = 12.5 };
        block.SetResourceReference(TextBlock.FontFamilyProperty, "Mono");
        block.SetResourceReference(TextBlock.ForegroundProperty, "DiffDelText");
        var title = new TextBlock
        {
            Text = lines.Length == 1 ? Loc.T("Line deleted") : Loc.F("{0} lines deleted", lines.Length),
            FontWeight = FontWeights.Bold, FontSize = 12, Margin = new Thickness(0, 0, 0, 4),
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
        _tip.Content = new StackPanel { Children = { title, block } };
        _tip.IsOpen = true;
        e.Handled = true;
    }

    private static Brush Res(string key, Color fallback) =>
        Application.Current?.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);

    /// <summary>
    /// No background on the code: marks only go in the margin (like VS Code), so code reads and types in its
    /// normal colour and the cursor line is visible. (The class stays in case one day only the jumped-to chunk is tinted.)
    /// </summary>
    private sealed class Renderer(ChangeMarks owner) : IBackgroundRenderer
    {
        public KnownLayer Layer => KnownLayer.Background;

        public void Draw(TextView textView, DrawingContext dc)
        {
            return;
#pragma warning disable CS0162 // deliberately unreachable code (see above)
            if (owner._added.Count == 0 && owner._removed.Count == 0) return;
            var added = Res("DiffAddBg", Color.FromArgb(0x30, 0x4F, 0xE3, 0xA1));
            var removed = Res("Err", Color.FromRgb(0xFF, 0x6B, 0x6B));
            double width = Math.Max(textView.ActualWidth, ((System.Windows.Controls.Primitives.IScrollInfo)textView).ExtentWidth) + textView.ScrollOffset.X;
            foreach (var vl in textView.VisualLines)
            {
                int n = vl.FirstDocumentLine.LineNumber;
                double top = vl.VisualTop - textView.ScrollOffset.Y;
                if (owner._added.Contains(n))
                    dc.DrawRectangle(added, null, new Rect(0, top, width, vl.Height));
                if (owner._removed.ContainsKey(n))
                    dc.DrawRectangle(removed, null, new Rect(0, top - 1, width, 2));
                // Deleted at the end of the file: line under the last row.
                if (vl.LastDocumentLine.NextLine is null && owner._removed.ContainsKey(n + 1))
                    dc.DrawRectangle(removed, null, new Rect(0, top + vl.Height - 1, width, 2));
            }
#pragma warning restore CS0162
        }
    }

    /// <summary>Thin bar in the margin: green for added, red triangle where something was deleted.</summary>
    private sealed class Margin(ChangeMarks owner) : AbstractMargin
    {
        protected override Size MeasureOverride(Size availableSize) => new(6, 0);

        protected override void OnRender(DrawingContext dc)
        {
            var view = TextView;
            if (view is null || !view.VisualLinesValid) return;
            // Duller tones than Ok/Err: visible (over 3:1) without shouting louder than the code.
            var green = Res("DiffAddMark", Color.FromRgb(0x36, 0x8F, 0x67));
            var red = Res("DiffDelMark", Color.FromRgb(0xC3, 0x54, 0x54));
            foreach (var vl in view.VisualLines)
            {
                int n = vl.FirstDocumentLine.LineNumber;
                double top = vl.VisualTop - view.ScrollOffset.Y;
                if (owner._added.Contains(n)) dc.DrawRectangle(green, null, new Rect(1, top, 3, vl.Height));
                if (owner._removed.ContainsKey(n)) DrawWedge(dc, red, top);
                if (vl.LastDocumentLine.NextLine is null && owner._removed.ContainsKey(n + 1)) DrawWedge(dc, red, top + vl.Height);
            }
        }

        private static void DrawWedge(DrawingContext dc, Brush brush, double y)
        {
            var g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(new Point(0, y - 4), true, true);
                c.LineTo(new Point(6, y), true, false);
                c.LineTo(new Point(0, y + 4), true, false);
            }
            g.Freeze();
            dc.DrawGeometry(brush, null, g);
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
