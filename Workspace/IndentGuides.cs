using System.Windows;
using System.Windows.Media;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Rendering;

namespace Boo.Workspace;

/// <summary>
/// Indent guides, like in VS Code: a thin vertical line at each indent level, to see what each «}» closes.
/// The one for the cursor's block is slightly stronger. Blank lines follow the guide of the surrounding ones.
/// </summary>
public sealed class IndentGuides : IBackgroundRenderer
{
    private const int LookAround = 300; // for blank lines: how far to look for the neighbours' indentation

    private readonly TextEditor _editor;
    private bool _enabled = true;

    public IndentGuides(TextEditor editor)
    {
        _editor = editor;
        editor.TextArea.TextView.BackgroundRenderers.Insert(0, this); // under everything (selection, marks)
        editor.TextArea.Caret.PositionChanged += (_, _) => { if (_enabled) Redraw(); };
    }

    public bool Enabled
    {
        get => _enabled;
        set { _enabled = value; Redraw(); }
    }

    private void Redraw() => _editor.TextArea.TextView.InvalidateLayer(KnownLayer.Background);

    public KnownLayer Layer => KnownLayer.Background;

    public void Draw(TextView view, DrawingContext dc)
    {
        if (!_enabled || view.Document is not { } doc || !view.VisualLinesValid) return;
        int size = Math.Max(1, _editor.Options.IndentationSize);
        double charWidth = view.WideSpaceWidth;
        if (charWidth <= 0) return;

        var guide = Res("IndentGuide", Color.FromArgb(0x30, 0x80, 0x80, 0x80));
        var active = Res("IndentGuideActive", Color.FromArgb(0x70, 0x80, 0x80, 0x80));
        var pen = new Pen(guide, 1); pen.Freeze();
        var activePen = new Pen(active, 1); activePen.Freeze();

        // The cursor's block: the guide just outside its indentation, on the consecutive lines inside it.
        var (activeColumn, activeFrom, activeTo) = ActiveBlock(doc, size);

        foreach (var vl in view.VisualLines)
        {
            var line = vl.FirstDocumentLine;
            int indent = IndentOf(doc, line, size);
            if (indent <= 0) continue;
            double top = vl.VisualTop - view.ScrollOffset.Y;
            double bottom = top + vl.Height;
            for (int col = 0; col < indent; col += size)
            {
                // Half a cell right of the edge: it lands in the middle of that level's first character.
                double x = Math.Round(col * charWidth - view.ScrollOffset.X) + 0.5;
                if (x < 0) continue;
                bool isActive = col == activeColumn && line.LineNumber >= activeFrom && line.LineNumber <= activeTo;
                dc.DrawLine(isActive ? activePen : pen, new Point(x, top), new Point(x, bottom));
            }
        }
    }

    /// <summary>A line's indentation in columns; blank lines, the smallest of their neighbours with text.</summary>
    private static int IndentOf(TextDocument doc, DocumentLine line, int size)
    {
        var own = Leading(doc, line, size);
        if (own.HasText) return own.Columns;
        int above = -1, below = -1;
        for (var l = line.PreviousLine; l is not null && line.LineNumber - l.LineNumber <= LookAround; l = l.PreviousLine)
        {
            var w = Leading(doc, l, size);
            if (w.HasText) { above = w.Columns; break; }
        }
        for (var l = line.NextLine; l is not null && l.LineNumber - line.LineNumber <= LookAround; l = l.NextLine)
        {
            var w = Leading(doc, l, size);
            if (w.HasText) { below = w.Columns; break; }
        }
        if (above < 0 || below < 0) return 0;
        return Math.Min(above, below);
    }

    /// <summary>Leading whitespace columns (a tab goes to the next stop) and whether the line has text.</summary>
    private static (int Columns, bool HasText) Leading(TextDocument doc, DocumentLine line, int size)
    {
        int col = 0;
        for (int i = line.Offset; i < line.EndOffset; i++)
        {
            char c = doc.GetCharAt(i);
            if (c == ' ') col++;
            else if (c == '\t') col += size - col % size;
            else return (col, true);
        }
        return (col, false);
    }

    /// <summary>Column of the guide for the cursor's block, and from which line to which line it runs.</summary>
    private (int Column, int From, int To) ActiveBlock(TextDocument doc, int size)
    {
        var caretLine = doc.GetLineByNumber(Math.Clamp(_editor.TextArea.Caret.Line, 1, doc.LineCount));
        int indent = IndentOf(doc, caretLine, size);
        if (indent <= 0) return (-1, 0, 0);
        int column = (indent - 1) / size * size; // the last guide crossing this line
        int from = caretLine.LineNumber, to = caretLine.LineNumber;
        for (var l = caretLine.PreviousLine; l is not null && IndentOf(doc, l, size) > column; l = l.PreviousLine) from = l.LineNumber;
        for (var l = caretLine.NextLine; l is not null && IndentOf(doc, l, size) > column; l = l.NextLine) to = l.LineNumber;
        return (column, from, to);
    }

    private static Brush Res(string key, Color fallback) =>
        Application.Current?.TryFindResource(key) as Brush ?? new SolidColorBrush(fallback);
}
