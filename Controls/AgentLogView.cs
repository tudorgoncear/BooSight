using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace Boo.Controls;

/// <summary>
/// The AI's terminal tab: the commands it runs and what they return, as they arrive, looking like a
/// terminal (code background and font, «❯» in yellow, errors in red). Read-only: you can select and copy,
/// but not type. Scrolls down with each new command, unless you scrolled up to look at something earlier.
/// </summary>
public sealed class AgentLogView : RichTextBox
{
    private const int MaxBlocks = 300; // the oldest lines are dropped so it doesn't grow forever (or stutter)

    public AgentLogView()
    {
        IsReadOnly = true;
        IsReadOnlyCaretVisible = false;
        BorderThickness = new Thickness(0);
        Padding = new Thickness(8, 6, 8, 6);
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        FocusVisualStyle = null;
        Cursor = System.Windows.Input.Cursors.IBeam;
        SetResourceReference(BackgroundProperty, "CodeBg");
        SetResourceReference(ForegroundProperty, "CodeInk");
        SetResourceReference(FontFamilyProperty, "Mono");
        SetResourceReference(SelectionBrushProperty, "Accent");
        FontSize = 13;
        if (TryFindResource("ReadMenu") is ContextMenu menu) ContextMenu = menu;

        Document = new FlowDocument { PagePadding = new Thickness(0) };
        Document.SetResourceReference(FlowDocument.FontFamilyProperty, "Mono");
        Document.FontSize = 13;
    }

    /// <summary>A rule with the time and the AI when a new turn starts.</summary>
    public void AddTurnHeader(string text) =>
        Append(new Paragraph(Brushed(new Run($"── {text} ──"), "TextFaint")) { Margin = new Thickness(0, 12, 0, 6) });

    /// <summary>«# what it says it's doing» and below it «❯ command».</summary>
    public void AddCommand(string command, string? description, bool background)
    {
        var p = new Paragraph { Margin = new Thickness(0, 8, 0, 2) };
        if (!string.IsNullOrWhiteSpace(description))
        {
            p.Inlines.Add(Brushed(new Run("# " + description.Trim()), "TextFaint"));
            p.Inlines.Add(new LineBreak());
        }
        p.Inlines.Add(Brushed(new Run("❯ ") { FontWeight = FontWeights.Bold }, "AccentText"));
        p.Inlines.Add(new Run(command.Trim()) { FontWeight = FontWeights.Bold });
        if (background) p.Inlines.Add(Brushed(new Run(Loc.T("  (in the background)")), "TextFaint"));
        Append(p);
    }

    /// <summary>What the command returned (trimmed if huge). In red if it failed.</summary>
    public void AddOutput(string output, bool isError)
    {
        var text = output.Replace("\r\n", "\n").TrimEnd();
        // Strip colour codes from the output (here it's painted with BooSight's colours).
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\x1B\[[0-9;?]*[ -/]*[@-~]", "");
        var lines = text.Split('\n');
        const int max = 400;
        if (lines.Length > max) text = string.Join('\n', lines.Take(max)) + Loc.F("\n… and {0} more lines", lines.Length - max);
        // A single huge line (a minified bundle, a JSON) also weighs: cut it by characters.
        const int maxChars = 20_000;
        if (text.Length > maxChars) text = text[..maxChars] + Loc.F("\n… and {0} more characters", text.Length - maxChars);

        var p = new Paragraph { Margin = new Thickness(0, 0, 0, 2) };
        if (text.Length == 0) p.Inlines.Add(Brushed(new Run(Loc.T("(no output)")), "TextFaint"));
        else
        {
            var run = new Run(text);
            if (isError) Brushed(run, "Err");
            p.Inlines.Add(run);
        }
        if (isError)
        {
            p.Inlines.Add(new LineBreak());
            p.Inlines.Add(Brushed(new Run(Loc.T("✗ failed")) { FontWeight = FontWeights.Bold }, "Err"));
        }
        Append(p);
    }

    public void AddNote(string text) => Append(new Paragraph(Brushed(new Run(text), "TextFaint")) { Margin = new Thickness(0, 0, 0, 4) });

    private void Append(Block block)
    {
        // If you were at the very bottom, keep scrolling; if you scrolled up to read something, don't move it.
        bool atEnd = VerticalOffset + ViewportHeight >= ExtentHeight - 24;
        Document.Blocks.Add(block);
        while (Document.Blocks.Count > MaxBlocks) Document.Blocks.Remove(Document.Blocks.FirstBlock);
        if (atEnd) Dispatcher.BeginInvoke(ScrollToEnd, System.Windows.Threading.DispatcherPriority.Background);
    }

    private static T Brushed<T>(T inline, string key) where T : TextElement
    {
        inline.SetResourceReference(TextElement.ForegroundProperty, key);
        return inline;
    }
}
