using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MdTable = Markdig.Extensions.Tables.Table;
using WpfTable = System.Windows.Documents.Table;

namespace Boo.Controls;

/// <summary>
/// Shows Markdown (what AIs answer) in the theme's colours: headings, bold/italic, code,
/// lists, tables, quotes and links. It's a read-only RichTextBox, so the text can be selected and copied.
/// </summary>
public sealed class MarkdownView : RichTextBox
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables()
        .UseEmphasisExtras()
        .UseAutoLinks()
        .UseTaskLists()
        .Build();

    public static readonly DependencyProperty MarkdownProperty = DependencyProperty.Register(
        nameof(Markdown), typeof(string), typeof(MarkdownView),
        new PropertyMetadata(null, (d, _) => ((MarkdownView)d).Render()));

    public string? Markdown
    {
        get => (string?)GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    /// <summary>
    /// A file path in the text was clicked («src/Program.cs», «Orders.cs:42»): the project window opens it in the editor.
    /// Returns false if it wasn't found.
    /// </summary>
    public static event Func<MarkdownView, string, int?, bool>? PathClicked;

    /// <summary>Notifies the windows; the one containing this text opens the file. false if none found it.</summary>
    private bool RaisePath(string path, int? line) =>
        PathClicked?.GetInvocationList().Cast<Func<MarkdownView, string, int?, bool>>().Any(h => h(this, path, line)) == true;

    /// <summary>A link that looks like one (hand, underline on hover) and opens with one click, without relying on the RichTextBox's navigation.</summary>
    private static Hyperlink Link(Hyperlink h, Action open, string tip)
    {
        h.Cursor = System.Windows.Input.Cursors.Hand;
        h.ToolTip = tip;
        h.TextDecorations = null;
        h.MouseEnter += (_, _) => h.TextDecorations = TextDecorations.Underline;
        h.MouseLeave += (_, _) => h.TextDecorations = null;
        h.Click += (_, e) => { open(); e.Handled = true; };
        return h;
    }

    /// <summary>Web and mail only: a «file:», «\\server\» or «search-ms:» link in an AI's text must not open anything.</summary>
    private static bool IsSafe(Uri? uri) => uri is { IsAbsoluteUri: true } && uri.Scheme is "http" or "https" or "mailto";

    private static void OpenUrl(Uri? uri)
    {
        if (!IsSafe(uri)) { System.Media.SystemSounds.Beep.Play(); return; }
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); } catch { /* sin navegador */ }
    }

    public MarkdownView()
    {
        IsReadOnly = true;
        IsDocumentEnabled = true; // enlaces clicables
        BorderThickness = new Thickness(0);
        Background = Brushes.Transparent;
        Padding = new Thickness(0);
        FocusVisualStyle = null;
        Cursor = System.Windows.Input.Cursors.IBeam;
        SetResourceReference(ForegroundProperty, "Text");
        SetResourceReference(SelectionBrushProperty, "Accent");
        if (TryFindResource("ReadMenu") is ContextMenu menu) ContextMenu = menu;
        AddHandler(Hyperlink.RequestNavigateEvent, new System.Windows.Navigation.RequestNavigateEventHandler((_, e) =>
        {
            OpenUrl(e.Uri);
            e.Handled = true;
        }));
    }

    private void Render()
    {
        var doc = new FlowDocument { PagePadding = new Thickness(0), TextAlignment = TextAlignment.Left };
        doc.SetResourceReference(FlowDocument.FontFamilyProperty, "UiFont");
        doc.SetResourceReference(FlowDocument.ForegroundProperty, "Text");
        doc.FontSize = FontSize;

        // The output of «/usage» is plain text with a known shape: shown as a panel (bars, periods…).
        if (UsageReport.Looks(Markdown ?? ""))
        {
            foreach (var b in UsageReport.Build(Markdown!, FontSize)) doc.Blocks.Add(b);
        }
        else
        {
            var md = Markdig.Markdown.Parse(Markdown ?? "", Pipeline);
            AddBlocks(doc.Blocks, md);
        }
        if (doc.Blocks.LastBlock is { } last) last.Margin = new Thickness(last.Margin.Left, last.Margin.Top, last.Margin.Right, 0);
        // A heading at the start needs no space above: the gap between messages already provides it.
        if (doc.Blocks.FirstBlock is { } first) first.Margin = new Thickness(first.Margin.Left, 0, first.Margin.Right, first.Margin.Bottom);
        Document = doc;
    }

    // ───────────── Blocks ─────────────

    private void AddBlock(BlockCollection target, Markdig.Syntax.Block block)
    {
        switch (block)
        {
            case HeadingBlock h:
            {
                // Answer headings in Nunito ExtraBold (not Fredoka: inside the chat readability rules, not branding).
                // Short scale (1.22 / 1.1 / 1.04 / 0.95) and more space above than below.
                var p = new Paragraph
                {
                    FontWeight = FontWeights.ExtraBold,
                    Margin = new Thickness(0, h.Level <= 2 ? 22 : 18, 0, 8),
                    LineHeight = FontSize * 1.45,
                    FontSize = FontSize * (h.Level switch { 1 => 1.22, 2 => 1.1, 3 => 1.04, _ => 0.95 }),
                };
                if (h.Level >= 4) p.SetResourceReference(Paragraph.ForegroundProperty, "TextDim");
                AddTitleInlines(p.Inlines, h.Inline?.ToList() ?? []);
                target.Add(p);
                break;
            }
            case ParagraphBlock pb when LeadingStrongLine(pb) is { } split:
            {
                // «**a) Plan paths — `src/…/PlanPaths.cs`**» + line break + «**Why:** …»: the first line acts as a
                // subheading. On its own with space below it reads as one, instead of being glued to the text in the same paragraph.
                var head = new Paragraph { FontWeight = FontWeights.ExtraBold, Margin = new Thickness(0, 10, 0, 4), LineHeight = FontSize * 1.45 };
                AddTitleInlines(head.Inlines, split.Head);
                target.Add(head);
                var body = new Paragraph { Margin = new Thickness(0, 0, 0, 12), LineHeight = FontSize * 1.6 };
                AddInlineList(body.Inlines, split.Others);
                if (body.Inlines.Count > 0) target.Add(body);
                break;
            }
            case ParagraphBlock pb:
            {
                var p = new Paragraph { Margin = new Thickness(0, 0, 0, 12), LineHeight = FontSize * 1.6 };
                AddInlines(p.Inlines, pb.Inline);
                target.Add(p);
                break;
            }
            case ListBlock lb:
            {
                var list = new List
                {
                    MarkerStyle = lb.IsOrdered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
                    Margin = new Thickness(0, 0, 0, 12),
                    Padding = new Thickness(22, 0, 0, 0),
                };
                foreach (var item in lb.OfType<ListItemBlock>())
                {
                    var li = new ListItem();
                    AddBlocks(li.Blocks, item);
                    foreach (var b in li.Blocks) b.Margin = new Thickness(0, 0, 0, 5);
                    list.ListItems.Add(li);
                }
                target.Add(list);
                break;
            }
            case FencedCodeBlock or CodeBlock:
                target.Add(CodeWell((LeafBlock)block));
                break;
            case QuoteBlock q:
            {
                var section = new Section { Margin = new Thickness(0, 0, 0, 8), Padding = new Thickness(12, 2, 0, 2), BorderThickness = new Thickness(1, 0, 0, 0) };
                section.SetResourceReference(Section.BorderBrushProperty, "LineStrong");
                section.SetResourceReference(Section.ForegroundProperty, "TextDim");
                AddBlocks(section.Blocks, q);
                target.Add(section);
                break;
            }
            case MdTable t:
                target.Add(BuildTable(t));
                break;
            case ThematicBreakBlock:
            {
                var p = new Paragraph { Margin = new Thickness(0, 4, 0, 10), BorderThickness = new Thickness(0, 0, 0, 1), FontSize = 2 };
                p.SetResourceReference(Paragraph.BorderBrushProperty, "Line");
                target.Add(p);
                break;
            }
            case ContainerBlock container:
                AddBlocks(target, container);
                break;
            case LeafBlock leaf when leaf.Lines.Count > 0:
                target.Add(new Paragraph(new Run(leaf.Lines.ToString())) { Margin = new Thickness(0, 0, 0, 8) });
                break;
        }
    }

    /// <summary>
    /// Code block like the rest of BooSight: rounded well (CodeBg, 12 px), language and «Copy» on top,
    /// no line wrapping (horizontal bar if needed).
    /// </summary>
    private BlockUIContainer CodeWell(LeafBlock block)
    {
        var text = block.Lines.ToString().TrimEnd();
        var lang = (block as FencedCodeBlock)?.Info;

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition());

        var head = new DockPanel { Margin = new Thickness(12, 4, 4, 0) };
        var copy = new Button { Content = Loc.T("Copy"), FontSize = FontSize * 0.82, ToolTip = Loc.T("Copy this code") };
        if (TryFindResource("GhostButton") is Style ghost) copy.Style = ghost;
        copy.MinHeight = 26;
        copy.Padding = new Thickness(10, 2, 10, 2);
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(text); } catch { return; /* portapapeles ocupado */ }
            copy.Content = Loc.T("Copied");
            var back = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1.6) };
            back.Tick += (_, _) => { back.Stop(); copy.Content = Loc.T("Copy"); };
            back.Start();
        };
        DockPanel.SetDock(copy, Dock.Right);
        head.Children.Add(copy);
        var label = new TextBlock { Text = string.IsNullOrWhiteSpace(lang) ? Loc.T("code") : lang, FontSize = FontSize * 0.8,
            VerticalAlignment = VerticalAlignment.Center };
        label.SetResourceReference(TextBlock.FontFamilyProperty, "Mono");
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
        head.Children.Add(label);
        grid.Children.Add(head);

        var box = CodeBox(text, lang);
        Grid.SetRow(box, 1);
        grid.Children.Add(box);

        var well = new Border { CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1), Child = grid };
        well.SetResourceReference(Border.BackgroundProperty, "CodeBg");
        well.SetResourceReference(Border.BorderBrushProperty, "Line");
        return new BlockUIContainer(well) { Margin = new Thickness(0, 6, 0, 16) };
    }

    /// <summary>
    /// Code with the editor's colours (same highlighting and theme palette), selectable and without wrapping:
    /// if a line doesn't fit, horizontal bar. A RichTextBox whose page is as wide as the longest line.
    /// </summary>
    private RichTextBox CodeBox(string text, string? lang)
    {
        double size = FontSize * 0.88;
        var mono = TryFindResource("Mono") as FontFamily ?? new FontFamily(Loc.T("Cascadia Mono, Consolas"));

        var para = new Paragraph { Margin = new Thickness(0), LineHeight = size * 1.55 };
        para.SetResourceReference(Paragraph.ForegroundProperty, "CodeInk");
        var def = Workspace.DarkHighlighting.ForLanguage(lang);
        var document = new ICSharpCode.AvalonEdit.Document.TextDocument(text);
        var highlighter = def is null ? null : new ICSharpCode.AvalonEdit.Highlighting.DocumentHighlighter(document, def);
        for (int i = 1; i <= document.LineCount; i++)
        {
            var line = document.GetLineByNumber(i);
            if (highlighter is null)
                para.Inlines.Add(new Run(document.GetText(line)));
            else
                foreach (var run in highlighter.HighlightLine(i).ToRichText().CreateRuns()) para.Inlines.Add(run);
            if (i < document.LineCount) para.Inlines.Add(new LineBreak());
        }

        // Width of the longest line: that way the page doesn't wrap and the horizontal bar only shows if needed.
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double widest = text.Split('\n').Select(l => new FormattedText(l.TrimEnd('\r').Replace("\t", "    "),
            System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(mono, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), size, Brushes.Black, dpi).WidthIncludingTrailingWhitespace)
            .DefaultIfEmpty(0).Max();

        var doc = new FlowDocument(para) { PagePadding = new Thickness(0), FontFamily = mono, FontSize = size, PageWidth = widest + 24 };
        var box = new RichTextBox
        {
            FontFamily = mono, FontSize = size, // the RichTextBox imposes its font on the document: it has to be the one measured
            Document = doc, IsReadOnly = true, BorderThickness = new Thickness(0), Background = Brushes.Transparent,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(12, 2, 12, 12), FocusVisualStyle = null, Cursor = System.Windows.Input.Cursors.IBeam,
        };
        box.SetResourceReference(SelectionBrushProperty, "Accent");
        if (TryFindResource("ReadMenu") is ContextMenu menu) box.ContextMenu = menu;
        return box;
    }

    private WpfTable BuildTable(MdTable t)
    {
        var table = new WpfTable { CellSpacing = 0, Margin = new Thickness(0, 4, 0, 12), BorderThickness = new Thickness(1) };
        table.SetResourceReference(WpfTable.BorderBrushProperty, "Line");
        var rows = t.OfType<Markdig.Extensions.Tables.TableRow>().ToList();
        int columns = rows.Select(r => r.Count).DefaultIfEmpty(0).Max();
        // In a FlowDocument "Auto" doesn't measure the content: each column gets a width proportional to its longest text
        // (between 4 and 32 characters), so «Errors.Handler.cs» isn't split in half.
        for (int i = 0; i < columns; i++)
        {
            int longest = rows.Where(r => i < r.Count).Select(r => CellText((Markdig.Extensions.Tables.TableCell)r[i]).Length).DefaultIfEmpty(4).Max();
            // +5: the cell padding (10+10 px) and the bold header; minimum 10 for short words.
            table.Columns.Add(new TableColumn { Width = new GridLength(Math.Max(10, Math.Min(longest, 32) + 5), GridUnitType.Star) });
        }

        var group = new TableRowGroup();
        foreach (var row in t.OfType<Markdig.Extensions.Tables.TableRow>())
        {
            var tr = new System.Windows.Documents.TableRow();
            if (row.IsHeader)
            {
                tr.FontWeight = FontWeights.Bold;
                tr.SetResourceReference(System.Windows.Documents.TableRow.BackgroundProperty, "Panel2");
            }
            foreach (var cell in row.OfType<Markdig.Extensions.Tables.TableCell>())
            {
                var tc = new System.Windows.Documents.TableCell { Padding = new Thickness(10, 6, 10, 6), BorderThickness = new Thickness(0, 0, 1, 1) };
                tc.SetResourceReference(System.Windows.Documents.TableCell.BorderBrushProperty, "Line");
                foreach (var child in cell) AddBlock(tc.Blocks, child);
                foreach (var b in tc.Blocks) b.Margin = new Thickness(0);
                tr.Cells.Add(tc);
            }
            group.Rows.Add(tr);
        }
        table.RowGroups.Add(group);
        return table;
    }

    private static string CellText(Markdig.Extensions.Tables.TableCell cell) =>
        string.Concat(cell.Descendants<LiteralInline>().Select(l => l.Content.ToString()))
        + string.Concat(cell.Descendants<CodeInline>().Select(c => c.Content));

    /// <summary>
    /// If the paragraph starts with a subheading line followed by a break, returns that line and what follows.
    /// That's how AIs write loose subheadings: «**a) Plan paths** — `src/…/PlanPaths.cs`» and the text below.
    /// It counts as a subheading if the line starts in bold, that bold doesn't end in «:» (that's a label,
    /// «**Why:** …», which goes inside the text) and the rest of the line is short.
    /// </summary>
    private static (List<Markdig.Syntax.Inlines.Inline> Head, List<Markdig.Syntax.Inlines.Inline> Others)? LeadingStrongLine(ParagraphBlock pb)
    {
        var inlines = pb.Inline?.ToList() ?? [];
        int br = inlines.FindIndex(i => i is LineBreakInline);
        if (br <= 0 || br == inlines.Count - 1) return null;
        var head = inlines.Take(br).ToList();
        if (head.FirstOrDefault(i => !(i is LiteralInline l && l.Content.IsEmptyOrWhitespace()))
            is not EmphasisInline { DelimiterCount: >= 2, DelimiterChar: '*' or '_' } strong) return null;

        static string Plain(Markdig.Syntax.Inlines.Inline i) => i switch
        {
            LiteralInline l => l.Content.ToString(),
            CodeInline c => c.Content,
            ContainerInline c => string.Concat(c.Select(Plain)),
            _ => "",
        };
        if (Plain(strong).TrimEnd().EndsWith(':')) return null;
        return string.Concat(head.Select(Plain)).Length <= 160 ? (head, inlines.Skip(br + 1).ToList()) : null;
    }

    /// <summary>
    /// Heading text. «Plan paths — `src/…/PlanPaths.cs`»: the path goes on its own line, below,
    /// instead of breaking halfway at the end of the heading. What's inside bold is walked too.
    /// </summary>
    private void AddTitleInlines(InlineCollection target, List<Markdig.Syntax.Inlines.Inline> inlines)
    {
        for (int i = 0; i < inlines.Count; i++)
        {
            if (inlines[i] is LiteralInline sep && i + 1 < inlines.Count && inlines[i + 1] is CodeInline next && LooksLikePath(next.Content, out _))
            {
                var text = sep.Content.ToString().TrimEnd();
                if (text.Length > 0 && text[^1] is '—' or '–' or '-' or '·' or ':')
                {
                    var before = text.TrimEnd('—', '–', '-', '·', ':').TrimEnd();
                    if (before.Length > 0) target.Add(new Run(before));
                    target.Add(new LineBreak());
                    continue;
                }
            }
            if (inlines[i] is EmphasisInline { DelimiterCount: >= 2 } strong && strong.Any(c => c is CodeInline))
            {
                var bold = new Bold();
                AddTitleInlines(bold.Inlines, strong.ToList());
                target.Add(bold);
                continue;
            }
            AddInline(target, inlines[i]);
        }
    }

    /// <summary>«src/A.cs:42» → («src/A.cs», 42); «src/A.cs:42:7» → («src/A.cs», 42); no number → (path, null).</summary>
    private static (string Path, int? Line) SplitLine(string s)
    {
        var m = System.Text.RegularExpressions.Regex.Match(s, @"^(.*?\.[A-Za-z0-9]+)(?::(\d+))?(?::\d+)?$");
        if (!m.Success) return (s, null);
        return (m.Groups[1].Value, m.Groups[2].Success && int.TryParse(m.Groups[2].Value, out var n) ? n : null);
    }

    /// <summary>Does it look like a file path («src/Plans/PlanPaths.cs», «k8s\README.md»)?</summary>
    private static bool LooksLikePath(string s, out int lastSeparator)
    {
        lastSeparator = s.LastIndexOfAny(['/', '\\']);
        return lastSeparator > 0 && lastSeparator < s.Length - 1 && !s.Contains(' ') && !s.Contains("://")
               && s[(lastSeparator + 1)..].Contains('.') && s.Length > 6;
    }

    // ───────────── HTML inside Markdown: coloured boxes, <mark>, <details> ─────────────
    // Notes and docs often use a bit of HTML for colour (meant for other viewers
    // with their CSS). BooSight doesn't read that CSS: it understands the usual classes and paints them with fixed colours that read well
    // in all three themes (semi-transparent backgrounds).

    /// <summary>«<div class="idea">» → border colour and label of the box.</summary>
    private static readonly Dictionary<string, (string Color, string? Label)> Boxes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["importante"] = ("#EF4444", Loc.T("🔴 IMPORTANT")),
        ["examen"] = ("#F97316", Loc.T("⚠️ EXAM TIP")),
        ["idea"] = ("#3B82F6", "💡 IDEA"),
        ["recuerda"] = ("#22C55E", Loc.T("🧠 REMEMBER")),
        ["resumen"] = ("#A855F7", Loc.T("🎯 IN A NUTSHELL")),
        ["error"] = ("#9CA3AF", Loc.T("❌ NOT LIKE THIS")),
        // Usual names in other documentation (GitHub, Docusaurus, Bootstrap…)
        ["note"] = ("#3B82F6", Loc.T("ℹ️ NOTE")), ["nota"] = ("#3B82F6", Loc.T("ℹ️ NOTE")), ["info"] = ("#3B82F6", "ℹ️ INFO"),
        ["tip"] = ("#22C55E", Loc.T("💡 TIP")), ["consejo"] = ("#22C55E", Loc.T("💡 TIP")), ["success"] = ("#22C55E", Loc.T("✅ GOOD")),
        ["warning"] = ("#F59E0B", Loc.T("⚠️ WARNING")), ["aviso"] = ("#F59E0B", Loc.T("⚠️ WARNING")),
        ["danger"] = ("#EF4444", Loc.T("⛔ DANGER")), ["caution"] = ("#EF4444", Loc.T("⛔ CAUTION")), ["important"] = ("#A855F7", Loc.T("❗ IMPORTANT@@2")),
    };
    private const string DetailsColor = "#22C55E";
    private const string MarkColor = "#FFE066";

    private static readonly Regex BlockTagRx = new(@"<!--.*?-->|<(/?)([a-zA-Z][a-zA-Z0-9]*)\b([^>]*)>", RegexOptions.Singleline);
    private static readonly Regex InlineTagRx = new(@"^<(/?)([a-zA-Z][a-zA-Z0-9]*)\b([^>]*?)/?>$", RegexOptions.Singleline);
    private static readonly HashSet<string> KnownBlockTags = new(StringComparer.OrdinalIgnoreCase) { "div", "section", "aside", "details", "summary", "p", "br", "hr" };
    private static readonly HashSet<string> KnownInlineTags = new(StringComparer.OrdinalIgnoreCase)
        { "mark", "b", "strong", "i", "em", "u", "s", "del", "strike", "sub", "sup", "kbd", "code", "span", "font", "small", "br", "details", "summary" };

    private static SolidColorBrush ColorBrush(string color, byte alpha = 255)
    {
        var c = (Color)ColorConverter.ConvertFromString(color);
        if (alpha != 255) c.A = alpha;
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static SolidColorBrush? TryColor(string? color)
    {
        if (string.IsNullOrWhiteSpace(color)) return null;
        try { return ColorBrush(color.Trim()); } catch (FormatException) { return null; }
    }

    /// <summary>Coloured box: border on the left, soft background and the label on top.</summary>
    private Section Box(string color, string? label)
    {
        var section = new Section
        {
            Margin = new Thickness(0, 4, 0, 14),
            Padding = new Thickness(14, 10, 14, 0),
            BorderThickness = new Thickness(5, 0, 0, 0),
            BorderBrush = ColorBrush(color),
            Background = ColorBrush(color, 0x24),
        };
        if (label is not null)
            section.Blocks.Add(new Paragraph(new Run(label))
            {
                FontWeight = FontWeights.ExtraBold, FontSize = FontSize * 0.8, Foreground = ColorBrush(color), Margin = new Thickness(0, 0, 0, 6),
            });
        return section;
    }

    /// <summary>A container's blocks, with the HTML boxes opening and closing between them («<div class="idea">» … «</div>»).</summary>
    private void AddBlocks(BlockCollection target, IEnumerable<Markdig.Syntax.Block> blocks)
    {
        var open = new Stack<(BlockCollection Parent, string Tag)>();
        var current = target;
        foreach (var block in blocks)
        {
            if (block is HtmlBlock html && HtmlBlockTags(html.Lines.ToString(), ref current, open)) continue;
            AddBlock(current, block);
        }
    }

    /// <summary>
    /// An HTML block: opens or closes boxes and paints whatever text it carries. false if it has tags it doesn't understand
    /// (then it's shown as is, as always).
    /// </summary>
    private bool HtmlBlockTags(string html, ref BlockCollection current, Stack<(BlockCollection Parent, string Tag)> open)
    {
        var matches = BlockTagRx.Matches(html);
        if (matches.Count == 0) return false;
        foreach (Match m in matches)
            if (!m.Value.StartsWith("<!--") && !KnownBlockTags.Contains(m.Groups[2].Value)) return false;

        Paragraph? summary = null;
        void Text(string t, BlockCollection into)
        {
            t = System.Net.WebUtility.HtmlDecode(t).Trim();
            if (t.Length == 0) return;
            if (summary is not null) summary.Inlines.Add(new Run(t));
            else into.Add(new Paragraph(new Run(t)) { Margin = new Thickness(0, 0, 0, 12), LineHeight = FontSize * 1.6 });
        }

        int pos = 0;
        foreach (Match m in matches)
        {
            Text(html[pos..m.Index], current);
            pos = m.Index + m.Length;
            if (m.Value.StartsWith("<!--")) continue;
            bool closing = m.Groups[1].Value == "/";
            var tag = m.Groups[2].Value.ToLowerInvariant();
            switch (tag)
            {
                case "div" or "section" or "aside" or "details" when !closing:
                {
                    Section box;
                    if (tag == "details") box = Box(DetailsColor, null);
                    else if (ClassOf(m.Groups[3].Value) is { } cls && Boxes.TryGetValue(cls, out var b)) box = Box(b.Color, b.Label);
                    else box = new Section(); // a div without a known class: it only groups
                    current.Add(box);
                    open.Push((current, tag));
                    current = box.Blocks;
                    break;
                }
                case "div" or "section" or "aside" or "details":
                    if (open.Any(x => x.Tag == tag))
                        while (open.Count > 0) { var (parent, openTag) = open.Pop(); current = parent; if (openTag == tag) break; }
                    break;
                case "summary" when !closing:
                    summary = new Paragraph { FontWeight = FontWeights.ExtraBold, Foreground = ColorBrush(DetailsColor), Margin = new Thickness(0, 0, 0, 6) };
                    current.Add(summary);
                    break;
                case "summary":
                    summary = null;
                    break;
                // <p>, <br>, <hr>: they change nothing here
            }
        }
        Text(html[pos..], current);
        return true;
    }

    /// <summary>The first class of «class="box idea"» that has a box; if none, the first.</summary>
    private static string? ClassOf(string attributes)
    {
        var m = Regex.Match(attributes, @"class\s*=\s*[""']([^""']*)[""']", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        var classes = m.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return classes.FirstOrDefault(Boxes.ContainsKey) ?? classes.FirstOrDefault();
    }

    /// <summary>A tag open inside a paragraph: where to continue when it closes and, if it's a <details>, its pieces.</summary>
    private sealed class InlineFrame(InlineCollection parent, string tag)
    {
        public InlineCollection Parent { get; } = parent;
        public string Tag { get; } = tag;
        public Hyperlink? Summary { get; init; }
        public System.Windows.Documents.Span? Answer { get; init; }
    }

    /// <summary>HTML tag inside a paragraph. false if not understood (shown as is, e.g. «List<T>»).</summary>
    private bool InlineTag(string raw, ref InlineCollection current, Stack<InlineFrame> open)
    {
        if (raw.StartsWith("<!--")) return true;
        var m = InlineTagRx.Match(raw);
        if (!m.Success || !KnownInlineTags.Contains(m.Groups[2].Value)) return false;
        var tag = m.Groups[2].Value.ToLowerInvariant();
        var attrs = m.Groups[3].Value;

        if (m.Groups[1].Value == "/")
        {
            if (tag == "summary")
            {
                if (open.TryPeek(out var d) && d.Tag == "details") current = d.Answer!.Inlines;
                return true;
            }
            if (open.Any(x => x.Tag == tag))
                while (open.Count > 0) { var f = open.Pop(); CloseFrame(f, ref current); if (f.Tag == tag) break; }
            return true;
        }

        switch (tag)
        {
            case "br":
                current.Add(new LineBreak());
                return true;
            case "summary":
                if (open.TryPeek(out var d) && d.Tag == "details") current = d.Summary!.Inlines;
                return true;
            case "details":
            {
                var frame = new InlineFrame(current, tag)
                {
                    Summary = new Hyperlink { FontWeight = FontWeights.ExtraBold, Foreground = ColorBrush(DetailsColor) },
                    Answer = new System.Windows.Documents.Span { Background = ColorBrush(DetailsColor, 0x24) },
                };
                open.Push(frame);
                current = frame.Answer.Inlines;
                return true;
            }
        }

        System.Windows.Documents.Span span = tag switch
        {
            "b" or "strong" => new Bold(),
            "i" or "em" => new Italic(),
            "u" => new Underline(),
            _ => new System.Windows.Documents.Span(),
        };
        switch (tag)
        {
            case "mark":
                span.Background = ColorBrush(MarkColor);
                span.Foreground = ColorBrush("#16181D");
                break;
            case "s" or "del" or "strike":
                span.TextDecorations = TextDecorations.Strikethrough;
                break;
            case "sub" or "sup":
                span.BaselineAlignment = tag == "sub" ? BaselineAlignment.Subscript : BaselineAlignment.Superscript;
                span.FontSize = FontSize * 0.75;
                break;
            case "small":
                span.FontSize = FontSize * 0.85;
                break;
            case "kbd" or "code":
                span.FontSize = FontSize * 0.88;
                span.SetResourceReference(TextElement.FontFamilyProperty, "Mono");
                span.SetResourceReference(TextElement.BackgroundProperty, "Panel2");
                break;
            case "span" or "font":
            {
                // style="color: #e11; background: …" o <font color="red">
                var style = Regex.Match(attrs, @"style\s*=\s*[""']([^""']*)[""']", RegexOptions.IgnoreCase).Groups[1].Value;
                var fg = TryColor(Regex.Match(style, @"(?:^|;)\s*color\s*:\s*([^;]+)", RegexOptions.IgnoreCase).Groups[1].Value)
                         ?? TryColor(Regex.Match(attrs, @"color\s*=\s*[""']?([#\w]+)", RegexOptions.IgnoreCase).Groups[1].Value);
                var bg = TryColor(Regex.Match(style, @"background(?:-color)?\s*:\s*([^;]+)", RegexOptions.IgnoreCase).Groups[1].Value);
                if (fg is not null) span.Foreground = fg;
                if (bg is not null) span.Background = bg;
                break;
            }
        }
        current.Add(span);
        open.Push(new InlineFrame(current, tag));
        current = span.Inlines;
        return true;
    }

    /// <summary>Closes a paragraph tag. A <details> stays as «▸ See answer», which expands the answer when clicked.</summary>
    private void CloseFrame(InlineFrame frame, ref InlineCollection current)
    {
        current = frame.Parent;
        if (frame is not { Tag: "details", Summary: { } link, Answer: { } answer }) return;
        var parent = frame.Parent;
        if (link.Inlines.Count == 0) link.Inlines.Add(new Run(Loc.T("See answer")));
        var arrow = new Run("▸ ");
        link.Inlines.InsertBefore(link.Inlines.FirstInline, arrow);
        var gap = new Run(" ");
        bool shown = false;
        parent.Add(Link(link, () =>
        {
            shown = !shown;
            arrow.Text = shown ? "▾ " : "▸ ";
            if (shown) { parent.InsertAfter(link, gap); parent.InsertAfter(gap, answer); }
            else { parent.Remove(answer); parent.Remove(gap); }
        }, Loc.T("Show or hide the answer")));
    }

    // ───────────── Inline text ─────────────

    private void AddInlines(InlineCollection target, ContainerInline? container)
    {
        if (container is null) return;
        AddInlineList(target, container);
    }

    /// <summary>
    /// Walks a paragraph's text taking into account the HTML tags that open and close
    /// («<mark>…</mark>», «<details><summary>…</summary>…</details>»): what's in between goes inside.
    /// </summary>
    private void AddInlineList(InlineCollection target, IEnumerable<Markdig.Syntax.Inlines.Inline> inlines)
    {
        var open = new Stack<InlineFrame>();
        var current = target;
        foreach (var inline in inlines)
        {
            if (inline is HtmlInline html && InlineTag(html.Tag, ref current, open)) continue;
            AddInline(current, inline);
        }
        while (open.Count > 0) CloseFrame(open.Pop(), ref current); // unclosed tags
    }

    private void AddInline(InlineCollection target, Markdig.Syntax.Inlines.Inline inline)
    {
        switch (inline)
        {
            case LiteralInline lit:
                target.Add(new Run(lit.Content.ToString()));
                break;
            case EmphasisInline em:
            {
                System.Windows.Documents.Span span = em.DelimiterChar == '~' ? new System.Windows.Documents.Span()
                    : em.DelimiterCount >= 2 ? new Bold() : new Italic();
                if (em.DelimiterChar == '~') span.TextDecorations = TextDecorations.Strikethrough;
                AddInlines(span.Inlines, em);
                target.Add(span);
                break;
            }
            case CodeInline code:
            {
                // Neutral, not yellow: yellow is the brand/action colour, and in an answer with lots of code it filled everything.
                // Always normal weight: bold code font (inside a heading) gets very heavy.
                Run Piece(string text, string brush)
                {
                    var run = new Run(text) { FontSize = FontSize * 0.88, FontWeight = FontWeights.Normal };
                    run.SetResourceReference(Run.FontFamilyProperty, "Mono");
                    run.SetResourceReference(Run.BackgroundProperty, "Panel2");
                    run.SetResourceReference(Run.ForegroundProperty, brush);
                    return run;
                }
                // Paths: the folder dimmed and the file in full, which is what the eye looks for.
                // And they're clickable: they open the file in the editor (at the line, if it comes as «file.cs:42»).
                if (LooksLikePath(code.Content, out int sep))
                {
                    var (path, line) = SplitLine(code.Content);
                    var link = Link(new Hyperlink(), () =>
                    {
                        if (!RaisePath(path, line)) System.Media.SystemSounds.Beep.Play();
                    }, line is { } l ? Loc.F("Open {0} at line {1}", path, l) : Loc.F("Open {0}", path));
                    link.Inlines.Add(Piece(code.Content[..(sep + 1)], "TextDim"));
                    link.Inlines.Add(Piece(code.Content[(sep + 1)..], "CodeInk"));
                    target.Add(link);
                }
                else target.Add(Piece(code.Content, "CodeInk"));
                break;
            }
            case LinkInline link when !link.IsImage:
            {
                var url = link.GetDynamicUrl?.Invoke() ?? link.Url ?? "";
                Hyperlink h;
                if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto")
                    h = Link(new Hyperlink { NavigateUri = uri }, () => OpenUrl(uri), uri.AbsoluteUri);
                else
                {
                    // [text](src/File.cs#L42) or (src/File.cs:42): a project file
                    var (path, line) = SplitLine(url.Replace("#L", ":"));
                    h = Link(new Hyperlink(), () => { if (!RaisePath(path, line)) System.Media.SystemSounds.Beep.Play(); }, Loc.F("Open {0}", path));
                }
                h.SetResourceReference(Hyperlink.ForegroundProperty, "AccentText");
                AddInlines(h.Inlines, link);
                if (h.Inlines.Count == 0) h.Inlines.Add(new Run(link.Url));
                target.Add(h);
                break;
            }
            case AutolinkInline auto:
            {
                Uri.TryCreate(auto.IsEmail ? "mailto:" + auto.Url : auto.Url, UriKind.Absolute, out var uri);
                var h = Link(new Hyperlink(new Run(auto.Url)) { NavigateUri = uri }, () => OpenUrl(uri), uri?.AbsoluteUri ?? auto.Url);
                h.SetResourceReference(Hyperlink.ForegroundProperty, "AccentText");
                target.Add(h);
                break;
            }
            case LineBreakInline:
                // In a chat every line break counts (like on GitHub or ChatGPT): many answers, and command
                // output, come in loose lines that mustn't be merged into one paragraph.
                target.Add(new LineBreak());
                break;
            case HtmlInline html:
                // Loose (e.g. in a heading): a <br> is a break; other known tags aren't shown.
                // Whatever isn't a known tag («List<T>» unquoted) is left as is.
                if (InlineTagRx.Match(html.Tag) is { Success: true } m && KnownInlineTags.Contains(m.Groups[2].Value))
                {
                    if (m.Groups[2].Value.Equals("br", StringComparison.OrdinalIgnoreCase)) target.Add(new LineBreak());
                }
                else if (!html.Tag.StartsWith("<!--")) target.Add(new Run(html.Tag));
                break;
            case HtmlEntityInline entity:
                target.Add(new Run(entity.Transcoded.ToString()));
                break;
            case TaskList task:
                target.Add(new Run(task.Checked ? "☑ " : "☐ "));
                break;
            case ContainerInline c:
                AddInlines(target, c);
                break;
        }
    }
}
