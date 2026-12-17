using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Boo.Workspace;

/// <summary>
/// Ctrl+F: where the results are, marked on the editor's scroll bar (like in VS Code or Visual Studio).
/// One line per result at its height in the file; the one for the current result, stronger. They go away when the search closes.
/// It's a layer over the bar that doesn't take the mouse: the bar keeps working the same.
/// </summary>
public partial class WorkspaceWindow
{
    private Canvas? _findMarks;
    private int[] _findOffsets = [];
    private int _findCurrent = -1;

    private void InitFindMarks()
    {
        if (Editor.Parent is not Panel host) return;
        _findMarks = new Canvas { IsHitTestVisible = false, ClipToBounds = true };
        Panel.SetZIndex(_findMarks, 1);
        _findMarks.SetBinding(VisibilityProperty, new System.Windows.Data.Binding(nameof(Visibility)) { Source = Editor });
        host.Children.Insert(host.Children.IndexOf(Editor) + 1, _findMarks);

        // The height of each line depends on the bar's size and the file's length (with word wrap, it changes)
        Editor.SizeChanged += (_, _) => DrawFindMarks();
        Editor.TextArea.TextView.DocumentChanged += (_, _) => SetFindMarks([], -1);
        Editor.TextArea.TextView.VisualLinesChanged += (_, _) => { if (_findOffsets.Length > 0) DrawFindMarks(); };
        _find.Unloaded += (_, _) => SetFindMarks([], -1); // the search has closed
    }

    /// <summary>The results (positions in the text) and which is the current one (-1 if none).</summary>
    private void SetFindMarks(int[] offsets, int current)
    {
        _findOffsets = offsets;
        _findCurrent = current;
        DrawFindMarks();
    }

    private void DrawFindMarks()
    {
        if (_findMarks is null) return;
        _findMarks.Children.Clear();
        if (_findOffsets.Length == 0 || Editor.Document is not { } doc || doc.LineCount == 0) return;

        // Where the part the bar runs along is (without the arrows), in the layer's coordinates
        Rect lane;
        var scroller = Editor.Template?.FindName("PART_ScrollViewer", Editor) as ScrollViewer;
        var bar = scroller?.Template?.FindName("PART_VerticalScrollBar", scroller) as ScrollBar;
        FrameworkElement? track = bar?.Track;
        try
        {
            lane = track is { IsVisible: true, ActualHeight: > 20 }
                ? track.TransformToVisual(_findMarks).TransformBounds(new Rect(0, 0, track.ActualWidth, track.ActualHeight))
                : new Rect(_findMarks.ActualWidth - 12, 0, 12, _findMarks.ActualHeight); // short file: no bar, at the edge
        }
        catch (InvalidOperationException) { return; } // not on screen yet
        if (lane.Height < 20 || lane.Width < 2) return;

        var view = Editor.TextArea.TextView;
        double total = Math.Max(1, view.DocumentHeight);
        double Y(int offset)
        {
            var line = doc.GetLineByOffset(Math.Min(offset, doc.TextLength)).LineNumber;
            double top;
            try { top = view.GetVisualTopByDocumentLine(line); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { top = (line - 1.0) / doc.LineCount * total; }
            return lane.Top + Math.Min(1, top / total) * (lane.Height - 3);
        }

        var brush = (Brush)FindResource("Accent");
        double width = Math.Max(4, lane.Width - 4), left = lane.Left + (lane.Width - width) / 2;
        // Several on the same pixel row: just one (in files with thousands of results)
        var drawn = new HashSet<int>();
        for (int i = 0; i < _findOffsets.Length; i++)
        {
            if (i == _findCurrent) continue;
            var y = Y(_findOffsets[i]);
            if (!drawn.Add((int)y)) continue;
            _findMarks.Children.Add(Mark(left, y, width, 2, brush, 0.7));
        }
        if (_findCurrent >= 0 && _findCurrent < _findOffsets.Length)
            _findMarks.Children.Add(Mark(lane.Left + 1, Y(_findOffsets[_findCurrent]) - 0.5, lane.Width - 2, 3, brush, 1));
    }

    private static Rectangle Mark(double x, double y, double w, double h, Brush fill, double opacity)
    {
        var r = new Rectangle { Width = w, Height = h, Fill = fill, Opacity = opacity, RadiusX = 1, RadiusY = 1 };
        Canvas.SetLeft(r, x);
        Canvas.SetTop(r, y);
        return r;
    }
}
