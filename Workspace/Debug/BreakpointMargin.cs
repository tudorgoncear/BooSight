using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Rendering;

namespace Boo.Workspace.Debug;

/// <summary>Where breakpoints are and where the debugger is stopped (the window knows).</summary>
public interface IBreakpointHost
{
    bool HasBreakpoint(string path, int line);
    void ToggleBreakpoint(string path, int line);
    /// <summary>The line where the debugger is stopped in that file (or null).</summary>
    int? StoppedLine(string path);
    /// <summary>The breakpoint only stops if a condition holds.</summary>
    bool HasCondition(string path, int line);
    /// <summary>Right click in the margin: set or change that breakpoint's condition.</summary>
    void EditCondition(string path, int line, System.Windows.FrameworkElement anchor, double y);
}

/// <summary>
/// The breakpoint margin, left of the line numbers: a click sets or removes a red dot
/// (also F9). When the debugger stops, the line is marked with an arrow and a yellow background.
/// </summary>
public sealed class BreakpointMargin : AbstractMargin
{
    private readonly Func<string?> _path;
    private readonly IBreakpointHost _host;
    private readonly LineRenderer _renderer;

    public BreakpointMargin(Func<string?> path, IBreakpointHost host)
    {
        _path = path;
        _host = host;
        _renderer = new LineRenderer(this);
        Cursor = Cursors.Hand;
        ToolTip = Loc.T("Breakpoint: click to toggle (F9); right-click: stop only when a condition holds");
    }

    protected override Size MeasureOverride(Size availableSize) => new(16, 0);

    protected override void OnTextViewChanged(TextView? oldTextView, TextView? newTextView)
    {
        if (oldTextView is not null) { oldTextView.VisualLinesChanged -= Redraw; oldTextView.BackgroundRenderers.Remove(_renderer); }
        base.OnTextViewChanged(oldTextView, newTextView);
        if (newTextView is not null) { newTextView.VisualLinesChanged += Redraw; newTextView.BackgroundRenderers.Add(_renderer); }
        InvalidateVisual();
    }

    private void Redraw(object? sender, EventArgs e) => InvalidateVisual();

    public void Refresh()
    {
        InvalidateVisual();
        TextView?.InvalidateLayer(KnownLayer.Background);
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight)); // to receive clicks
        if (TextView is not { VisualLinesValid: true } tv || _path() is not { } path) return;
        var red = TryFindResource("Err") as Brush ?? Brushes.IndianRed;
        var yellow = TryFindResource("Accent") as Brush ?? Brushes.Gold;
        int? stopped = _host.StoppedLine(path);
        foreach (var vl in tv.VisualLines)
        {
            int line = vl.FirstDocumentLine.LineNumber;
            double top = vl.GetTextLineVisualYPosition(vl.TextLines[0], VisualYPosition.TextTop) - tv.VerticalOffset;
            double h = vl.TextLines[0].Height;
            if (_host.HasBreakpoint(path, line))
            {
                dc.DrawEllipse(red, null, new Point(8, top + h / 2), 5, 5);
                // With a condition: a white «=» inside
                if (_host.HasCondition(path, line))
                {
                    var pen = new Pen(Brushes.White, 1.2);
                    dc.DrawLine(pen, new Point(5.5, top + h / 2 - 1.5), new Point(10.5, top + h / 2 - 1.5));
                    dc.DrawLine(pen, new Point(5.5, top + h / 2 + 1.5), new Point(10.5, top + h / 2 + 1.5));
                }
            }
            if (stopped == line)
            {
                var g = Geometry.Parse(FormattableString.Invariant($"M2,{top + h / 2 - 4} L9,{top + h / 2 - 4} L14,{top + h / 2} L9,{top + h / 2 + 4} L2,{top + h / 2 + 4} Z"));
                dc.DrawGeometry(yellow, new Pen(Brushes.Black, 0.6), g);
            }
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (TextView is not { } tv || _path() is not { } path) return;
        var pos = tv.GetPositionFloor(new Point(0, e.GetPosition(tv).Y + tv.VerticalOffset));
        if (pos is null) return;
        _host.ToggleBreakpoint(path, pos.Value.Line);
        e.Handled = true;
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        if (TextView is not { } tv || _path() is not { } path) return;
        var y = e.GetPosition(tv).Y;
        var pos = tv.GetPositionFloor(new Point(0, y + tv.VerticalOffset));
        if (pos is null) return;
        _host.EditCondition(path, pos.Value.Line, this, e.GetPosition(this).Y);
        e.Handled = true;
    }

    /// <summary>The background of the line where the debugger is stopped.</summary>
    private sealed class LineRenderer(BreakpointMargin owner) : IBackgroundRenderer
    {
        public KnownLayer Layer => KnownLayer.Background;

        public void Draw(TextView textView, DrawingContext dc)
        {
            if (owner._path() is not { } path || owner._host.StoppedLine(path) is not { } line || textView.Document is not { } doc || line > doc.LineCount) return;
            var dl = doc.GetLineByNumber(line);
            var color = owner.TryFindResource("Accent") is SolidColorBrush b ? b.Color : Colors.Gold;
            var fill = new SolidColorBrush(Color.FromArgb(48, color.R, color.G, color.B));
            foreach (var r in BackgroundGeometryBuilder.GetRectsForSegment(textView, dl, true))
                dc.DrawRectangle(fill, null, new Rect(0, r.Top, textView.ActualWidth, r.Height));
        }
    }
}
